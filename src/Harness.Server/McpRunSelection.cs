using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Changes of a conversation's MCP selection while one of its runs works: the user's own, and an Administrator's switch of a
/// server (docs/mcp.md#changes-during-a-run). The run keeps its snapshot (<c>runs.mcp_tools</c>, <c>runs.mcp_instructions</c>) until a tool was switched on: only then does its
/// prompt change, tools and server instructions together, so a change costs at most one read of an uncached prompt. A new tool
/// definition an Administrator approved is no change of the selection and waits for the next turn.
/// </summary>
internal sealed class McpRunSelection(string connectionString, RunWorker.RunClaim claim)
{
    // Saves that follow each other this closely are one change for the run.
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(15);

    /// <param name="Instructions">The run's server instructions; <paramref name="WantedInstructions"/> those of the wanted tools.</param>
    /// <param name="SavedAgo">Since the last save, by the database's clock.</param>
    internal sealed record Change(long Revision, long RunRevision, McpSnapshotTool[] Tools, string Instructions,
        McpSnapshotTool[] Wanted, string WantedInstructions, TimeSpan SavedAgo)
    {
        /// <summary>On now and not in the run's prompt.</summary>
        internal string[] Added { get; } = Names(Wanted.Where(tool => !Tools.Any(tool.IsSameTool)));
        /// <summary>In the run's prompt; the agent was told they are off, and they are on again.</summary>
        internal string[] BackOn { get; } = Names(Tools.Where(tool => tool.Off && Wanted.Any(tool.IsSameTool)));
        /// <summary>In the run's prompt and off now, which the agent was not told.</summary>
        internal string[] SwitchedOff { get; } = Names(Tools.Where(tool => !tool.Off && !Wanted.Any(tool.IsSameTool)));
        internal McpSnapshotTool[] ToolsAsSwitched() => [.. Tools.Select(tool => tool with { Off = !Wanted.Any(tool.IsSameTool) })];

        private static string[] Names(IEnumerable<McpSnapshotTool> tools) => [.. tools.Select(tool => tool.HarnessName)];
    }

