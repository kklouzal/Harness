using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The conversation list as its owner's open pages see it (schema 21). <c>conversations.created_at</c> dates a
/// conversation that has no turn yet, so the lists order it by that time; rows older than schema 21 keep null and
/// order last. Every insert takes the column default, whichever writer inserts. A row trigger announces each
/// created, deleted or relisted conversation (title, provider, model, thinking level) with <c>pg_notify</c>, and
/// <see cref="ConversationDirectoryListener"/> passes it to the owner's notification stream
/// (<c>conversations-changed</c>, docs/api.md), whichever writer made the change: the web, a command, a channel, a
/// provider retirement, a cascade. Identifiers only; no title or other content leaves the database this way.
/// Schema 25 adds the list's order: a row trigger on <c>runs</c> announces each new run (a turn, whoever started it:
/// this page, another tab or device, a channel, a queued message's promotion, a timer or a scheduled result) as
/// <c>activity</c> with the run's start, which is the conversation's <see cref="LastActivitySql"/> from then on, so
/// every open page moves that conversation to the top of its list without rereading it.
/// A change of a list's own order (<see cref="ListOrder"/>) goes the same way: <c>moved</c> with the row's new place, or
/// <c>reordered</c> when the whole list has a new order.
/// </summary>
internal static class ConversationDirectory
{
    internal const string Channel = "harness_conversation_directory";

    // Schema 21's conversation-list part (DatabaseInitializer runs it with ConversationMessageSearch.SchemaSql as one
    // step). The default is set apart from the column so existing rows keep null.
    internal const string SchemaSql = """
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS created_at timestamp with time zone;
        ALTER TABLE conversations ALTER COLUMN created_at SET DEFAULT clock_timestamp();

        CREATE OR REPLACE FUNCTION harness_notify_conversation_directory() RETURNS trigger AS $function$
        DECLARE
            changed conversations%ROWTYPE;
        BEGIN
            IF TG_OP = 'DELETE' THEN changed := OLD; ELSE changed := NEW; END IF;
            -- Delivered at this transaction's commit, nothing on rollback (ConversationDirectoryListener).
            PERFORM pg_notify('harness_conversation_directory', json_build_object(
                'owner', changed.owner_user_id, 'agent', changed.agent_id, 'conversation', changed.id,
                'change', CASE TG_OP WHEN 'INSERT' THEN 'created' WHEN 'DELETE' THEN 'deleted' ELSE 'changed' END)::text);
            RETURN NULL;
        END;
        $function$ LANGUAGE plpgsql;

        DROP TRIGGER IF EXISTS conversations_directory_membership ON conversations;
        CREATE TRIGGER conversations_directory_membership AFTER INSERT OR DELETE ON conversations
            FOR EACH ROW EXECUTE FUNCTION harness_notify_conversation_directory();
        DROP TRIGGER IF EXISTS conversations_directory_listing ON conversations;
        CREATE TRIGGER conversations_directory_listing
            AFTER UPDATE OF title, provider_id, selected_model, reasoning_effort ON conversations
            FOR EACH ROW WHEN (OLD.title IS DISTINCT FROM NEW.title OR OLD.provider_id IS DISTINCT FROM NEW.provider_id
                OR OLD.selected_model IS DISTINCT FROM NEW.selected_model
                OR OLD.reasoning_effort IS DISTINCT FROM NEW.reasoning_effort)
            EXECUTE FUNCTION harness_notify_conversation_directory();
        """;

    // Schema 25. No table is read: the run row carries the owner and the conversation, and a page matches the
    // conversation against the list it shows (a subagent's or a scheduled job's own conversation is in none).
    internal const string ActivitySchemaSql = """
        CREATE OR REPLACE FUNCTION harness_notify_conversation_activity() RETURNS trigger AS $function$
        BEGIN
            -- Delivered at this transaction's commit, nothing on rollback (ConversationDirectoryListener).
            PERFORM pg_notify('harness_conversation_directory', json_build_object(
                'owner', NEW.owner_user_id, 'conversation', NEW.conversation_id, 'change', 'activity', 'at', NEW.created_at)::text);
            RETURN NULL;
        END;
        $function$ LANGUAGE plpgsql;

        DROP TRIGGER IF EXISTS runs_directory_activity ON runs;
        CREATE TRIGGER runs_directory_activity AFTER INSERT ON runs
            FOR EACH ROW EXECUTE FUNCTION harness_notify_conversation_activity();

        """;

