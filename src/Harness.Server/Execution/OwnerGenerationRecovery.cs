using Npgsql;

/// <summary>
/// Which of an owner's running background jobs a settlement covers, by the lifecycle generation each was
/// dispatched into. That generation is not the runtime's fence: a fence's counter advances inside one
/// process at every reset, while a lifecycle generation is one Pod.
/// </summary>
internal abstract record ExecJobSelection(string Sql)
{
    /// <summary>Everything not in <paramref name="live"/>: at server start no job has an executor, and only a live generation may still have processes.</summary>
    internal sealed record NotInGeneration(Guid? Live) : ExecJobSelection(Live is null
        ? "true" : "(execution_lifecycle_generation IS NULL OR execution_lifecycle_generation <> @generation)");

    /// <summary>
    /// Everything dispatched into any generation. A claimed job not yet dispatched has none, and may be the very
    /// job this start is for; server start settles those left behind by a crash.
    /// </summary>
    internal sealed record Dispatched() : ExecJobSelection("execution_lifecycle_generation IS NOT NULL");

    internal sealed record InGeneration(Guid Generation) : ExecJobSelection("execution_lifecycle_generation = @generation");

    internal Guid? GenerationParameter => this switch
    {
        NotInGeneration { Live: { } live } => live,
        InGeneration { Generation: var generation } => generation,
        _ => null
    };
}

/// <summary>
/// Settles an owner's background job rows once their processes are known to have ended. Never another owner's:
/// proof about one Pod says nothing about any other. Jobs a worker in this process still owns are left to it.
/// </summary>
internal sealed class ExecJobRecovery(
    IConfiguration configuration,
    ExecJobWakeSignal wakeSignal,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ExecJobCancellationCoordinator active,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null)
{
    internal const string ServerRestartedError =
        "Server restarted while this background command was executing; process completion is unknown. Inspect the process and logs before restarting it. No command was replayed.";
    internal const string GenerationEndedError =
        "The execution environment ended while this background command was executing; process completion is unknown. Inspect the process and logs before restarting it. No command was replayed.";

    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    private sealed record Interrupted(Guid Id, Guid ConversationId, string Command, string Status, DateTime CompletedAt,
        int? ExitCode, string? Error, long StdoutBytes, long StderrBytes, bool Moved);

    /// <summary>Reads no table, so it needs no owner.</summary>
    internal async Task<DateTime> ReadDatabaseClockAsync(CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, token);
        await using var clock = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        return (DateTime)(await clock.ExecuteScalarAsync(token))!;
    }

    /// <summary>
    /// Marks the selected rows' processes settled and interrupts those still running. <paramref name="cutoff"/> bounds
    /// the settlement proof to jobs that had started when it was taken. A job's completion is unknown either way, so
    /// nothing is replayed and <paramref name="error"/> says so.
    /// </summary>
    internal async Task SettleOwnerAsync(Guid ownerUserId, ExecJobSelection selection, DateTime cutoff, string error, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var excluded = active.ActiveIds();
        await using (var settle = new NpgsqlCommand($"""
            UPDATE exec_jobs SET process_settled_at=clock_timestamp()
            WHERE owner_user_id=@owner AND started_at<=@cutoff AND process_settled_at IS NULL AND device_id IS NULL
              AND id<>ALL(@active) AND {selection.Sql};
            """, connection, transaction))
        {
            AddSelection(settle, ownerUserId, selection, excluded);
            settle.Parameters.AddWithValue("cutoff", cutoff);
            await settle.ExecuteNonQueryAsync(token);
        }
        var interrupted = new List<Interrupted>();
        await using (var command = new NpgsqlCommand($"""
            UPDATE exec_jobs SET status = 'interrupted',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = @error
            WHERE owner_user_id = @owner AND status = 'running' AND device_id IS NULL
              AND id<>ALL(@active) AND {selection.Sql}
            RETURNING id, conversation_id, command, status, completed_at, exit_code, error, stdout_bytes, stderr_bytes, moved;
            """, connection, transaction))
        {
            AddSelection(command, ownerUserId, selection, excluded);
            command.Parameters.AddWithValue("error", error);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                interrupted.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetDateTime(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetInt64(7), reader.GetInt64(8), reader.GetBoolean(9)));
        }
        if (conversationWakeStore is not null)
            foreach (var job in interrupted)
                await conversationWakeStore.EnqueueExecCompletionAsync(
                    connection, transaction, job.Id, ownerUserId, job.ConversationId,
                    job.Command, job.Status, job.CompletedAt, job.ExitCode, job.Error,
                    job.StdoutBytes, job.StderrBytes, token, job.Moved ? new() : null);
        await transaction.CommitAsync(token);
        foreach (var job in interrupted)
        {
            wakeSignal.SignalCompleted(job.Id);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, job.ConversationId);
        }
        if (interrupted.Count > 0) conversationWakeSignal?.Signal();
    }

    private static void AddSelection(NpgsqlCommand command, Guid ownerUserId, ExecJobSelection selection, Guid[] excluded)
    {
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("active", excluded);
        if (selection.GenerationParameter is { } generation) command.Parameters.AddWithValue("generation", generation);
    }

    /// <summary>Removes an owner's project terminal rows: their PTYs ended with the processes this proves ended.</summary>
    internal async Task RemoveTerminalsAsync(Guid ownerUserId, DateTime cutoff, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, token);
        await using var command = new NpgsqlCommand(
            "DELETE FROM coding_terminals WHERE owner_user_id = @owner AND created_at <= @cutoff;", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("cutoff", cutoff);
        await command.ExecuteNonQueryAsync(token);
    }
}

