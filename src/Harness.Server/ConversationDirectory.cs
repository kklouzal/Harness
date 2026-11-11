using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The conversation list as its owner's open pages see it (schema 18). <c>conversations.created_at</c> dates a
/// conversation that has no turn yet, so the lists order it by that time; rows older than schema 18 keep null and
/// order last. Every insert takes the column default, whichever writer inserts. A row trigger announces each
/// created, deleted or relisted conversation (title, provider, model, thinking level) with <c>pg_notify</c>, and
/// <see cref="ConversationDirectoryListener"/> passes it to the owner's notification stream
/// (<c>conversations-changed</c>, docs/api.md), whichever writer made the change: the web, a command, a channel, a
/// provider retirement, a cascade. Identifiers only; no title or other content leaves the database this way.
/// </summary>
internal static class ConversationDirectory
{
    internal const string Channel = "harness_conversation_directory";

    // Schema 18's conversation-list part (DatabaseInitializer runs it with ConversationMessageSearch.SchemaSql as one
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

    /// <summary>
    /// When the conversation was last active, for a query whose conversation row is aliased <c>c</c>: its newest
    /// run's start, else its creation; null only for a conversation older than schema 18 without a turn.
    /// </summary>
    internal const string LastActivitySql =
        "COALESCE((SELECT max(r.created_at) FROM runs r WHERE r.conversation_id=c.id AND r.owner_user_id=c.owner_user_id), c.created_at)";
}

/// <summary>One <c>conversations-changed</c> event: a conversation of <c>AgentId</c> was created, changed or deleted,
/// or (<see cref="Resync"/>, no identifiers) changes may have been missed and the page rereads its list.</summary>
internal sealed record ConversationDirectoryChange(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AgentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId,
    string Change)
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
        if (notice is not { Owner: var owner, Agent: var agent, Conversation: var conversation, Change: "created" or "changed" or "deleted" }
            || owner == Guid.Empty || agent == Guid.Empty || conversation == Guid.Empty)
        {
            if (Logger.IsEnabled(LogLevel.Error))
                Logger.LogError("Ignored a malformed conversation list notice of {Length} characters.", payload.Length);
            return;
        }
        broadcaster.NotifyConversationChanged(owner, new(agent, conversation, notice.Change));
    }

    private sealed record Notice(Guid Owner, Guid Agent, Guid Conversation, string Change);
}