    /// <summary>The selection's revision when it changed after the run's snapshot, else null.</summary>
    internal async Task<long?> NewRevisionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT saved.revision FROM runs run CROSS JOIN LATERAL harness_mcp_selection_revision(run.conversation_id) AS saved(revision)
            WHERE run.id=@run AND run.owner_user_id=@owner AND run.mcp_selection_revision<saved.revision
            """, connection, transaction);
        AddRun(command);
        return await command.ExecuteScalarAsync(token) as long?;
    }

    /// <summary><see cref="NewRevisionAsync(NpgsqlConnection, NpgsqlTransaction, CancellationToken)"/>, on a connection of its own.</summary>
    internal async Task<long?> NewRevisionAsync(CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        return await NewRevisionAsync(ownerDb.Connection, ownerDb.Transaction, token);
    }

    /// <summary><see cref="SinceLastRunAsync(NpgsqlConnection, NpgsqlTransaction, RunWorker.RunClaim, CancellationToken)"/> for this run as it is now.</summary>
    internal async Task<string?> SinceLastRunAsync(CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        return await SinceLastRunAsync(ownerDb.Connection, ownerDb.Transaction, claim, token);
    }

    /// <summary>What changed since the run's snapshot. With tools to add it waits until the saves stop, a few seconds at most.</summary>
    internal async Task<Change?> ReadAsync(CancellationToken token)
    {
        for (var waited = TimeSpan.Zero; ;)
        {
            if (await ReadNowAsync(token) is not { } change) return null;
            var rest = Settled - change.SavedAgo;
            if (change.Added.Length == 0 || rest <= TimeSpan.Zero || waited >= LongestWait) return change;
            await Task.Delay(rest, token);
            waited += rest;
        }
    }

    private async Task<Change?> ReadNowAsync(CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        // One statement, so the tools, the instructions and the revision are of one selection.
        await using var command = new NpgsqlCommand("""
            SELECT harness_mcp_selection_revision(run.conversation_id), run.mcp_selection_revision, run.mcp_tools::text, run.mcp_instructions::text,
                harness_mcp_run_tools(run.owner_user_id, run.conversation_id)::text,
                harness_mcp_run_instructions(run.owner_user_id, run.conversation_id)::text,
                EXTRACT(EPOCH FROM clock_timestamp()-(SELECT max(GREATEST(cs.changed_at, s.updated_at))
                    FROM mcp_conversation_servers cs JOIN mcp_servers s ON s.id=cs.server_id
                    WHERE cs.conversation_id=harness_mcp_selection_conversation(run.conversation_id)))::double precision
            FROM runs run
            WHERE run.id=@run AND run.owner_user_id=@owner AND run.mcp_tools IS NOT NULL AND run.mcp_instructions IS NOT NULL
              AND run.mcp_selection_revision IS NOT NULL
            """, ownerDb.Connection, ownerDb.Transaction);
        AddRun(command);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetInt64(0), reader.GetInt64(1), McpRunCatalog.Entries(reader.GetString(2)), reader.GetString(3),
                McpRunCatalog.Entries(reader.GetString(4)), reader.GetString(5),
                reader.IsDBNull(6) ? TimeSpan.MaxValue : TimeSpan.FromSeconds(Math.Max(0, reader.GetDouble(6))))
            : null;
    }

    /// <summary>The catalogue of the wanted tools, before the run takes it.</summary>
    internal async Task<McpRunCatalog> CatalogAsync(Change change, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        return await McpRunCatalog.BuildAsync(ownerDb.Connection, ownerDb.Transaction, change.Wanted, change.WantedInstructions, token);
    }

    /// <summary>The wanted tools and instructions become the run's snapshot. False when the run lost its execution authority.</summary>
    internal Task<bool> AdoptAsync(Change change, CancellationToken token) =>
        SaveAsync(change.Wanted, change.WantedInstructions, change.Revision, token);

    /// <summary>
    /// The snapshot stays and notes which of its tools are off. With tools that wait to be added the run's revision stays too.
    /// </summary>
    internal Task<bool> KeepAsync(Change change, CancellationToken token) =>
        SaveAsync(change.ToolsAsSwitched(), change.Instructions, change.Added.Length == 0 ? change.Revision : change.RunRevision, token);

    private async Task<bool> SaveAsync(McpSnapshotTool[] tools, string instructions, long revision, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        await using var command = new NpgsqlCommand($"""
            UPDATE runs run SET mcp_tools=@tools, mcp_instructions=@instructions, mcp_selection_revision=@revision
            WHERE run.id=@run AND run.owner_user_id=@owner AND {RunWorker.ExecutionAuthoritySql}
            """, ownerDb.Connection, ownerDb.Transaction);
        AddRun(command);
        command.Parameters.AddWithValue("tools", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(tools));
        command.Parameters.AddWithValue("instructions", NpgsqlDbType.Jsonb, instructions);
        command.Parameters.AddWithValue("revision", revision);
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    private void AddRun(NpgsqlCommand command)
    {
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
    }

    /// <summary>
    /// The line of a run's status that says what was switched since the context's run before it, or null. That run's
    /// snapshot counts as its agent knew it, so what it was told already is not repeated.
    /// </summary>
    internal static async Task<string?> SinceLastRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim claim, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT run.mcp_tools::text, earlier.mcp_tools::text
            FROM runs run JOIN LATERAL (
                SELECT before.mcp_tools, before.mcp_selection_revision FROM runs before
                WHERE before.execution_scope_id=run.execution_scope_id AND before.owner_user_id=run.owner_user_id
                  AND before.mcp_tools IS NOT NULL AND (before.created_at, before.id)<(run.created_at, run.id)
                ORDER BY before.created_at DESC, before.id DESC LIMIT 1
            ) earlier ON earlier.mcp_selection_revision<run.mcp_selection_revision
            WHERE run.id=@run AND run.owner_user_id=@owner AND run.mcp_tools IS NOT NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        string[] now, earlier;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return null;
            now = On(reader.GetString(0));
            earlier = On(reader.GetString(1));
        }
        var notice = new McpToolNotice();
        notice.Switched(now.Except(earlier, StringComparer.Ordinal), earlier.Except(now, StringComparer.Ordinal));
        return notice.StatusLine;

        static string[] On(string tools) => [.. McpRunCatalog.Entries(tools).Where(tool => !tool.Off).Select(tool => tool.HarnessName)];
    }
}

/// <summary>
/// What the agent is still to be told of these changes: the net of every change since the last time, by the tools' names in
/// the prompt. A running agent reads it as a note on its latest tool result (<see cref="ToolResultNotes"/>), which, unlike a
/// message, leaves all that was sent before as it was; a new run reads it in its status.
/// </summary>
internal sealed class McpToolNotice
{
    internal const string NoteKey = "harness_mcp_tools";
    // Three lists of the longest names stay within a note's bound.
    private const int MaximumNames = 8;
    private readonly SortedSet<string> _on = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _off = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _waiting = new(StringComparer.Ordinal);

    internal void Switched(IEnumerable<string> on, IEnumerable<string> off)
    {
        foreach (var name in on)
        {
            _waiting.Remove(name);
            if (!_off.Remove(name)) _on.Add(name);
        }
        foreach (var name in off)
            if (!_on.Remove(name)) _off.Add(name);
    }

    /// <summary>Switched on, but the context has no room for their definitions now.</summary>
    internal void NoRoomFor(IReadOnlyCollection<string> added)
    {
        _waiting.Clear();
        _waiting.UnionWith(added);
    }

    internal void Delivered()
    {
        _on.Clear();
        _off.Clear();
        _waiting.Clear();
    }

    internal string? Note => Lists() is not { } lists ? null : "This conversation's MCP tools changed. " + lists;
    internal string? StatusLine => Lists() is not { } lists ? null : "MCP tools changed since your last turn: " + lists;

    /// <summary>A <see cref="StatusLine"/> as a native agent reads it, with its input: it gets no status.</summary>
    internal static string InputBlock(string statusLine) => $"[Harness MCP tools]\n{statusLine}\n[/Harness MCP tools]";

    private string? Lists()
    {
        var parts = new List<string>(3);
        if (_on.Count > 0) parts.Add($"Now available: {List(_on)}.");
        if (_off.Count > 0) parts.Add($"Switched off: {List(_off)}; calls are refused.");
        if (_waiting.Count > 0)
            parts.Add($"Switched on, but the context has no room for them now: {List(_waiting)}; they come after the next context summary or with the next turn.");
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private static string List(SortedSet<string> names) => string.Join(", ", names.Take(MaximumNames))
        + (names.Count > MaximumNames ? $" and {names.Count - MaximumNames} more" : "");
}
