using Microsoft.Extensions.Logging;
using Npgsql;

/// <summary>
/// Which runs a native thread (Codex, Claude Code) holds, so that the next turn goes on in it instead of sending the whole
/// conversation to a new one. runs.provider_continuation_id names the thread a run's turn went into, and
/// runs.provider_native_turn_id its confirmed end there. Until that end is confirmed the thread may hold any part of the run,
/// so no later turn continues it.
/// A branch (docs/context.md "Branch") starts with the thread of the conversation it came from and the last turn it shares with
/// it, execution_scopes.provider_continuation_fork_turn_id: its first turn forks that thread there. The thread that turn went into
/// replaces both, and a trigger (ConversationBranchSchema) names it in what the fork took over.
/// </summary>
internal static class NativeThreads
{
    /// <summary>What must still hold for the thread of a turn that ended early to be used again: nobody edited, rewound,
    /// cleared or compacted the conversation in the meantime.</summary>
    internal sealed record Fence(long EvidenceEpoch, Guid? CompactionId);

    /// <summary>User messages the thread does not have, and the runs they belong to.</summary>
    internal sealed record Unseen(IReadOnlyList<HarnessMessage> Messages, Guid[] Runs);

    // The results a stopped run's open tool calls are given (RunCancellationPersistence, CronJobStore). The native side
    // gives its own to the same calls.
    private static readonly string[] StoppedCallErrors =
    [
        "Run was cancelled before this tool began.", "Run was cancelled while this tool was executing.",
        "Scheduled run was cancelled before this tool began.", "Scheduled run was cancelled while this tool was executing.",
        "Scheduled run exceeded its maximum duration."
    ];

    /// <summary>Records that the run's turn goes into the thread (null: a new one), right before it does.</summary>
    internal static async Task<Fence> BeginAsync(string connectionString, RunWorker.RunClaim claim, string? continuationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs r SET provider_continuation_id=@thread, provider_native_turn_id=NULL
            FROM execution_scopes scope
            WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation AND r.status='running'
              AND scope.id=r.execution_scope_id
            RETURNING scope.evidence_epoch, scope.active_compaction_id;
            """, ownerDb.Connection);
        AddRun(command, claim);
        command.Parameters.Add("thread", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)continuationId ?? DBNull.Value;
        Fence? fence = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            if (await reader.ReadAsync(cancellationToken))
                fence = new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
        await ownerDb.CommitAsync(cancellationToken);
        return fence ?? throw new OperationCanceledException("Run was cancelled before its native turn began.", cancellationToken);
    }

    /// <summary>What arrived in the conversation since the thread began and never went into it: a heartbeat's notice, or a
    /// message whose run was cancelled before its turn. Null when it is more than user messages, which only a new thread can take.</summary>
    internal static async Task<Unseen?> UnseenAsync(string connectionString, RunWorker.RunClaim claim, RunWorker.RunContext context,
        string continuationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT r.id FROM runs r
            WHERE r.execution_scope_id=@scope AND r.owner_user_id=@owner AND r.id<>@run
              AND r.provider_continuation_id IS DISTINCT FROM @thread AND r.status NOT IN ('queued','running')
              AND r.created_at > (SELECT min(first.started_at) FROM runs first
                  WHERE first.execution_scope_id=@scope AND first.owner_user_id=@owner AND first.provider_continuation_id=@thread);
            """, ownerDb.Connection);
        AddRun(command, claim);
        command.Parameters.AddWithValue("scope", context.ScopeId);
        command.Parameters.AddWithValue("thread", continuationId);
        var runs = new HashSet<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) runs.Add(reader.GetGuid(0));
        if (runs.Count == 0) return new([], []);
        var rows = context.DurableMessages.Where(message => message.RunId is { } run && runs.Contains(run)).ToArray();
        if (rows.Any(message => message.Role != "user") || context.DurableTools.Any(tool => runs.Contains(tool.RunId))) return null;
        var sources = rows.Select(message => message.Id).ToHashSet();
        return new([.. context.Messages.Where(message => message.Kind == HarnessMessageKind.User
            && message.SourceMessageId is { } source && sources.Contains(source))], [.. runs]);
    }

    /// <summary>
    /// Lets the next turn go on in the thread of a turn that ended early (a Stop, a usage limit). The provider confirmed what
    /// the thread holds (<paramref name="kept"/>); this checks that the stored run holds the same. The run's status is already
    /// written, or is about to be, so this has its own short time limit, and any doubt leaves the thread behind.
    /// </summary>
    internal static async Task<bool> KeepAsync(string connectionString, RunWorker.RunClaim claim, NativeKeptTurn kept, Fence fence,
        string fingerprint, IReadOnlyCollection<string> openCalls, Guid[] unseenRuns, ILogger<RunWorker>? logger)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, bound.Token);
            await using var command = new NpgsqlCommand("""
                WITH held AS (
                    SELECT r.id, scope.id AS scope_id FROM runs r JOIN execution_scopes scope ON scope.id=r.execution_scope_id
                    WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation
                      -- A run that something else ended (a withdrawn skill) says so in its error.
                      AND r.status IN ('running','cancelled') AND r.error IS NULL AND r.transcript_hidden_by IS NULL
                      AND scope.evidence_epoch=@epoch AND scope.active_compaction_id IS NOT DISTINCT FROM @compaction
                      AND (scope.provider_continuation_id IS NULL OR scope.provider_continuation_id=@thread
                          OR scope.provider_continuation_fork_turn_id IS NOT NULL)
                      -- A tool that finished while its result was no longer wanted: the thread has it as stopped.
                      AND NOT EXISTS (SELECT 1 FROM tool_executions te WHERE te.run_id=r.id AND te.provider_call_id=ANY(@open)
                          AND (te.error IS NULL OR NOT te.error=ANY(@stopped)))
                    FOR NO KEY UPDATE OF r, scope
                ), recorded AS (
                    UPDATE runs r SET provider_continuation_id=CASE WHEN @turn IS NOT NULL THEN @thread END, provider_native_turn_id=@turn
                    FROM held WHERE r.id=held.id OR (@turn IS NOT NULL AND r.id=ANY(@unseen))
                )
                UPDATE execution_scopes scope SET provider_continuation_id=@thread, provider_continuation_fingerprint=@fingerprint
                FROM held WHERE scope.id=held.scope_id;
                """, ownerDb.Connection, ownerDb.Transaction);
            AddRun(command, claim);
            command.Parameters.AddWithValue("epoch", fence.EvidenceEpoch);
            command.Parameters.Add("compaction", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)fence.CompactionId ?? DBNull.Value;
            command.Parameters.AddWithValue("thread", kept.ContinuationId);
            command.Parameters.Add("turn", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)kept.NativeTurnId ?? DBNull.Value;
            command.Parameters.AddWithValue("fingerprint", fingerprint);
            command.Parameters.AddWithValue("open", openCalls.ToArray());
            command.Parameters.AddWithValue("stopped", StoppedCallErrors);
            command.Parameters.AddWithValue("unseen", unseenRuns);
            var saved = await command.ExecuteNonQueryAsync(bound.Token) == 1;
            await ownerDb.CommitAsync(bound.Token);
            return saved;
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(exception, "Run {RunId}: its native thread could not be kept, so the next turn starts a new one", claim.Id);
            return false;
        }
    }

    private static void AddRun(NpgsqlCommand command, RunWorker.RunClaim claim)
    {
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
    }
}
