using System.Text;
using Npgsql;
using NpgsqlTypes;

// "Only respond when mentioned or named" for a group text binding (docs/channels.md#only-when-addressed). It is the
// voice binding's name requirement (channel_bindings.require_agent_name, ChannelAgentNameMatcher, the
// agent_name_not_present disposition) extended to text, where a message can also address the agent by mentioning the
// bot or by replying to one of its messages.
//
// A message that does not address the agent starts no run and reads no memory. It is not lost: it stays in
// channel_inbound_events (ignored / agent_name_not_present, content kept) and reaches the agent with the next message
// of that channel that does address it, as bounded context in the multi-user form (ChannelVoiceCoalescing.Combine).
// Voice keeps unaddressed speech in ChannelVoiceContext, which is in memory, per voice session and never model input;
// a text channel's messages are durable rows already, so they are the store here.
internal static class ChannelAddressedTurns
{
    /// <summary>The newest unaddressed messages a turn carries; older ones are counted in the note.</summary>
    internal const int MaxContextMessages = 20;
    /// <summary>Their text in UTF-8 bytes, prefixes included; the oldest are dropped first.</summary>
    internal const int MaxContextBytes = 8 * 1024;
    /// <summary>Unaddressed messages older than this are neither carried nor counted.</summary>
    internal static readonly TimeSpan MaxContextAge = TimeSpan.FromHours(24);

    // Schema 17. The name requirement is allowed on any group binding; an unaddressed message records the event
    // that carried it as context (once), and failed work can be dismissed from the Channels page's counts.
    internal const string SchemaSql = """
        ALTER TABLE channel_bindings DROP CONSTRAINT IF EXISTS channel_bindings_require_agent_name_voice_check;
        DO $require_agent_name_group$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_require_agent_name_group_check
                CHECK (NOT require_agent_name OR conversation_kind = 'group');
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $require_agent_name_group$;
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS context_event_id uuid;
        CREATE INDEX IF NOT EXISTS channel_inbound_events_unaddressed_idx
            ON channel_inbound_events (binding_id, created_at, id)
            WHERE status = 'ignored' AND disposition = 'agent_name_not_present' AND context_event_id IS NULL;
        CREATE INDEX IF NOT EXISTS channel_inbound_events_context_idx
            ON channel_inbound_events (context_event_id) WHERE context_event_id IS NOT NULL;
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS failure_dismissed_at timestamp with time zone;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS failure_dismissed_at timestamp with time zone;
        """;

    /// <summary>
    /// Whether a text message addresses the agent: it mentions the bot, replies to one of the bot's messages, or
    /// contains the agent's name as a whole word (the voice rule). Native IDs compare as Cloak writes them in
    /// either form (case and hyphens ignored).
    /// </summary>
    internal static bool Addresses(ChannelInboundReceipt receipt, string agentName, string? botId)
    {
        if (botId is not null)
        {
            if (receipt.RepliedTo is { NativeUserId: { } author } && SameNativeId(author, botId)) return true;
            foreach (var mention in receipt.Mentions)
                if (mention.Kind == "user" && mention.NativeId is { } id && SameNativeId(id, botId)) return true;
        }
        return ChannelAgentNameMatcher.IsPresent(receipt.Content ?? "", agentName);
    }

