using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Voice turn coalescing (docs/channels.md#voice-turn-coalescing), for voice bindings with
/// <c>voice_coalescing</c>. While a voice turn has not been heard yet (from its admission until its
/// reply's first audio is handed to the bridge), a newly admitted triggering utterance supersedes it:
/// the turn is cancelled (if still active) or its unplayed reply skipped, hidden from context, and one
/// combined turn carrying all of its utterances plus the waiting ones is admitted in the same
/// transaction. Once the reply is being heard, or when the turn may have had side effects or reached
/// <see cref="MaximumSupersedes"/> or <see cref="SupersedeWindow"/>, the waiting utterances are batched
/// into the next turn instead, so the agent always answers.
/// </summary>
internal static class ChannelVoiceCoalescing
{
    /// <summary>How often one batch of utterances can be superseded.</summary>
    internal const int MaximumSupersedes = 3;

    /// <summary>Supersede stops this long after the batch's first utterance was received.</summary>
    internal static readonly TimeSpan SupersedeWindow = TimeSpan.FromSeconds(20);

    /// <summary>At most this many utterances form one turn; later ones wait for the next.</summary>
    internal const int MaximumUtterances = 20;

    /// <summary>At most this many UTF-8 bytes of utterance text form one turn (the first utterance always
    /// fits on its own), far below a user message's 1 MiB capacity.</summary>
    internal const int MaximumContentBytes = 64 * 1024;

    // A bound on the waiting events one admission inspects (joined and ignored together).
    private const int MaximumInspectedEvents = 200;

    /// <summary>
    /// Built-in tools that read and change nothing, so a turn that ran them can be replaced by a turn
    /// that runs again. Every other built-in tool (exec, file edits, memory and cron edits, ask_user,
    /// yield_until, subagents, media generation or capture, skill lookup, exec_status and
    /// exec_history, which record observed jobs) makes a turn final.
    /// </summary>
    internal static readonly IReadOnlyList<string> ReadOnlyBuiltInTools =
    [
        WebSearchTool.Name,           // a search request; nothing is stored
        WebFetchTool.Name,            // an HTTP GET; the body is only returned
        FileTools.ReadName,           // reads one workspace file
        FileTools.ListName,           // lists a workspace directory
        FileTools.SearchName,         // searches workspace files
        MemoryTools.SearchName,       // reads saved memories and indexed history
        MemoryTools.GetName,          // reads one memory
        MemoryTools.ListName,         // lists recent memories
        ContextTools.StatusName,      // reports context occupancy
        CronTools.ListName,           // lists scheduled jobs
        CloakTools.StreamsName,       // Cloak discovery: lists live streams
        CloakTools.UserName           // Cloak discovery: looks up a user
    ];

    internal const string SchemaSql = """
        -- docs/channels.md#voice-turn-coalescing. On by default for voice bindings; the column is
        -- added (and existing voice bindings turned on) once, so a later owner choice is kept.
        DO $voice_coalescing$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_bindings'::regclass
                AND attname='voice_coalescing' AND NOT attisdropped) THEN
                ALTER TABLE channel_bindings ADD COLUMN voice_coalescing boolean NOT NULL DEFAULT FALSE;
                UPDATE channel_bindings SET voice_coalescing=TRUE WHERE channel_mode='voice';
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_bindings'::regclass
                AND conname='channel_bindings_voice_coalescing_voice_check') THEN
                ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_voice_coalescing_voice_check
                    CHECK (NOT voice_coalescing OR channel_mode='voice');
            END IF;
            -- Set by compare-and-set immediately before a reply's first audio reaches the bridge.
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_voice_outbox'::regclass
                AND attname='first_audio_at' AND NOT attisdropped) THEN
                ALTER TABLE channel_voice_outbox ADD COLUMN first_audio_at timestamp with time zone;
                -- A delivery already playing before the marker existed may have been heard: marked
                -- (at its claim), it is recovered as indeterminate and never superseded.
                UPDATE channel_voice_outbox SET first_audio_at=updated_at WHERE status='playing';
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_voice_outbox'::regclass
                AND conname='channel_voice_outbox_first_audio_check') THEN
                ALTER TABLE channel_voice_outbox ADD CONSTRAINT channel_voice_outbox_first_audio_check
                    CHECK (first_audio_at IS NULL OR status IN ('playing','played','indeterminate'));
            END IF;
        END $voice_coalescing$;
        -- A combined voice turn carries several inbound events; each one's run_id names the run that
        -- finally carried it.
        ALTER TABLE channel_inbound_events DROP CONSTRAINT IF EXISTS channel_inbound_events_run_id_key;
        -- One row per superseded voice turn: its id is the turn's runs.transcript_hidden_by, and
        -- generation counts the supersedes of the batch the combined turn carries.
        CREATE TABLE IF NOT EXISTS channel_voice_supersedes (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            superseded_run_id uuid NOT NULL UNIQUE REFERENCES runs(id) ON DELETE CASCADE,
            combined_run_id uuid NOT NULL UNIQUE REFERENCES runs(id) ON DELETE CASCADE,
            generation integer NOT NULL CHECK (generation >= 1),
            reason text NOT NULL CHECK (reason IN ('generating', 'before_audio')),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE,
            CHECK (superseded_run_id <> combined_run_id)
        );
        CREATE INDEX IF NOT EXISTS channel_voice_supersedes_conversation_idx
            ON channel_voice_supersedes(conversation_id, created_at);
        """;

    /// <summary>One utterance of a turn: its inbound event and the stored sender-label decision.</summary>
    internal sealed record Utterance(Guid EventId, int TurnRevision, string NativeUserId, string Label, string Content);

    /// <summary>
    /// The user message of a turn carrying <paramref name="utterances"/> (chronological): the parts are
    /// separated by a blank line, and each block of consecutive utterances of one speaker (same native
    /// user and label) starts with that speaker's prefix once. Unlabelled utterances (the binding was
    /// not multi-user when they were first projected) carry no prefix. Prefix-like text inside every
    /// part of a combined turn is neutralized, labelled or not, so the only prefixes in it start parts:
    /// an unlabelled part beside labelled ones cannot pose as another speaker's part. One utterance is
    /// exactly its ordinary projection.
    /// </summary>
    internal static string Combine(IReadOnlyList<Utterance> utterances)
    {
        if (utterances.Count == 0) throw new ArgumentException("A turn carries at least one utterance.", nameof(utterances));
        if (utterances.Count == 1)
            return ChannelInboundContent.Project(utterances[0].Content, utterances[0].Label, null, null, null, null);
        var builder = new StringBuilder();
        Utterance? previous = null;
        foreach (var utterance in utterances)
        {
            if (previous is not null) builder.Append("\n\n");
            var continues = previous is not null && previous.NativeUserId == utterance.NativeUserId
                && previous.Label == utterance.Label;
            builder.Append(continues || utterance.Label.Length == 0
                ? ChannelSenderLabel.Neutralize(utterance.Content)
                : ChannelInboundContent.Project(utterance.Content, utterance.Label, null, null, null, null));
            previous = utterance;
        }
        return builder.ToString();
    }

    /// <summary>
    /// The turn's request identity, deterministic in its events and their revisions, so a replay
    /// compares the same content hash. One utterance keeps the ordinary channel identity.
    /// </summary>
    internal static string RequestId(IReadOnlyList<Utterance> utterances)
    {
        if (utterances.Count == 1) return $"channel:{utterances[0].EventId:N}:{utterances[0].TurnRevision}";
        var identity = string.Join('\n', utterances.Select(item => $"{item.EventId:N}:{item.TurnRevision}"));
        return "channel-voice:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static int ContentBytes(Utterance utterance) => Encoding.UTF8.GetByteCount(utterance.Content);

    /// <summary>The waiting address the head event was claimed from.</summary>
    internal sealed record Route(Guid OwnerUserId, Guid AccountId, Guid BindingId, Guid ConversationId,
        ChannelNativeAddress Address, bool MultiUser, string? RequiredAgentName);

    internal sealed record Waiting(IReadOnlyList<Utterance> Joined, IReadOnlyList<(Guid EventId, string Disposition)> Ignored);

    /// <summary>
    /// The events waiting behind the head at its address, in FIFO order and locked: each triggering
    /// utterance of an enabled allowed speaker joins (within the remaining count and byte budget), and
    /// each one the head's admission would have ignored on its own (unknown speaker, agent name not
    /// spoken) is ignored with the same disposition. The scan stops at the first message that cannot be
    /// taken now (another mode, a claimed or annotated message, or the budget), so the inbox's message
    /// order stays strictly FIFO (commands are outside that order, as in the inbox claim).
    /// </summary>
    internal static async Task<Waiting> ReadWaitingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Route route, Guid headId, DateTime headCreatedAt, int remainingUtterances, long remainingBytes,
        CancellationToken cancellationToken)
    {
        var joined = new List<Utterance>();
        var ignored = new List<(Guid, string)>();
        if (remainingUtterances <= 0) return new(joined, ignored);
        await using var command = new NpgsqlCommand("""
            SELECT e.id, e.turn_revision, e.native_user_id, e.native_user_display_name, e.content, e.sender_label,
                   e.status='received' AND e.channel_mode='voice' AND e.content IS NOT NULL AND e.question_id IS NULL
                       AND e.native_reply_message_id IS NULL AND e.native_attachments='[]'::jsonb
                       AND e.disposition IS DISTINCT FROM 'attachment_cleanup_pending',
                   u.id IS NOT NULL, u.display_name, e.native_user_name
            FROM channel_inbound_events e
            LEFT JOIN channel_allowed_users u
              ON u.binding_id=@binding AND u.owner_user_id=e.owner_user_id
             AND u.native_user_id=e.native_user_id AND u.enabled
            WHERE e.owner_user_id=@owner AND e.account_id=@account AND e.kind='message'
              AND e.native_scope_id IS NOT DISTINCT FROM @scope_id
              AND e.native_conversation_id=@native_conversation
              AND e.native_thread_id IS NOT DISTINCT FROM @thread_id
              AND e.status IN ('received','processing')
              AND (e.created_at, e.id) > (@head_created, @head)
            ORDER BY e.created_at, e.id
            LIMIT @limit
            FOR UPDATE OF e;
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", route.BindingId);
        command.Parameters.AddWithValue("owner", route.OwnerUserId);
        command.Parameters.AddWithValue("account", route.AccountId);
        ChannelInboxStore.AddNullableText(command, "scope_id", route.Address.ScopeId);
        command.Parameters.AddWithValue("native_conversation", route.Address.ConversationId);
        ChannelInboxStore.AddNullableText(command, "thread_id", route.Address.ThreadId);
        command.Parameters.AddWithValue("head_created", NpgsqlDbType.TimestampTz, headCreatedAt);
        command.Parameters.AddWithValue("head", headId);
        command.Parameters.AddWithValue("limit", MaximumInspectedEvents);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.GetBoolean(6)) break;
            var id = reader.GetGuid(0);
            var content = reader.GetString(4);
            if (!reader.GetBoolean(7))
            {
                ignored.Add((id, "not_authorized"));
                continue;
            }
            if (route.RequiredAgentName is { } name && !ChannelAgentNameMatcher.IsPresent(content, name))
            {
                ignored.Add((id, "agent_name_not_present"));
                continue;
            }
            var label = reader.IsDBNull(5)
                ? ChannelSenderLabel.Decide(route.MultiUser, reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(8) ? null : reader.GetString(8))
                : reader.GetString(5);
            var utterance = new Utterance(id, reader.GetInt32(1), reader.GetString(2), label, content);
            remainingBytes -= ContentBytes(utterance);
            if (remainingBytes < 0) break;
            joined.Add(utterance);
            if (joined.Count == remainingUtterances) break;
        }
        return new(joined, ignored);
    }

    /// <summary>A voice turn that a combined turn may replace, with the utterances it carries.</summary>
    internal sealed record Candidate(Guid RunId, bool Active, DateTime? StartedAt, int Generation,
        IReadOnlyList<Utterance> Utterances);

    /// <summary>
    /// The conversation's latest run: whether it is active, whether its rows were locked by other work
    /// (no decision now: the head waits and retries), and the supersede candidate it is.
    /// </summary>
    internal sealed record Latest(bool Active, bool Contended, Candidate? Candidate);

    /// <summary>
    /// The conversation's latest run, row-locked, when it is still in the coalescing window and may be
    /// superseded: a visible ordinary-context voice turn of this binding and address, active (queued or
    /// running) or terminal with a reply (succeeded or failed), within the bounds, that has not run a tool
    /// with possible side effects (<see cref="ReadOnlyBuiltInTools"/>, read-only MCP tools and MCP
    /// resource tools aside), and not followed by an explicit context reset of its scope. A claimed turn's provider must run tools through Harness
    /// (<see cref="ProviderCapabilities.DeferredToolExecution"/>), where every tool start is recorded
    /// before it executes; a provider that runs tools inside its own process could have started one
    /// unseen. Locks the conversation row (waiting, as every admission does), then the run and its tool
    /// rows, so no tool can start and no provider turn can be recorded between this decision and the
    /// caller's commit (output saved without the run lock, such as reasoning, can still land; it belongs
    /// to the run the caller hides). The run worker locks a run before its conversation, so the run and
    /// tool locks never wait: rows locked by other work make the result <see cref="Latest.Contended"/>.
    /// <see cref="Latest.Active"/> tells whether the latest run is queued or running, whether or not it
    /// can be superseded. Whether a terminal turn's reply is still unheard is the caller's
    /// compare-and-set (<see cref="SkipUnheardReplyAsync"/>).
    /// </summary>
    internal static async Task<Latest> ReadLatestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Route route, ProviderPluginDescriptorCatalog? providerPlugins, CancellationToken cancellationToken)
    {
        Guid? latest;
        await using (var command = new NpgsqlCommand("""
            SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE;
            SELECT id FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner
            ORDER BY created_at DESC, id DESC LIMIT 1;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", route.ConversationId);
            command.Parameters.AddWithValue("owner", route.OwnerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.NextResultAsync(cancellationToken);
            latest = await reader.ReadAsync(cancellationToken) ? reader.GetGuid(0) : null;
        }
        if (latest is not { } runId) return new(false, false, null);
        await using (var command = new NpgsqlCommand(
            "SELECT 1 FROM runs WHERE id=@run FOR NO KEY UPDATE SKIP LOCKED", connection, transaction))
        {
            command.Parameters.AddWithValue("run", runId);
            if (await command.ExecuteScalarAsync(cancellationToken) is null) return new(true, true, null);
        }

        string status;
        DateTime? startedAt;
        string? providerType;
        bool shaped;
        int generation;
        bool inWindow;
        await using (var command = new NpgsqlCommand("""
            SELECT r.status, r.started_at, r.provider_type,
                   r.transcript_hidden_by IS NULL AND scope.kind='ordinary'
                   AND r.id=(SELECT id FROM runs WHERE conversation_id=@conversation
                       ORDER BY created_at DESC, id DESC LIMIT 1)
                   AND origin.binding_id IS NOT DISTINCT FROM @binding AND origin.account_id=@account
                   AND origin.kind='message' AND origin.channel_mode='voice' AND origin.status='admitted'
                   AND origin.native_scope_id IS NOT DISTINCT FROM @scope_id
                   AND origin.native_conversation_id=@native_conversation
                   AND origin.native_thread_id IS NOT DISTINCT FROM @thread_id
                   AND NOT EXISTS (SELECT 1 FROM cron_job_runs WHERE run_id=r.id)
                   AND NOT EXISTS (SELECT 1 FROM subagent_tasks WHERE child_conversation_id=r.conversation_id)
                   AND NOT EXISTS (SELECT 1 FROM coding_conversations WHERE conversation_id=r.conversation_id)
                   AND NOT EXISTS (SELECT 1 FROM coding_rewinds WHERE conversation_id=r.conversation_id AND state='pending')
                   -- An explicit context reset recorded after this turn was its cutoff or came later:
                   -- hiding the turn would roll the reset back (TranscriptVisibility), and the next
                   -- utterance belongs after the reset anyway, so it is its own turn.
                   AND (scope.context_reset_at IS NULL OR scope.context_reset_at < r.created_at),
                   COALESCE((SELECT generation FROM channel_voice_supersedes WHERE combined_run_id=r.id), 0),
                   COALESCE((SELECT min(e.created_at) FROM channel_inbound_events e
                       WHERE e.run_id=r.id AND e.owner_user_id=r.owner_user_id) > clock_timestamp() - @window, FALSE)
            FROM runs r
            JOIN execution_scopes scope ON scope.id=r.execution_scope_id
            LEFT JOIN channel_inbound_events origin
              ON origin.id=r.channel_origin_event_id AND origin.owner_user_id=r.owner_user_id
            WHERE r.id=@run;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("conversation", route.ConversationId);
            command.Parameters.AddWithValue("binding", route.BindingId);
            command.Parameters.AddWithValue("account", route.AccountId);
            ChannelInboxStore.AddNullableText(command, "scope_id", route.Address.ScopeId);
            command.Parameters.AddWithValue("native_conversation", route.Address.ConversationId);
            ChannelInboxStore.AddNullableText(command, "thread_id", route.Address.ThreadId);
            command.Parameters.AddWithValue("window", SupersedeWindow);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            status = reader.GetString(0);
            startedAt = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            providerType = reader.IsDBNull(2) ? null : reader.GetString(2);
            shaped = !reader.IsDBNull(3) && reader.GetBoolean(3);
            generation = reader.GetInt32(4);
            inWindow = reader.GetBoolean(5);
        }
        var isActive = status is "queued" or "running";
        var refused = new Latest(isActive, false, null);
        if (!shaped || !inWindow || generation >= MaximumSupersedes || status is not ("queued" or "running" or "succeeded" or "failed"))
            return refused;
        // An unclaimed (queued) run has executed nothing; a claimed one is judged by its provider snapshot.
        if (status != "queued" && !(providerType is not null && providerPlugins is not null && providerPlugins.TryGet(providerType, out var descriptor)
                && descriptor.Supports(ProviderCapabilities.DeferredToolExecution)
                && !descriptor.Supports(ProviderCapabilities.InlineToolExecution)))
            return refused;

        await using (var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM tool_executions WHERE run_id=@run)
                = (SELECT count(*) FROM (SELECT 1 FROM tool_executions WHERE run_id=@run
                    FOR NO KEY UPDATE SKIP LOCKED) locked);
            SELECT NOT EXISTS (
                SELECT 1 FROM tool_executions te
                JOIN runs r ON r.id=te.run_id
                WHERE te.run_id=@run AND te.started_at IS NOT NULL
                  AND NOT COALESCE(te.provider_tool_name = ANY(@read_only), FALSE)
                  AND NOT EXISTS (
                      SELECT 1 FROM jsonb_array_elements(COALESCE(r.mcp_tools, '[]'::jsonb)) snapshot
                      JOIN mcp_server_tools tool
                        ON tool.server_id=(snapshot->>'server_id')::uuid AND tool.tool_name=snapshot->>'tool_name'
                       AND tool.owner_user_id=r.owner_user_id
                      WHERE snapshot->>'harness_name'=te.provider_tool_name
                        AND (tool.read_only OR tool.kind IN ('resource_read','resource_list'))));
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("read_only", ReadOnlyBuiltInTools.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.GetBoolean(0)) return new(isActive, true, null);
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.GetBoolean(0)) return refused;
        }

        var utterances = new List<Utterance>();
        await using (var command = new NpgsqlCommand("""
            SELECT id, turn_revision, native_user_id, content, sender_label,
                   status='admitted' AND kind='message' AND channel_mode='voice'
                   AND content IS NOT NULL AND sender_label IS NOT NULL
            FROM channel_inbound_events
            WHERE run_id=@run AND owner_user_id=@owner
            ORDER BY created_at, id
            FOR UPDATE;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("owner", route.OwnerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.GetBoolean(5)) return refused;
                utterances.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(4),
                    reader.GetString(3)));
            }
        }
        return utterances.Count == 0 ? refused : new(isActive, false, new(runId, isActive, startedAt, generation, utterances));
    }

    /// <summary>
    /// The supersede side of the first-audio compare-and-set: marks the terminal turn's reply skipped
    /// while its first audio has not been handed to the bridge (queued, or claimed but still being
    /// synthesized), creating the skipped row when the reply was not projected yet. False when the reply
    /// is already being heard (or was otherwise settled): the turn then stays, and is spoken.
    /// </summary>
    internal static async Task<bool> SkipUnheardReplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_voice_outbox (
                id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                native_scope_id, native_conversation_id, content, status, last_error, completed_at, created_at)
            SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.binding_id, e.id, r.id,
                   e.native_scope_id, e.native_conversation_id,
                   COALESCE(CASE WHEN r.status='succeeded' THEN terminal.content END,
                       'Harness could not complete that request.'),
                   'skipped', @reason, clock_timestamp(), r.created_at
            FROM runs r
            JOIN channel_inbound_events e ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
            LEFT JOIN LATERAL (
                SELECT content FROM messages
                WHERE run_id=r.id AND owner_user_id=r.owner_user_id AND role='assistant'
                ORDER BY run_sequence DESC, created_at DESC, id DESC LIMIT 1
            ) terminal ON TRUE
            WHERE r.id=@run
            ON CONFLICT (source_run_id) WHERE source_run_id IS NOT NULL DO UPDATE
            SET status='skipped', lease_until=NULL, last_error=EXCLUDED.last_error,
                completed_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE channel_voice_outbox.status IN ('queued','playing')
              AND channel_voice_outbox.first_audio_at IS NULL
            RETURNING id;
            """, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("reason", "Superseded before it was played: a combined voice turn answers these utterances.");
        return await command.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    /// <summary>
    /// Records an admitted combined turn: the supersede (when it replaced <paramref name="superseded"/>),
    /// every carried event's run (superseded, head and joined alike), and the ignored waiting events.
    /// </summary>
    internal static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Route route, Guid combinedRunId, Candidate? superseded, Guid? supersedeId, IReadOnlyList<Utterance> joined,
        IReadOnlyList<(Guid EventId, string Disposition)> ignored, CancellationToken cancellationToken)
    {
        if (superseded is not null)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO channel_voice_supersedes (
                    id, owner_user_id, conversation_id, superseded_run_id, combined_run_id, generation, reason)
                VALUES (@id, @owner, @conversation, @superseded, @combined, @generation, @reason);
                UPDATE channel_inbound_events SET run_id=@combined, updated_at=clock_timestamp()
                WHERE run_id=@superseded AND owner_user_id=@owner;
                """, connection, transaction);
            command.Parameters.AddWithValue("id", supersedeId!.Value);
            command.Parameters.AddWithValue("owner", route.OwnerUserId);
            command.Parameters.AddWithValue("conversation", route.ConversationId);
            command.Parameters.AddWithValue("superseded", superseded.RunId);
            command.Parameters.AddWithValue("combined", combinedRunId);
            command.Parameters.AddWithValue("generation", superseded.Generation + 1);
            command.Parameters.AddWithValue("reason", superseded.Active ? "generating" : "before_audio");
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (joined.Count > 0)
        {
            await using var command = new NpgsqlCommand("""
                UPDATE channel_inbound_events e
                SET status='admitted', disposition='turn_admitted', binding_id=@binding,
                    conversation_id=@conversation, run_id=@run, sender_label=member.label,
                    lease_until=NULL, error=NULL, updated_at=clock_timestamp()
                FROM unnest(@ids::uuid[], @labels::text[]) member(id, label)
                WHERE e.id=member.id AND e.owner_user_id=@owner AND e.status='received';
                """, connection, transaction);
            command.Parameters.AddWithValue("binding", route.BindingId);
            command.Parameters.AddWithValue("conversation", route.ConversationId);
            command.Parameters.AddWithValue("run", combinedRunId);
            command.Parameters.AddWithValue("owner", route.OwnerUserId);
            command.Parameters.AddWithValue("ids", joined.Select(item => item.EventId).ToArray());
            command.Parameters.AddWithValue("labels", joined.Select(item => item.Label).ToArray());
            if (await command.ExecuteNonQueryAsync(cancellationToken) != joined.Count)
                throw new InvalidOperationException("A waiting voice event changed while its combined turn was admitted.");
        }
        if (ignored.Count > 0)
        {
            await using var command = new NpgsqlCommand("""
                UPDATE channel_inbound_events e
                SET status='ignored', disposition=member.disposition, lease_until=NULL, error=NULL,
                    updated_at=clock_timestamp()
                FROM unnest(@ids::uuid[], @dispositions::text[]) member(id, disposition)
                WHERE e.id=member.id AND e.owner_user_id=@owner AND e.status='received';
                """, connection, transaction);
            command.Parameters.AddWithValue("owner", route.OwnerUserId);
            command.Parameters.AddWithValue("ids", ignored.Select(item => item.EventId).ToArray());
            command.Parameters.AddWithValue("dispositions", ignored.Select(item => item.Disposition).ToArray());
            if (await command.ExecuteNonQueryAsync(cancellationToken) != ignored.Count)
                throw new InvalidOperationException("A waiting voice event changed while it was being ignored.");
        }
    }
}
