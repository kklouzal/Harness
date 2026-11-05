using System.Text.Json;
using Npgsql;
using DeletionLease = RunExecutionSettlement.DeletionLease;
using DeletionAlias = RunExecutionSettlement.DeletionAlias;

internal enum ConversationDeletionStatus { Confirmed, NotFound, Conflict, Active, Unavailable }
internal readonly record struct ConversationDeletionAdmission(ConversationDeletionStatus Status, Guid AgentId = default);

// A Core lease excludes overlapping managed producers throughout both short
// canonical database phases and native control. Each phase commits/disposes its
// own transaction before returning; no database lifetime crosses native I/O.
internal sealed class ConversationDeletionSettlement(
    IConfiguration configuration,
    RunExecutionSettlement execution,
    IOwnerRuntimes owners,
    RunWorkerWakeSignal wake,
    ILogger<ConversationDeletionSettlement> logger)
{
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Postgres configuration is required.");

    internal Task<ConversationDeletionStatus> ExecuteAgentAsync(Guid owner, Guid agent,
        Func<DeletionLease, bool, CancellationToken, Task<ConversationDeletionStatus>> databasePhase, CancellationToken token) =>
        ExecuteAsync(execution.AcquireAgentDeletionAsync(connectionString, owner, agent, wake.Signal, token), databasePhase, token);

    internal Task<ConversationDeletionStatus> ExecuteConversationAsync(Guid owner, Guid conversation,
        Func<DeletionLease, bool, CancellationToken, Task<ConversationDeletionStatus>> databasePhase, CancellationToken token,
        DeletionAlias? alias = null) =>
        ExecuteAsync(execution.AcquireConversationDeletionAsync(connectionString, owner, conversation, wake.Signal, token, alias), databasePhase, token);

    internal Task<ConversationDeletionStatus> RecoverMissingAliasAsync(Guid owner, DeletionAlias alias, CancellationToken token) =>
        ExecuteAsync(execution.AcquireDeletionAliasRecoveryAsync(owner, alias, token),
            static (_, _, _) => Task.FromResult(ConversationDeletionStatus.NotFound), token);

    internal IReadOnlyList<RunExecutionSettlement.DeletionAliasRecovery> SnapshotCronRecoveries() =>
        execution.SnapshotQuarantinedCronAliases();

    internal Task<ConversationDeletionStatus> RecoverAliasOnlyAsync(RunExecutionSettlement.DeletionAliasRecovery recovery,
        CancellationToken token) => ExecuteAsync(
            execution.AcquireDeletionAliasRecoveryAsync(recovery.OwnerUserId, recovery.Alias, token), null, token);

    private async Task<ConversationDeletionStatus> ExecuteAsync(Task<RunExecutionSettlement.DeletionAdmission> acquisition,
        Func<DeletionLease, bool, CancellationToken, Task<ConversationDeletionStatus>>? phase, CancellationToken token)
    {
        var admission = await acquisition;
        if (admission.Status != RunExecutionSettlement.DeletionAdmissionStatus.Acquired)
            return admission.Status switch
            {
                RunExecutionSettlement.DeletionAdmissionStatus.NotFound => ConversationDeletionStatus.NotFound,
                RunExecutionSettlement.DeletionAdmissionStatus.Active => ConversationDeletionStatus.Active,
                RunExecutionSettlement.DeletionAdmissionStatus.Unavailable => ConversationDeletionStatus.Unavailable,
                _ => throw new InvalidOperationException("Deletion admission returned an unsupported outcome.")
            };
        using var lease = admission.Lease ?? throw new InvalidOperationException("Deletion admission returned no lease.");
        try
        {
            // A new queued input or deleted durable target must not strand an
            // OLD ambiguous close. Saved-owner recovery settles only that old
            // context before any new deletion eligibility/effect is considered.
            if (lease.PendingNativeCleanup is { } pending)
            {
                var recovered = await RecoverNativeAsync(lease, pending, token);
                if (recovered != ConversationDeletionStatus.Confirmed) return recovered;
            }
            if (phase is null) return ConversationDeletionStatus.Confirmed;
            var prepared = await phase(lease, false, token);
            if (prepared != ConversationDeletionStatus.Confirmed) return prepared;
            var retired = await RetireNativeAsync(lease, token);
            if (retired != ConversationDeletionStatus.Confirmed) return retired;
            return await phase(lease, true, token);
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException or NotSupportedException or JsonException
            || failure is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogWarning("Browser deletion settlement is unavailable for agent {AgentId}, conversation {ConversationId} ({FailureType}); data retained",
                lease.AgentId, lease.RootConversationId, failure.GetType().Name);
            return ConversationDeletionStatus.Unavailable;
        }
    }

    internal async Task<ConversationDeletionAdmission> LockRootAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken token)
    {
        Guid agent;
        await using (var command = new NpgsqlCommand("""
            SELECT a.id FROM conversations c
            JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            WHERE c.id=@conversation AND c.owner_user_id=@owner FOR KEY SHARE OF a;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("owner", owner);
            if (await command.ExecuteScalarAsync(token) is not Guid id) return new(ConversationDeletionStatus.NotFound);
            agent = id;
        }
        await using (var command = new NpgsqlCommand(
            "SELECT agent_id FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("owner", owner);
            if (await command.ExecuteScalarAsync(token) is not Guid id) return new(ConversationDeletionStatus.NotFound);
            if (id != agent) return new(ConversationDeletionStatus.Conflict);
        }
        return new(ConversationDeletionStatus.Confirmed, agent);
    }

    private async Task<ConversationDeletionStatus> RecoverNativeAsync(DeletionLease lease,
        DeletionLease.NativeCleanup pending, CancellationToken token)
    {
        var previous = pending.ExpectedCatalog;
        if (previous.Owners.Count == 0) throw new InvalidOperationException("An ambiguous native close had no selected owner.");
        // The close was asked of a process that is gone: a Pod generation ends only once proved terminated, and
        // its browsers went with it. This never starts a Pod to find out.
        if (await RunningRuntimeAsync(lease, token) is not { } runtime)
        {
            lease.ConfirmNativeRecovery(pending);
            return ConversationDeletionStatus.Confirmed;
        }
        var current = await runtime.GetPlaywrightOwnershipAsync(token);
        if (current.Fence.RuntimeInstanceId != previous.Fence.RuntimeInstanceId)
        {
            lease.ConfirmNativeRecovery(pending);
            return ConversationDeletionStatus.Confirmed;
        }
        if (current.Fence != previous.Fence) return ConversationDeletionStatus.Unavailable;
        var old = previous.Owners.ToDictionary(slot => slot.SlotId);
        var remaining = current.Owners.Where(slot => old.ContainsKey(slot.SlotId)).ToArray();
        if (remaining.Length == 0)
        {
            // Nonempty old controls cannot match retired, never-reused SlotIds.
            lease.ConfirmNativeRecovery(pending);
            return ConversationDeletionStatus.Confirmed;
        }
        foreach (var slot in remaining)
        {
            var captured = old[slot.SlotId];
            if (slot.AgentId != captured.AgentId || slot.ConversationId != captured.ConversationId || slot.Session != captured.Session)
                throw new JsonException("Native ownership identity changed within a retained slot.");
        }
        Guid? conversation = lease.RootConversationId is null ? null : previous.Owners[0].ConversationId;
        if (previous.Owners.Any(slot => slot.AgentId != lease.AgentId || conversation is not null && slot.ConversationId != conversation))
            throw new InvalidOperationException("Pending native cleanup escaped its deletion scope.");
        var selected = current.Owners.Where(slot => slot.AgentId == lease.AgentId
            && (conversation is null || slot.ConversationId == conversation)).ToArray();
        // Recovery never adds new targets. Every remaining old target is covered
        // by this complete set before its capture may replace older context.
        if (selected.Any(slot => !old.ContainsKey(slot.SlotId)) || remaining.Any(slot => !selected.Any(item => item.SlotId == slot.SlotId)))
            return ConversationDeletionStatus.Unavailable;
        return await CloseNativeAsync(runtime, lease, conversation, new(current.Fence, Array.AsReadOnly(selected)), token);
    }

    // Deletion is not a reason to start a Pod. With none, no browser exists; one that may still be
    // running but cannot be asked keeps the data until its end is proved.
    private async Task<IExecRuntime?> RunningRuntimeAsync(DeletionLease lease, CancellationToken token)
    {
        if (owners.TryRunning(lease.OwnerUserId) is { } runtime) return runtime;
        return (await owners.GetStatusAsync(lease.OwnerUserId, token)).State == OwnerRuntimeStates.Stopped
            ? null
            : throw new IOException("The owner's execution environment has not been confirmed stopped.");
    }

    private async Task<ConversationDeletionStatus> RetireNativeAsync(DeletionLease lease, CancellationToken token)
    {
        if (await RunningRuntimeAsync(lease, token) is not { } runtime) return ConversationDeletionStatus.Confirmed;
        var catalogue = await runtime.GetPlaywrightOwnershipAsync(token);
        var selected = catalogue.Owners.Where(slot => slot.AgentId == lease.AgentId).ToArray();
        if (lease.RootConversationId is { } root && selected.Length > 0)
        {
            // Walk upward through the unique child key for at most eight native
            // slots, rather than materializing a historical descendant forest.
            var members = new HashSet<Guid>();
            await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, lease.OwnerUserId, token))
            {
                await using var command = new NpgsqlCommand("""
                    WITH RECURSIVE ancestors(origin,id) AS (
                        SELECT candidate,candidate FROM unnest(@candidates::uuid[]) candidate
                        UNION
                        SELECT prior.origin,task.parent_conversation_id FROM ancestors prior
                        JOIN subagent_tasks task ON task.child_conversation_id=prior.id
                        WHERE task.owner_user_id=@owner
                    )
                    SELECT DISTINCT prior.origin FROM ancestors prior JOIN conversations c ON c.id=prior.origin
                    WHERE prior.id=@root AND c.owner_user_id=@owner AND c.agent_id=@agent;
                    """, ownerDb.Connection);
                command.Parameters.AddWithValue("candidates", selected.Select(slot => slot.ConversationId).Distinct().ToArray());
                command.Parameters.AddWithValue("owner", lease.OwnerUserId);
                command.Parameters.AddWithValue("root", root);
                command.Parameters.AddWithValue("agent", lease.AgentId);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) members.Add(reader.GetGuid(0));
            }
            selected = selected.Where(slot => members.Contains(slot.ConversationId)).ToArray();
        }
        if (selected.Length == 0) return ConversationDeletionStatus.Confirmed;
        if (lease.RootConversationId is null)
            return await CloseNativeAsync(runtime, lease, null, new(catalogue.Fence, Array.AsReadOnly(selected)), token);
        foreach (var group in selected.GroupBy(slot => slot.ConversationId))
        {
            var result = await CloseNativeAsync(runtime, lease, group.Key, new(catalogue.Fence, Array.AsReadOnly(group.ToArray())), token);
            if (result != ConversationDeletionStatus.Confirmed) return result;
        }
        return ConversationDeletionStatus.Confirmed;
    }

    private async Task<ConversationDeletionStatus> CloseNativeAsync(IExecRuntime runtime, DeletionLease lease, Guid? conversation,
        PlaywrightOwnershipCatalog expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var operation = lease.BeginNativeCleanup(expected);
        var result = await runtime.ClosePlaywrightSessionsAsync(lease.AgentId, conversation, expected, token);
        if (!result.ControlAdmitted)
        {
            lease.NativeCleanupNotAdmitted(operation);
            return ConversationDeletionStatus.Unavailable;
        }
        if (result.SettlementConfirmed && result.ResourcesRetired)
        {
            lease.ConfirmNativeCleanup(operation);
            if (result.Error is null) return ConversationDeletionStatus.Confirmed;
        }
        logger.LogWarning("Browser cleanup before deletion is unconfirmed for agent {AgentId}, conversation {ConversationId}: settled={SettlementConfirmed}, retired={ResourcesRetired}, owners={OwnersObserved}, failed={HasFailure}; data retained",
            lease.AgentId, conversation, result.SettlementConfirmed, result.ResourcesRetired, result.OwnersObserved, result.Error is not null);
        return ConversationDeletionStatus.Unavailable;
    }
}