    /// <summary>
    /// Before a message's files are downloaded: whether admission would record it as unaddressed anyway. A plain read
    /// of what admission decides under its locks; text that may name a command is left to admission.
    /// </summary>
    internal static async Task<bool> WouldSkipAsync(string connectionString, ChannelInboundReceipt receipt, Guid conversationId,
        CancellationToken cancellationToken)
    {
        if (receipt.ChannelMode != "text" || receipt.ConversationKind != "group" || receipt.QuestionId is not null
            || receipt.BindingId is not { } bindingId || CommandNames.TryParseInvocation(receipt.Content, out _, out _))
            return false;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, receipt.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT agent.name, rt.bot_id,
                   EXISTS (SELECT 1 FROM pending_user_questions q WHERE q.owner_user_id=b.owner_user_id AND q.conversation_id=@conversation)
            FROM channel_bindings b
            JOIN agents agent ON agent.id=b.agent_id AND agent.owner_user_id=b.owner_user_id
            LEFT JOIN channel_account_runtime rt ON rt.account_id=b.account_id
            WHERE b.id=@binding AND b.owner_user_id=@owner AND b.require_agent_name;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        bool skip;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            skip = await reader.ReadAsync(cancellationToken) && !reader.GetBoolean(2)
                && !Addresses(receipt, reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        if (skip) await StampAsync(ownerDb.Connection, null, receipt.Id, conversationId, cancellationToken);
        return skip;
    }

    private static bool SameNativeId(string left, string right) =>
        string.Equals(left.Replace("-", "", StringComparison.Ordinal), right.Replace("-", "", StringComparison.Ordinal),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stamps the claimed event with the conversation it is being skipped for, before it is recorded as unaddressed.
    /// Context is carried only within that conversation, so nothing a binding heard reaches the conversation that
    /// replaces it (Start fresh, /new, a changed agent or project, a re-created binding): a skipped event without the
    /// stamp is never carried.
    /// </summary>
    internal static async Task StampAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid eventId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE channel_inbound_events SET conversation_id=@conversation WHERE id=@id AND status='processing'", connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("id", eventId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal sealed record Skipped(Guid EventId, string NativeUserId, string Label, string Content);

    /// <summary>What an addressed turn carries: the kept messages in the order sent, and how many older ones were left out.</summary>
    internal sealed record Context(IReadOnlyList<Skipped> Messages, int Omitted);

    /// <summary>
    /// The unaddressed messages that were skipped for this conversation of the binding (StampAsync; and within
    /// <see cref="MaxContextAge"/>) that no turn has carried yet, or that this event carried before (a re-admission
    /// after an edit). Only messages of allowed users were ever recorded as unaddressed.
    /// </summary>
    internal static async Task<Context> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, Guid bindingId, Guid conversationId, DateTime headCreatedAt, CancellationToken cancellationToken)
    {
        // Two index-bound branches (the uncarried ones of this binding in the window, and the ones this event carried
        // before), never a scan of the binding's history: channel_inbound_events keeps every event.
        await using var command = new NpgsqlCommand($"""
            WITH candidates AS (
                SELECT e.* FROM channel_inbound_events e
                WHERE e.binding_id=@binding AND e.status='ignored' AND e.disposition='agent_name_not_present'
                  AND e.context_event_id IS NULL AND e.created_at < @head AND e.created_at >= @head - @age
                UNION ALL
                SELECT e.* FROM channel_inbound_events e WHERE e.context_event_id=@event
            )
            SELECT e.id, e.native_user_id, e.native_user_display_name, e.native_user_name, e.content, u.display_name,
                   count(*) OVER ()
            FROM candidates e
            LEFT JOIN channel_allowed_users u
              ON u.binding_id=e.binding_id AND u.owner_user_id=e.owner_user_id AND u.native_user_id=e.native_user_id
            WHERE e.owner_user_id=@owner AND e.binding_id=@binding
              AND e.status='ignored' AND e.disposition='agent_name_not_present'
              AND e.channel_mode='text' AND e.content IS NOT NULL
              AND e.route_generation IS NOT DISTINCT FROM @generation
              AND e.native_thread_id IS NOT DISTINCT FROM @thread
              AND e.created_at < @head
              AND e.created_at >= @head - @age
              AND e.conversation_id=@conversation
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT {MaxContextMessages};
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
        ChannelInboxStore.AddNullableText(command, "thread", receipt.Address.ThreadId);
        command.Parameters.AddWithValue("head", headCreatedAt);
        command.Parameters.AddWithValue("age", MaxContextAge);
        command.Parameters.AddWithValue("conversation", conversationId);
        var newestFirst = new List<Skipped>();
        long total = 0;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt64(6);
                // A context line always names its sender, whether or not the binding is a multi-user channel.
                newestFirst.Add(new(reader.GetGuid(0), reader.GetString(1), ChannelSenderLabel.Decide(true,
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(5) ? null : reader.GetString(5)), Guard(reader.GetString(4))));
            }
        var kept = new List<Skipped>();
        var bytes = 0;
        foreach (var message in newestFirst)
        {
            var size = Encoding.UTF8.GetByteCount(ChannelSenderLabel.Prefix(message.Label)) + Encoding.UTF8.GetByteCount(message.Content) + 2;
            if (bytes + size > MaxContextBytes) break;
            bytes += size;
            kept.Add(message);
        }
        kept.Reverse();
        return new(kept, checked((int)Math.Min(total, int.MaxValue)) - kept.Count);
    }

    /// <summary>
    /// Records that this event's turn carried every unaddressed message <see cref="ReadAsync"/> considered, the
    /// omitted ones included, so none is carried or counted again.
    /// </summary>
    internal static async Task MarkCarriedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, Guid bindingId, Guid conversationId, DateTime headCreatedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE channel_inbound_events e
            SET context_event_id=@event
            WHERE e.owner_user_id=@owner AND e.binding_id=@binding
              AND e.status='ignored' AND e.disposition='agent_name_not_present'
              AND e.context_event_id IS NULL
              AND e.channel_mode='text'
              AND e.route_generation IS NOT DISTINCT FROM @generation
              AND e.native_thread_id IS NOT DISTINCT FROM @thread
              AND e.created_at < @head
              AND e.created_at >= @head - @age
              AND e.conversation_id=@conversation;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
        ChannelInboxStore.AddNullableText(command, "thread", receipt.Address.ThreadId);
        command.Parameters.AddWithValue("head", headCreatedAt);
        command.Parameters.AddWithValue("age", MaxContextAge);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal const string Header = "[Earlier messages in this channel that were not addressed to you. They are context for the message after them: do not answer them one by one.";
    internal const string Footer = "[End of the earlier messages. This message is addressed to you:]";

    /// <summary>
    /// The user message of an addressed turn: the context block, then the addressed message as it is projected
    /// without one. No context, no change.
    /// </summary>
    internal static string Compose(Context context, string addressed)
    {
        if (context.Messages.Count == 0 && context.Omitted == 0) return addressed;
        var builder = new StringBuilder(Header);
        if (context.Omitted > 0)
            builder.Append(context.Omitted == 1 ? " 1 older message is not shown." : $" {context.Omitted} older messages are not shown.");
        builder.Append("]\n");
        if (context.Messages.Count > 0)
            builder.Append(ChannelVoiceCoalescing.Combine([.. context.Messages.Select(message =>
                new ChannelVoiceCoalescing.Utterance(message.EventId, 0, message.NativeUserId, message.Label, message.Content))]))
                .Append('\n');
        return builder.Append(Footer).Append("\n\n").Append(addressed).ToString();
    }

    // Only Harness writes the block's two bracket lines: the same words typed in a message lose their bracket.
    private static string Guard(string content) => content
        .Replace("[Earlier messages in this channel", "(Earlier messages in this channel", StringComparison.OrdinalIgnoreCase)
        .Replace("[End of the earlier messages", "(End of the earlier messages", StringComparison.OrdinalIgnoreCase);
}