    internal const string ActivityDownSql = """
        DROP TRIGGER IF EXISTS runs_directory_activity ON runs;
        DROP FUNCTION IF EXISTS harness_notify_conversation_activity();
        """;

    /// <summary>
    /// When the conversation was last active, for a query whose conversation row is aliased <c>c</c>: its newest
    /// run's start, else its creation (also a branch's, whose first turns are older than itself); null only for a
    /// conversation older than schema 21 without a turn.
    /// </summary>
    internal const string LastActivitySql =
        "GREATEST((SELECT max(r.created_at) FROM runs r WHERE r.conversation_id=c.id AND r.owner_user_id=c.owner_user_id), c.created_at)";
}

/// <summary>One <c>conversations-changed</c> event: a conversation of <c>AgentId</c> was created, changed or deleted,
/// a turn started in a conversation at <c>At</c> (<c>activity</c>: the conversation and the time, no agent), a row
/// (<c>ItemId</c>) of <c>List</c> has a new place (<c>moved</c>), the whole <c>List</c> has a new order (<c>reordered</c>), or
/// (<see cref="Resync"/>, no identifiers) changes may have been missed and the page rereads its list.</summary>
internal sealed record ConversationDirectoryChange(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AgentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId,
    string Change,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? At = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? List = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ItemId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Position = null)
{
    internal static readonly ConversationDirectoryChange Resync = new(null, null, "resync");
}

internal sealed class ConversationDirectoryListener(
    IConfiguration configuration, DatabaseInitializationReadiness readiness, UserNotificationBroadcaster broadcaster,
    ILogger<ConversationDirectoryListener> logger)
    : CommittedNoticeListener(configuration, readiness, logger, ConversationDirectory.Channel, "conversation list changes")
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Changes committed while no connection listened were not announced: every open page rereads its list.
    protected override void Connected() => broadcaster.NotifyConversationsResync();

    protected override void Apply(string payload)
    {
        Notice? notice = null;
        try { notice = JsonSerializer.Deserialize<Notice>(payload, Json); }
        catch (JsonException) { }
        if (notice is { Owner: var runOwner, Conversation: var active, Change: "activity", At: { } at }
            && runOwner != Guid.Empty && active != Guid.Empty)
        {
            broadcaster.NotifyConversationChanged(runOwner, new(null, active, "activity", at.ToUniversalTime()));
            return;
        }
        if (notice is { Owner: var listOwner, List: { } list, Change: "reordered" or "moved" } && listOwner != Guid.Empty
            && (notice.Change == "reordered" || notice is { Item: not null, Position: not null }))
        {
            broadcaster.NotifyConversationChanged(listOwner, new(null, null, notice.Change, List: list, ItemId: notice.Item, Position: notice.Position));
            return;
        }
        if (notice is not { Owner: var owner, Agent: var agent, Conversation: var conversation, Change: "created" or "changed" or "deleted" }
            || owner == Guid.Empty || agent == Guid.Empty || conversation == Guid.Empty)
        {
            if (Logger.IsEnabled(LogLevel.Error))
                Logger.LogError("Ignored a malformed conversation list notice of {Length} characters.", payload.Length);
            return;
        }
        broadcaster.NotifyConversationChanged(owner, new(agent, conversation, notice.Change));
    }

    private sealed record Notice(Guid Owner, Guid Agent, Guid Conversation, string Change, DateTimeOffset? At = null,
        string? List = null, Guid? Item = null, long? Position = null);
}