/// <summary>
/// What each lifecycle generation owes its owner's durable state (spec 13.5). When one connects, new or
/// reconnected after a server restart, nothing it was doing has an observer left: join its sessions, take a
/// fresh fence, and settle what the proof covers, all before work is admitted. When one is proved terminated,
/// its rows settle even if no new generation ever starts. Only this owner is touched, and server readiness
/// never waits on any of it.
/// </summary>
internal sealed class OwnerGenerationRecovery(ExecJobRecovery jobs, RunExecutionSettlement? runs = null) : IOwnerRuntimeRecovery
{
    public async Task OnGenerationReadyAsync(Guid owner, Guid generation, IExecRuntime runtime, CancellationToken cancellationToken)
    {
        var cutoff = await jobs.ReadDatabaseClockAsync(cancellationToken);
        await runtime.CloseAllInteractiveSessionsAsync(cancellationToken);
        var proof = await runtime.RecoverFileExecutionsAsync(cancellationToken);
        if (!proof.SettlementConfirmed || proof.Fence.RuntimeInstanceId == Guid.Empty || proof.Fence.Generation <= 0)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                proof.Error is null ? "The execution environment could not confirm its processes settled."
                    : TextBounds.BoundDiagnostic(proof.Error, 300));
        await jobs.SettleOwnerAsync(owner, new ExecJobSelection.Dispatched(), cutoff, ExecJobRecovery.GenerationEndedError, cancellationToken);
        await jobs.RemoveTerminalsAsync(owner, cutoff, cancellationToken);
    }

    public async Task OnGenerationStoppedAsync(Guid owner, Guid generation, CancellationToken cancellationToken)
    {
        try
        {
            var cutoff = await jobs.ReadDatabaseClockAsync(cancellationToken);
            await jobs.SettleOwnerAsync(owner, new ExecJobSelection.InGeneration(generation), cutoff, ExecJobRecovery.GenerationEndedError, cancellationToken);
            await jobs.RemoveTerminalsAsync(owner, cutoff, cancellationToken);
        }
        catch (Exception jobFailure) when (runs is not null)
        {
            // A bookkeeping failure cannot invalidate the proof that this generation's processes ended.
            try { await runs.ReleaseAfterGenerationEndedAsync(owner, generation); }
            catch (Exception releaseFailure)
            {
                throw new AggregateException("Background job recovery and foreground release both failed.", jobFailure, releaseFailure);
            }
            throw;
        }
        if (runs is not null) await runs.ReleaseAfterGenerationEndedAsync(owner, generation);
    }
}
