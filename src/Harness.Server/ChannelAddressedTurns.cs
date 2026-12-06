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
    /// calls the agent by name (the voice rule, <see cref="ChannelAgentNameMatcher.Classify"/>). Native IDs compare as Cloak writes them in
    /// either form (case and hyphens ignored).
    /// </summary>
    internal static bool Addresses(ChannelInboundReceipt receipt, string agentName, string? botId) =>
        AddressReason(receipt, agentName, botId) is not null;

    internal static string? AddressReason(ChannelInboundReceipt receipt, string agentName, string? botId)
    {
        if (botId is not null)
        {
            if (receipt.RepliedTo is { NativeUserId: { } author } && SameNativeId(author, botId)) return "native";
            foreach (var mention in receipt.Mentions)
                if (mention.Kind == "user" && mention.NativeId is { } id && SameNativeId(id, botId)) return "native";
        }
        return ChannelAgentNameMatcher.Classify(receipt.Content ?? "", agentName, speech: receipt.ChannelMode == "voice") == ChannelNameUse.Called
            ? "call" : null;
    }

    /// <summary>
    /// The disposition detail of a message that does not address the agent: <see cref="ChannelAgentNameMatcher.NameMentionedDetail"/>
    /// when it names the agent without calling it, else null (the name is absent).
    /// </summary>
    internal static string? UnaddressedDetail(string? content, string agentName) =>
        ChannelAgentNameMatcher.Classify(content ?? "", agentName) == ChannelNameUse.Mentioned
            ? ChannelAgentNameMatcher.NameMentionedDetail : null;

    /// <summary>
    /// Before downloading files, stamp an unaddressed message under the owner, source, binding and agent locks.
    /// An edit, rotation or rename preceding this decision must reach admission with its current context.
    /// </summary>
    internal static async Task<(bool Skip, string? Detail)> TryStampUnaddressedAsync(string connectionString, ChannelInboundReceipt receipt,
        Guid conversationId, CancellationToken cancellationToken, ChannelReplyAdmission.Verdict? modelVerdict = null)
    {
        if (receipt.ChannelMode != "text" || receipt.ConversationKind != "group" || receipt.QuestionId is not null
            || ChannelReplyAdmission.HasRecordedModelWake(receipt, conversationId)
            || receipt.BindingId is not { } bindingId || CommandNames.TryParseInvocation(receipt.Content, out _, out _))
            return (false, null);
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, receipt.OwnerUserId, cancellationToken);
        if (!await ChannelSourceGeneration.FromReceipt(receipt).TryLockAsync(ownerDb.Connection, ownerDb.Transaction, cancellationToken))
            return (false, null);
        await using var command = new NpgsqlCommand("""
            SELECT agent.name, rt.bot_id,
                   EXISTS (SELECT 1 FROM pending_user_questions q WHERE q.owner_user_id=b.owner_user_id AND q.conversation_id=@conversation),
                   b.sidechat_enabled AND b.multi_user, agent.gender
            FROM channel_bindings b
            JOIN agents agent ON agent.id=b.agent_id AND agent.owner_user_id=b.owner_user_id
            LEFT JOIN channel_account_runtime rt ON rt.account_id=b.account_id
            LEFT JOIN channel_binding_subconversations sc ON sc.binding_id=b.id AND sc.owner_user_id=b.owner_user_id
                AND b.routing_mode='subconversation' AND sc.native_subconversation_id=@thread AND sc.native_available
            WHERE b.id=@binding AND b.owner_user_id=@owner AND b.require_agent_name
              AND harness_channel_lineage_current(b.id,@route,@connection)
              AND (b.routing_mode='single' OR sc.id IS NOT NULL) AND COALESCE(sc.conversation_id,b.conversation_id)=@conversation
            FOR SHARE OF b, agent;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.Add("route", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
        command.Parameters.Add("connection", NpgsqlDbType.Bigint).Value = (object?)receipt.ConnectionGeneration ?? DBNull.Value;
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        ChannelInboxStore.AddNullableText(command, "thread", receipt.Address.ThreadId);
        bool skip;
        string? detail = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return (false, null);
            var agentName = reader.GetString(0);
            var agentGender = reader.IsDBNull(4) ? null : reader.GetString(4);
            var modelStillApplies = ChannelReplyAdmission.CanScore(receipt, reader.GetBoolean(3));
            skip = !reader.GetBoolean(2) && !Addresses(receipt, agentName, reader.IsDBNull(1) ? null : reader.GetString(1))
                && (!modelStillApplies || modelVerdict is { Admits: false } && modelVerdict.ConversationId == conversationId
                    && modelVerdict.AgentName == agentName && modelVerdict.AgentGender == agentGender);
            if (skip) detail = UnaddressedDetail(receipt.Content, agentName) ?? "none";
        }
        if (skip)
        {
            await StampAsync(ownerDb.Connection, ownerDb.Transaction, receipt.Id, conversationId, cancellationToken);
            await ownerDb.Transaction.CommitAsync(cancellationToken);
        }
        return (skip, detail);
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
    internal static async Task StampAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        // An event that carried context before (admitted, then edited so that it no longer addresses the agent)
        // gives that context back: the next addressed turn carries it.
        await using var command = new NpgsqlCommand("""
            UPDATE channel_inbound_events SET conversation_id=@conversation WHERE id=@id AND status='processing';
            UPDATE channel_inbound_events SET context_event_id=NULL WHERE context_event_id=@id;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("id", eventId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// A deleted event's turn never ran to its end: the context it had been given is carried by the next addressed turn.
    /// </summary>
    internal static async Task<Guid[]> ReleaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE channel_inbound_events SET context_event_id=NULL WHERE context_event_id=@id RETURNING id", connection, transaction);
        command.Parameters.AddWithValue("id", eventId);
        var released = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) released.Add(reader.GetGuid(0));
        return [.. released];
    }

    /// <summary>
    /// A native delete or edit of a message that was recorded as unaddressed (the source row is locked by the caller).
    /// Deleted: its text is erased, so it can never be carried. Edited before any turn carried it: it returns to the
    /// inbox with the new text and is decided again, so it becomes an addressed turn if it now addresses the agent and
    /// is otherwise carried as edited. Null when the row is not such a message, or (an edit) a turn already carried it.
    /// </summary>
    internal static async Task<(long Revision, string Disposition)?> MutateUnaddressedAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid eventId, string? editedContent, string? editedAttachmentsJson, long revision,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(editedContent is null
            ? """
              UPDATE channel_inbound_events
              SET content=NULL, native_attachments='[]'::jsonb, voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                  disposition='message_deleted', updated_at=clock_timestamp()
              WHERE id=@id AND status='ignored' AND disposition='agent_name_not_present' AND source_mutation_revision=@revision
              RETURNING source_mutation_revision;
              """
            : """
              UPDATE channel_inbound_events
              SET content=@content, native_attachments=@attachments::jsonb, voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                  turn_revision=turn_revision + 1,
                  status='received', disposition='message_edited', available_at=clock_timestamp(), lease_until=NULL,
                  updated_at=clock_timestamp()
              WHERE id=@id AND status='ignored' AND disposition='agent_name_not_present' AND context_event_id IS NULL
                AND source_mutation_revision=@revision
              RETURNING source_mutation_revision;
              """, connection, transaction);
        command.Parameters.AddWithValue("id", eventId);
        command.Parameters.AddWithValue("revision", revision);
        if (editedContent is not null)
        {
            command.Parameters.AddWithValue("content", editedContent);
            command.Parameters.AddWithValue("attachments", editedAttachmentsJson ?? "[]");
        }
        if (await command.ExecuteScalarAsync(cancellationToken) is not long updated) return null;
        if (editedContent is null) await ReformQueuedTurnAsync(connection, transaction, eventId, cancellationToken);
        return (updated, editedContent is null ? "unaddressed_message_deleted" : "unaddressed_message_edited");
    }

    /// <summary>
    /// A deleted message that a turn already carries. While that turn has not started, its user message is formed again
    /// without the message, so the provider never receives it. A turn that has started or finished has been read by the
    /// model and keeps its stored text, which is the rule for an ordinary message deleted after its turn finished
    /// (<c>too_late</c>); unlike the deleted message's own running turn, it is not cancelled, because the request it
    /// answers was not withdrawn.
    /// </summary>
    private static async Task ReformQueuedTurnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid deletedEventId,
        CancellationToken cancellationToken)
    {
        Carrier carrier;
        Guid runId;
        await using (var find = new NpgsqlCommand("""
            SELECT c.id, c.owner_user_id, c.binding_id, c.route_generation, c.native_thread_id, c.conversation_id, c.created_at, c.run_id
            FROM channel_inbound_events d
            JOIN channel_inbound_events c ON c.id=d.context_event_id AND c.owner_user_id=d.owner_user_id
            WHERE d.id=@deleted AND c.status='admitted' AND c.run_id IS NOT NULL AND c.binding_id IS NOT NULL
              AND c.conversation_id IS NOT NULL
            FOR UPDATE OF c;
            """, connection, transaction))
        {
            find.Parameters.AddWithValue("deleted", deletedEventId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return;
            carrier = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetGuid(5), reader.GetDateTime(6));
            runId = reader.GetGuid(7);
        }
        // The run row is what a worker takes to start it: held here, a queued run stays queued until this commits.
        await using (var run = new NpgsqlCommand(
            "SELECT status='queued' AND started_at IS NULL FROM runs WHERE id=@run AND owner_user_id=@owner FOR UPDATE", connection, transaction))
        {
            run.Parameters.AddWithValue("run", runId);
            run.Parameters.AddWithValue("owner", carrier.OwnerUserId);
            if (await run.ExecuteScalarAsync(cancellationToken) is not true) return;
        }
        string content;
        await using (var message = new NpgsqlCommand(
            "SELECT content FROM messages WHERE run_id=@run AND role='user' FOR UPDATE", connection, transaction))
        {
            message.Parameters.AddWithValue("run", runId);
            if (await message.ExecuteScalarAsync(cancellationToken) is not string stored) return;
            content = stored;
        }
        if (!content.StartsWith(Header, StringComparison.Ordinal)) return;
        var end = content.IndexOf(Footer + "\n\n", StringComparison.Ordinal);
        if (end < 0) return;
        var reformed = Compose(await ReadAsync(connection, transaction, carrier, cancellationToken), content[(end + Footer.Length + 2)..]);
        await using var update = new NpgsqlCommand("UPDATE messages SET content=@content WHERE run_id=@run AND role='user'", connection, transaction);
        update.Parameters.AddWithValue("content", reformed);
        update.Parameters.AddWithValue("run", runId);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    internal sealed record Skipped(Guid EventId, string NativeUserId, string Label, string Content);

    /// <summary>What an addressed turn carries: the kept messages in the order sent, and how many older ones were left out.</summary>
    internal sealed record Context(IReadOnlyList<Skipped> Messages, int Omitted);

    /// <summary>
    /// The unaddressed messages that were skipped for this conversation of the binding (StampAsync; and within
    /// <see cref="MaxContextAge"/>) that no turn has carried yet, or that this event carried before (a re-admission
    /// after an edit). Only messages of allowed users were ever recorded as unaddressed.
    /// </summary>
    internal static Task<Context> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, Guid bindingId, Guid conversationId, DateTime headCreatedAt, CancellationToken cancellationToken) =>
        ReadAsync(connection, transaction, new(receipt.Id, receipt.OwnerUserId, bindingId, receipt.RouteGeneration,
            receipt.Address.ThreadId, conversationId, headCreatedAt), cancellationToken);

    // The addressed event a context block belongs to, as its admission or a later re-forming reads it.
    private sealed record Carrier(Guid EventId, Guid OwnerUserId, Guid BindingId, long? RouteGeneration, string? ThreadId,
        Guid ConversationId, DateTime CreatedAt);

    private static async Task<Context> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Carrier carrier, CancellationToken cancellationToken)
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
        command.Parameters.AddWithValue("owner", carrier.OwnerUserId);
        command.Parameters.AddWithValue("binding", carrier.BindingId);
        command.Parameters.AddWithValue("event", carrier.EventId);
        command.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)carrier.RouteGeneration ?? DBNull.Value;
        ChannelInboxStore.AddNullableText(command, "thread", carrier.ThreadId);
        command.Parameters.AddWithValue("head", carrier.CreatedAt);
        command.Parameters.AddWithValue("age", MaxContextAge);
        command.Parameters.AddWithValue("conversation", carrier.ConversationId);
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
            var prefix = Encoding.UTF8.GetByteCount(ChannelSenderLabel.Prefix(message.Label)) + 2;
            var size = prefix + Encoding.UTF8.GetByteCount(message.Content);
            if (bytes + size <= MaxContextBytes)
            {
                bytes += size;
                kept.Add(message);
                continue;
            }
            // The first message that does not fit ends the block. A long one is shown by its start rather than
            // costing the turn every message (it and the older ones): one message over the limit is not no context.
            var room = MaxContextBytes - bytes - prefix - Encoding.UTF8.GetByteCount(CutNote);
            if (room >= MinimumCutBytes) kept.Add(message with { Content = CutToBytes(message.Content, room) + CutNote });
            break;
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

    /// <summary>What a context message that is shown only by its start ends with.</summary>
    internal const string CutNote = "\n[Harness shows only the first part of this message here.]";
    // Less room than this is not worth a fragment.
    private const int MinimumCutBytes = 256;

    // The longest prefix of whole characters within the byte budget.
    private static string CutToBytes(string text, int bytes)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((bytes -= rune.Utf8SequenceLength) < 0) break;
            length += rune.Utf16SequenceLength;
        }
        return text[..length].TrimEnd();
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

    /// <summary>
    /// What precedes the addressed message's own projection in its turn's user message: nothing, or the context block
    /// through its closing line. Null when the message does not hold that projection where it must be. The closing line
    /// is Harness's alone (<see cref="Guard"/>), so its first occurrence ends the block.
    /// </summary>
    internal static string? ContextLead(string message, string addressed)
    {
        if (message.StartsWith(addressed, StringComparison.Ordinal)) return "";
        if (!message.StartsWith(Header, StringComparison.Ordinal)) return null;
        var end = message.IndexOf(Footer + "\n\n", StringComparison.Ordinal);
        if (end < 0) return null;
        end += Footer.Length + 2;
        return string.CompareOrdinal(message, end, addressed, 0, addressed.Length) == 0 ? message[..end] : null;
    }

    // Only Harness writes the block's two bracket lines: the same words typed in a message lose their bracket.
    private static string Guard(string content) => content
        .Replace("[Earlier messages in this channel", "(Earlier messages in this channel", StringComparison.OrdinalIgnoreCase)
        .Replace("[End of the earlier messages", "(End of the earlier messages", StringComparison.OrdinalIgnoreCase);
}
