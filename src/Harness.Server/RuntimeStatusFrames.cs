using System.Text;
using Npgsql;

// A run's admission-time runtime status notice, persisted so every later canonical
// rebuild in the same window renders the exact bytes the provider already
// processed. The window is the retained-skill window (active compaction, provider
// configuration and reasoning effort): adopting a compaction or switching provider
// already rebuilds the prefix, and no frame of another window renders. Another
// reasoning effort or another setting of the same provider and model alone does not
// (many templates put the effort at the end of the prompt), so the frames go on under
// the new key (ContinueAsync). Frames are never message content, so
// compaction summarizer sources (durable rows) cannot contain them.
//
// Project instructions (ProjectInstructions) and coding-mode notices (CodingOverlay)
// and the project-diagnostics summary (ProjectDiagnosticsFrames) use the same anchor and window in
// their own tables. They always prefix the user
// carrier, each later frame outside the earlier ones, and render inside the status,
// so reloading reproduces the order in which they were first sent.
//
// Active memory notes (ActiveMemoryService) are per message, not per window: a note renders before its own input (or
// inside it, at a steering append's offset) whenever that message renders verbatim, across provider and effort switches,
// and always innermost, so every other frame wraps it the same way on every rebuild.
//
// A tool result note (ToolResultNotes) is the one frame at a tool result, not at a run's input: its anchor is the tool execution.
internal enum RuntimeFrameKind { Status, ProjectInstructions, Coding, ProjectDiagnostics, Nodes, SshHosts, ActiveMemory, ToolResultNote, SubagentNumber }

internal sealed record RuntimeStatusFrame(Guid AnchorMessageId, bool SystemRole, string Content,
    RuntimeFrameKind Kind = RuntimeFrameKind.Status, string? SourceSha256 = null, int Offset = 0, Guid? RunId = null);

