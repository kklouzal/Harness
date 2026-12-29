using System.Text;
using Npgsql;

/// <summary>What a note on a tool result reports.</summary>
internal enum ToolResultNoteKind { MemoryPressure, CpuPressure, MemoryAndCpuPressure, LeadReminder, McpTools }

/// <summary>
/// A note Harness adds to a tool result it sends to the model: a pressure reading of the execution container
/// (<see cref="ExecutionPressureNotice"/>), a lead's reminder (<see cref="CodingLeadReminder"/>) or a change of the
/// conversation's MCP tools (<see cref="McpToolNotice"/>). It is no part of the stored result. It is recorded before the request that first carries it, and every later request renders the same bytes at
/// the same result, so each request starts with exactly what the one before it sent and a provider's cached prefix stays
/// valid. A note is a frame (<see cref="RuntimeStatusFrames"/>) whose anchor is a tool execution: it belongs to the
/// retained-skill window, ends with it (a compaction, another provider or effort), and does not render on a summarized pair.
/// The first two sources bound how many a run can add; the third adds one for each change the user makes.
/// </summary>
internal static class ToolResultNotes
{
    internal const int MaximumContentLength = 2_048;
    // More than any note adds to a prompt, inside a result that is JSON itself and in a template that escapes it again.
    internal const int MaximumRenderedBytes = 8 * MaximumContentLength;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS tool_result_notes (
            tool_execution_id uuid PRIMARY KEY REFERENCES tool_executions(id) ON DELETE CASCADE,
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            kind text NOT NULL CHECK(kind IN ('MemoryPressure','CpuPressure','MemoryAndCpuPressure','LeadReminder')),
            content text NOT NULL CHECK(char_length(content) BETWEEN 1 AND 2048),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX IF NOT EXISTS tool_result_notes_scope_idx ON tool_result_notes(scope_id);
        CREATE INDEX IF NOT EXISTS tool_result_notes_run_idx ON tool_result_notes(run_id);
        """;

    internal static RuntimeStatusFrame Frame(Guid runId, Guid toolExecutionId, ToolResultNoteKind kind, string content) =>
        new(toolExecutionId, false, content, RuntimeFrameKind.ToolResultNote, kind.ToString(), RunId: runId);

    internal static ToolResultNoteKind KindOf(RuntimeStatusFrame note) => Enum.Parse<ToolResultNoteKind>(note.SourceSha256!);

    /// <summary>The notes of one run that its current window renders.</summary>
    internal static ToolResultNoteKind[] SentBy(Guid runId, IReadOnlyList<RuntimeStatusFrame> frames) =>
        frames.Where(frame => frame.Kind == RuntimeFrameKind.ToolResultNote && frame.RunId == runId).Select(KindOf).ToArray();

    /// <summary>
    /// The result with its note: one property of a JSON object, else a last line. Unchanged (the same instance) where the
    /// note cannot be added: no room, other JSON, a result that has one already, or a summarized pair.
    /// </summary>
    internal static string Render(string content, ToolResultNoteKind kind, string note, int maximumBytes = RunWorker.MaxProviderResponseBytes)
    {
        if (content.StartsWith(HarnessTranscript.SummaryResultPrefix, StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(content) > maximumBytes - Encoding.UTF8.GetByteCount(note) - 128)
            return content;
        var noted = ToolCallNormalizer.WithNote(content, note, kind switch
        {
            ToolResultNoteKind.LeadReminder => CodingLead.ReminderKey,
            ToolResultNoteKind.McpTools => McpToolNotice.NoteKey,
            _ => ExecutionPressureNotice.NoteKey
        });
        return Encoding.UTF8.GetByteCount(noted) <= maximumBytes ? noted : content;
    }

    /// <summary>
    /// Records a note before the request that carries it, retiring the scope's notes of other windows. False when the run lost
    /// execution authority (the caller then sends no note, and provider admission rejects the request) or the result has one.
    /// </summary>
    internal static async Task<bool> RecordAsync(string connectionString, RunWorker.RunClaim claim, Guid scopeId, string windowKey,
        Guid toolExecutionId, ToolResultNoteKind kind, string content, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (content.Length > MaximumContentLength) throw new InvalidOperationException("A tool result note exceeded its persisted bound.");
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            WITH anchor AS MATERIALIZED (
                SELECT tool.id FROM tool_executions tool JOIN runs run ON run.id=tool.run_id
                WHERE tool.id=@tool AND run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                  AND run.execution_scope_id=@scope AND {RunWorker.ExecutionAuthoritySql}
            ), retired AS (
                DELETE FROM tool_result_notes f USING anchor WHERE f.scope_id=@scope AND f.window_key<>@window
            )
            INSERT INTO tool_result_notes(tool_execution_id,scope_id,window_key,run_id,kind,content)
            SELECT anchor.id,@scope,@window,@run,@kind,@content FROM anchor
            ON CONFLICT (tool_execution_id) DO NOTHING;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("tool", toolExecutionId);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("kind", kind.ToString());
        command.Parameters.AddWithValue("content", content);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}