internal static class RuntimeStatusFrames
{
    // UTF-16 code units; never more than PostgreSQL's char_length bound below.
    internal const int MaximumContentLength = 8192;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS runtime_status_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            system_role boolean NOT NULL,
            content text NOT NULL CHECK(char_length(content) BETWEEN 1 AND 8192),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS ix_runtime_status_frames_anchor ON runtime_status_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS ix_runtime_status_frames_run ON runtime_status_frames(run_id);
        """;

    // A frame renders only at its own run's sequence-0 user message in that scope.
    internal const string RenderableJoin = """
        JOIN messages anchor ON anchor.id=f.anchor_message_id AND anchor.execution_scope_id=f.scope_id
            AND anchor.run_id=f.run_id AND anchor.run_sequence=0 AND anchor.role='user'
        """;

    // Which rows of the scope in a frame table f go when a run records in @window: those of a window whose last run began
    // more than a day ago. Until then the conversation can go back to that window's model, which may still have the
    // prompt cached that it was sent.
    internal const string RetiredSql = """
        f.scope_id=@scope AND f.window_key<>@window AND NOT EXISTS (SELECT 1 FROM runtime_status_frames used
            WHERE used.scope_id=f.scope_id AND used.window_key=f.window_key AND used.created_at>clock_timestamp()-interval '1 day')
        """;

    private static readonly string[] WindowTables = ["runtime_status_frames", "project_instruction_frames", "coding_frames",
        "project_diagnostic_frames", "node_frames", "ssh_frames", "tool_result_notes", "subagent_number_frames"];

    // Every frame table as one relation: scope_id, window_key (NULL for a memory note, which has no window), the seven Read
    // columns, created_at.
    // source_sha256 is each frame's state key: the instruction file state, a coding frame's mode,
    // the project-diagnostics summary key, a tool result note's kind, or the user's number of subagents.
    internal const string FrameUnionSql = $"""
        SELECT f.scope_id,f.window_key,f.anchor_message_id,f.system_role,f.content,0 AS kind,
            NULL::text AS source_sha256,0 AS input_offset,f.run_id,f.created_at
        FROM runtime_status_frames f {RenderableJoin}
        UNION ALL
        SELECT f.scope_id,f.window_key,f.anchor_message_id,false,f.content,1,f.source_sha256,0,f.run_id,f.created_at
        FROM project_instruction_frames f {RenderableJoin}
        UNION ALL
        SELECT f.scope_id,f.window_key,f.anchor_message_id,false,f.content,2,f.mode,0,f.run_id,f.created_at
        FROM coding_frames f {RenderableJoin}
        UNION ALL
        SELECT f.scope_id,f.window_key,f.anchor_message_id,false,f.content,3,f.summary_key,0,f.run_id,f.created_at
        FROM project_diagnostic_frames f {RenderableJoin}
        UNION ALL
        SELECT f.scope_id,f.window_key,f.anchor_message_id,false,f.content,4,f.state_key,0,f.run_id,f.created_at
        FROM node_frames f {RenderableJoin}
        UNION ALL
        SELECT f.scope_id,f.window_key,f.anchor_message_id,false,f.content,5,f.state_key,0,f.run_id,f.created_at
        FROM ssh_frames f {RenderableJoin}
        UNION ALL
        SELECT f.scope_id,NULL::text,f.anchor_message_id,false,f.content,6,NULL::text,f.input_offset,f.run_id,f.created_at
        FROM active_memory_notes f {RenderableJoin} WHERE f.content IS NOT NULL
        UNION ALL
        SELECT f.scope_id,f.window_key,f.tool_execution_id,false,f.content,7,f.kind,0,f.run_id,f.created_at
        FROM tool_result_notes f
        UNION ALL
        SELECT f.scope_id,f.window_key,f.anchor_message_id,false,f.content,8,f.state_key,0,f.run_id,f.created_at
        FROM subagent_number_frames f {RenderableJoin}
        """;

    internal static RuntimeStatusFrame Read(NpgsqlDataReader reader, int offset) =>
        new(reader.GetGuid(offset), reader.GetBoolean(offset + 1), reader.GetString(offset + 2),
            reader.GetInt32(offset + 3) switch
            {
                0 => RuntimeFrameKind.Status,
                1 => RuntimeFrameKind.ProjectInstructions,
                2 => RuntimeFrameKind.Coding,
                3 => RuntimeFrameKind.ProjectDiagnostics,
                4 => RuntimeFrameKind.Nodes,
                5 => RuntimeFrameKind.SshHosts,
                6 => RuntimeFrameKind.ActiveMemory,
                7 => RuntimeFrameKind.ToolResultNote,
                8 => RuntimeFrameKind.SubagentNumber,
                _ => throw new InvalidOperationException("Runtime frame kind is unknown.")
            },
            reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4), reader.GetInt32(offset + 5), reader.GetGuid(offset + 6));

    internal static async Task<IReadOnlyList<RuntimeStatusFrame>> LoadAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid scopeId, string windowKey, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT f.anchor_message_id,f.system_role,f.content,f.kind,f.source_sha256,f.input_offset,f.run_id
            FROM ({FrameUnionSql}) f
            WHERE f.scope_id=@scope AND (f.window_key=@window OR f.window_key IS NULL)
            ORDER BY f.created_at,f.anchor_message_id,f.kind;
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("window", windowKey);
        var frames = new List<RuntimeStatusFrame>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) frames.Add(Read(reader, 0));
        return frames;
    }

    // Runs right after the canonical transcript is created and before skill
    // projection, which places "before" guidance ahead of a preceding runtime
    // instruction. A user-carrier frame is the exact prefix sent when late system
    // messages were unsupported (the same form TryProject creates).
    internal static List<HarnessMessage> Project(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<RuntimeStatusFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0) return messages.ToList();
        var byAnchor = frames.Where(frame => frame.Kind == RuntimeFrameKind.Status)
            .ToDictionary(frame => frame.AnchorMessageId);
        var toolNotes = frames.Where(frame => frame.Kind == RuntimeFrameKind.ToolResultNote)
            .ToDictionary(frame => frame.AnchorMessageId);
        var result = new List<HarnessMessage>(messages.Count + frames.Count);
        foreach (var message in ProjectInstructionsOnly(messages, frames))
        {
            if (message.Kind == HarnessMessageKind.User && message.SourceMessageId is { } source
                && byAnchor.TryGetValue(source, out var frame))
            {
                if (!frame.SystemRole)
                {
                    result.Add(message.WithRuntimeStatus(frame.Content));
                    continue;
                }
                result.Add(HarnessMessage.PersistedRuntimeStatus(frame.Content));
            }
            else if (message.Kind == HarnessMessageKind.ToolResult && message.SourceMessageId is { } tool
                && toolNotes.TryGetValue(tool, out var note))
            {
                result.Add(message.WithContent(ToolResultNotes.Render(message.Content!, ToolResultNotes.KindOf(note), note.Content)));
                continue;
            }
            result.Add(message);
        }
        HarnessTranscript.Validate(result);
        return result;
    }

    // Native continuation sends only the current run's messages (never the
    // optional status), so it receives the instruction and coding frames at its
    // input alone. Frames are in recording order; each later one wraps the earlier.
    internal static List<HarnessMessage> ProjectInstructionsOnly(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<RuntimeStatusFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(frames);
        var notes = frames.Where(frame => frame.Kind == RuntimeFrameKind.ActiveMemory)
            .GroupBy(frame => frame.AnchorMessageId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var byAnchor = frames.Where(frame => frame.Kind is RuntimeFrameKind.ProjectInstructions or RuntimeFrameKind.Coding
                or RuntimeFrameKind.ProjectDiagnostics or RuntimeFrameKind.Nodes or RuntimeFrameKind.SshHosts
                or RuntimeFrameKind.SubagentNumber)
            .GroupBy(frame => frame.AnchorMessageId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        if (byAnchor.Count == 0 && notes.Count == 0) return messages.ToList();
        var delivered = messages.Where(message => message.Delivery is not null)
            .ToLookup(message => message.Delivery!.MessageId, message => message.Delivery!.Part);
        return messages.Select(message =>
        {
            // A follow-up's note goes where the follow-up went: before its own message, as it was sent.
            if (message.Delivery is { } delivery)
                return notes.GetValueOrDefault(delivery.MessageId)?.Where(note => delivery.Part.Contains(note.Offset))
                        .Select(note => note with { Offset = delivery.TextOffset(note.Offset) }).ToArray() is { Length: > 0 } own
                    ? message.WithContent(InsertNotes(message.Content!, own)) : message;
            if (message.Kind != HarnessMessageKind.User || message.SourceMessageId is not { } source) return message;
            var content = message.Content ?? "";
            if (notes.TryGetValue(source, out var anchoredNotes))
                content = InsertNotes(content, anchoredNotes.Where(note => !delivered[source].Any(part => part.Contains(note.Offset)))
                    .Select(note => note with
                    {
                        Offset = note.Offset - delivered[source].Where(part => part.End <= note.Offset)
                        .Sum(part => part.End - part.Start)
                    }).ToArray());
            if (byAnchor.TryGetValue(source, out var anchored))
                content = anchored.Aggregate(content, (current, frame) => frame.Content + "\n\n" + current);
            return ReferenceEquals(content, message.Content) ? message : message.WithContent(content);
        }).ToList();
    }

    /// <summary>
    /// The active memory notes of one message, innermost: the note of the message itself precedes its text, and a note of a
    /// steering append kept in the text is inserted where that append starts, each across a blank line. Offsets come from
    /// append-only content (an edit retires the notes), so one beyond the text is an invariant violation.
    /// </summary>
    internal static string InsertNotes(string content, IReadOnlyList<RuntimeStatusFrame> notes)
    {
        foreach (var note in notes.OrderByDescending(note => note.Offset))
        {
            if (note.Offset > content.Length || note.Offset > 0 && note.Offset < content.Length && char.IsLowSurrogate(content[note.Offset]))
                throw new InvalidOperationException("An active memory note's offset is outside its message.");
            content = note.Offset == 0 ? note.Content + "\n\n" + content
                : content[..note.Offset] + "\n\n" + note.Content + content[note.Offset..];
        }
        return content;
    }

    // Projects a new run's status at its durable input (never at a later live
    // wake/correction, which a reload would not reproduce), in the same carrier
    // form Project renders. False means the optional status would exceed the
    // aggregate conversation content bound.
    internal static bool TryProject(IReadOnlyList<HarnessMessage> messages, string status, bool systemRole,
        Guid anchorMessageId, out List<HarnessMessage> projected,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        projected = messages.ToList();
        var userIndex = projected.FindIndex(message =>
            message.Kind == HarnessMessageKind.User && message.SourceMessageId == anchorMessageId);
        if (userIndex < 0)
            throw new InvalidOperationException("A Harness runtime status requires its run's durable input message.");
        if (systemRole) projected.Insert(userIndex, HarnessMessage.PersistedRuntimeStatus(status));
        else projected[userIndex] = projected[userIndex].WithRuntimeStatus(status);

        var aggregateBytes = 0;
        var boundary = HarnessReasoningReplay.LastUserBoundary(projected);
        for (var index = 0; index < projected.Count; index++)
        {
            var message = projected[index];
            if (message.Content is not null
                && !HarnessTranscript.TryAddContextContentBytes(ref aggregateBytes, message.Content))
                return false;
            if (HarnessReasoningReplay.Includes(projected, index, replayPolicy, boundary))
            {
                var reasoningBytes = message.ReasoningSource?.Utf8Bytes
                    ?? (message.ReasoningContent is null ? 0 : Encoding.UTF8.GetByteCount(message.ReasoningContent));
                if (reasoningBytes > HarnessProviderLimits.MaxConversationContextContentBytes - aggregateBytes) return false;
                aggregateBytes += reasoningBytes;
            }
        }
        HarnessTranscript.Validate(projected);
        return true;
    }

    /// <summary>
    /// A run whose window has no frame yet, and whose scope last ran on the same model with another reasoning effort or other
    /// provider settings: the frames and skill deliveries of that window go on under this run's key, so its prompt starts with
    /// what was sent.
    /// Returns the key they had, or null when there is no such window.
    /// </summary>
    /// <param name="stored">The windows of the scope's frames, the last recorded last.</param>
    internal static async Task<string?> ContinueAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        RunWorker.RunClaim claim, Guid scopeId, Guid? compactionId, string windowKey, IEnumerable<string> stored,
        CancellationToken cancellationToken)
    {
        var known = stored.ToList();
        if (known.Count == 0) return null;
        var earlier = new HashSet<string>();
        await using (var command = new NpgsqlCommand("""
            SELECT DISTINCT provider_reasoning_effort,provider_configuration::text FROM runs
            WHERE execution_scope_id=@scope AND owner_user_id=@owner AND provider_id=@provider AND provider_model=@model
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("scope", scopeId);
            command.Parameters.AddWithValue("owner", claim.OwnerUserId);
            command.Parameters.AddWithValue("provider", claim.ProviderId);
            command.Parameters.AddWithValue("model", claim.ProviderModel);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                earlier.Add(SkillContextSession.WindowKey(compactionId, claim.ProviderId, claim.ProviderModel, reader.GetString(1),
                    reader.IsDBNull(0) ? null : reader.GetString(0)));
        }
        if (known.FindLast(earlier.Contains) is not { } from) return null;
        await using var move = new NpgsqlCommand(string.Concat(WindowTables.Select(table =>
            $"UPDATE {table} SET window_key=@window WHERE scope_id=@scope AND window_key=@from;\n")) + """
            UPDATE skill_context_deliveries SET window_key=@window WHERE scope_id=@scope AND window_key=@from
                AND NOT EXISTS (SELECT 1 FROM skill_context_deliveries begun WHERE begun.scope_id=@scope AND begun.window_key=@window);
            """, connection, transaction);
        move.Parameters.AddWithValue("scope", scopeId);
        move.Parameters.AddWithValue("window", windowKey);
        move.Parameters.AddWithValue("from", from);
        await move.ExecuteNonQueryAsync(cancellationToken);
        return from;
    }

    // Recording is part of request admission. Frames of other windows do not render; the old ones are
    // retired like skill deliveries (RetiredSql).
    // Returns false only when the run lost execution authority; the caller then
    // sends no status and provider admission rejects the request.
    internal static async Task<bool> RecordAsync(string connectionString, RunWorker.RunClaim claim,
        Guid scopeId, string windowKey, Guid anchorMessageId, bool systemRole, string content,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (content.Length > MaximumContentLength)
            throw new InvalidOperationException("Runtime status exceeded its persisted frame bound.");
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            WITH authority AS MATERIALIZED (
                SELECT run.id FROM runs run
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                  AND run.execution_scope_id=@scope AND {RunWorker.ExecutionAuthoritySql}
            ), anchor AS MATERIALIZED (
                SELECT m.id FROM messages m JOIN authority ON authority.id=m.run_id
                WHERE m.id=@anchor AND m.run_sequence=0 AND m.role='user' AND m.execution_scope_id=@scope
            ), retired AS (
                DELETE FROM runtime_status_frames f USING anchor
                WHERE {RetiredSql}
            ), recorded AS (
                INSERT INTO runtime_status_frames(scope_id,window_key,anchor_message_id,run_id,system_role,content)
                SELECT @scope,@window,anchor.id,@run,@system_role,@content FROM anchor
                ON CONFLICT (scope_id,window_key,anchor_message_id) DO UPDATE
                    SET system_role=EXCLUDED.system_role,content=EXCLUDED.content
                RETURNING 1
            )
            SELECT EXISTS(SELECT 1 FROM authority),EXISTS(SELECT 1 FROM recorded);
            """, connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("anchor", anchorMessageId);
        command.Parameters.AddWithValue("system_role", systemRole);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Runtime status recording returned no result.");
        var authorized = reader.GetBoolean(0);
        var recorded = reader.GetBoolean(1);
        if (authorized && !recorded)
            throw new InvalidOperationException("Runtime status anchor was not the run's durable input.");
        return recorded;
    }
}

// One run's recorder for the window its context was loaded in. Recorded means the
// run's input already carries a frame there (reload, checkpoint, restart): the
// rendered frame is reused and no new status is created or counted.
internal sealed class RuntimeStatusSink(Guid ownerUserId, Guid anchorMessageId, bool recorded,
    Func<bool, string, CancellationToken, Task<bool>> record,
    Func<IReadOnlyList<string>, int, CancellationToken, Task<SubagentStore.TeamStatus?>>? team = null,
    Func<SubagentStore.TeamStatus, CancellationToken, Task>? teamRecorded = null, bool multiUserChannel = false,
    string? scheduleLine = null, string? mcpLine = null, bool datesPrompt = false, string? questionLine = null,
    string? branchLine = null, TaskLedgerStatus? ledger = null, Func<string, CancellationToken, Task>? replacedGoalTold = null)
{
    /// <summary>The provider's template writes the day the context began at the start of the prompt (ProviderThinkingProfile.Date).</summary>
    internal bool DatesPrompt { get; } = datesPrompt;

    /// <summary>Lines of its new status: a cron run's deadline (ScheduledRunTimeLimit.StatusLine), what the user switched among the MCP
    /// tools since the last run (McpRunSelection.SinceLastRunAsync), which of the agent's questions they have not answered
    /// (PendingUserQuestionStore.NoticeAsync), and the note of a branch's first turn (<see cref="ConversationBranchNote"/>).</summary>
    private readonly string[] _lines = [.. new[] { scheduleLine, mcpLine, questionLine, branchLine }.OfType<string>()];

    /// <summary>The run's multi-user channel decision: its new status carries MultiUserChannel.FrameRule.</summary>
    internal bool MultiUserChannel { get; } = multiUserChannel;

    /// <summary>What the run's new status says of its task ledger and of the user's goal; null without the ledger.</summary>
    internal TaskLedgerStatus? Ledger { get; } = ledger;

    /// <summary>A run's status, and what becomes known to its agent with it (<see cref="RecordToldAsync"/>).</summary>
    internal sealed record Composed(string Status, SubagentStore.TeamStatus? Team, string? ReplacedGoal);

    /// <summary>The run's new status: <paramref name="status"/> with the lines of its team, its ledger and what changed.</summary>
    /// <param name="context">The run's prompt without this status.</param>
    internal async Task<Composed> ComposeAsync(string status, IReadOnlyList<HarnessMessage> context, CancellationToken cancellationToken)
    {
        // A status beyond its bound fails the turn: the team's lines, with a lead's goal and ledger, get the room that the others leave.
        var lines = team is null ? null : await team(Ledger?.LeadGoals(context) ?? [],
            RuntimeStatusFrames.MaximumContentLength - status.Length - _lines.Sum(line => line.Length + 1) - (Ledger?.Reserved(context) ?? 0) - 1, cancellationToken);
        foreach (var line in lines is null ? _lines : [lines.Lines, .. _lines]) status = RuntimeContextStatusService.WithTeam(status, line);
        // Last, so nearest to the user's message, and in the room that is left.
        var last = Ledger?.Lines(context, RuntimeStatusFrames.MaximumContentLength - status.Length - 1);
        return new(last is { } ofLedger ? RuntimeContextStatusService.WithTeam(status, ofLedger.Lines) : status, lines, last?.Told);
    }

    /// <summary>The recorded status is part of the run's input: the board posts it names are read, and the goal that the user's
    /// newer one replaced is told (ConversationGoals.RecordToldAsync).</summary>
    internal async Task RecordToldAsync(Composed composed, CancellationToken cancellationToken)
    {
        if (composed.Team is { } read && teamRecorded is not null) await teamRecorded(read, cancellationToken);
        if (composed.ReplacedGoal is { } replaced && replacedGoalTold is not null) await replacedGoalTold(replaced, cancellationToken);
    }

    /// <summary>Whose execution environment the frame reports on.</summary>
    internal Guid OwnerUserId { get; } = ownerUserId;
    internal Guid AnchorMessageId { get; } = anchorMessageId;
    internal bool Recorded { get; private set; } = recorded;

    internal async Task<bool> TryRecordAsync(bool systemRole, string content, CancellationToken cancellationToken)
    {
        if (Recorded) throw new InvalidOperationException("This run already recorded its runtime status.");
        Recorded = await record(systemRole, content, cancellationToken);
        return Recorded;
    }
}
