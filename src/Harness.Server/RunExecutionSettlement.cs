using Npgsql;
using NpgsqlTypes;

// The server runs one RunWorker instance. Database terminal state can precede
// provider callbacks and foreground cleanup; keep those conversations out of
// claims until their execution lease is disposed. Detached jobs own their lifetime.
internal sealed class RunExecutionSettlement
{
    internal const int MaximumPendingRetirements = TrackedFileExecutionRegistry.ForegroundCapacity;
    internal const int MaximumConversationGuards = TrackedFileExecutionRegistry.ForegroundCapacity + MaximumPendingRetirements;
    internal const int MaximumDeletionLeases = PlaywrightSessionManager.MaximumSessions;
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly OwnerRotation _claimRotation = new();
    private readonly Dictionary<Guid, Execution> _conversations = [];
    private readonly HashSet<DeletionOwner> _deletions = [];
    private int _pendingDeletionAdmissions;
    private bool _deletionAdmissionClosed;
    private readonly object _retirementGate = new();
    private readonly HashSet<PendingRetirement> _retirements = [];
    private readonly TaskCompletionSource<Exception> _retirementFailure =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _retirementClosing;
    private TaskCompletionSource? _capacityChanged;

    private readonly List<GenerationQuarantine> _quarantined = [];

    internal Task<Exception> RetirementFailure => _retirementFailure.Task;
    internal int PendingRetirementCount { get { lock (_retirementGate) return _retirements.Count; } }
    internal int DeletionAdmissionCount { get { lock (_conversations) return _deletions.Count + _pendingDeletionAdmissions; } }
    internal bool HoldsConversation(Guid conversationId)
    {
        lock (_conversations) return _conversations.ContainsKey(conversationId);
    }
    internal bool HoldsAgent(Guid agentId)
    {
        lock (_conversations) return _conversations.Values.Any(execution => execution.Claim.AgentId == agentId);
    }

    internal async Task<Execution?> ClaimAsync(
        string connectionString, Action released, CancellationToken cancellationToken = default,
        Action? capacityBlocked = null, RunProviderPlaces? places = null)
    {
        // Serialize only selection and registration, never active execution or cleanup.
        while (true)
        {
            Task? capacity = null;
            var reportCapacity = false;
            await _claimGate.WaitAsync(cancellationToken);
            try
            {
                Guid[] excluded;
                Guid[] deletingAgents;
                Guid[] deletingRoots;
                lock (_conversations)
                {
                    if (_conversations.Count >= MaximumConversationGuards)
                    {
                        reportCapacity = _capacityChanged is null;
                        _capacityChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                        capacity = _capacityChanged.Task;
                    }
                    excluded = capacity is null ? [.. _conversations.Keys] : [];
                    deletingAgents = [.. _deletions.Where(lease => lease.RootConversationId is null).Select(lease => lease.AgentId)];
                    deletingRoots = [.. _deletions.Where(lease => lease.RootConversationId is not null).Select(lease => lease.RootConversationId!.Value)];
                }
                if (capacity is null)
                {
                    var claim = await RunWorker.ClaimAsync(connectionString, cancellationToken, excluded,
                        deletingAgents, deletingRoots, _claimRotation, places);
                    if (claim is null) return null;
                    var execution = new Execution(this, claim, released);
                    lock (_conversations)
                        _conversations.Add(claim.ConversationId, execution);
                    return execution;
                }
            }
            finally { _claimGate.Release(); }
            // No SQL claim, workspace creation or new effect may precede guard
            // reservation. Wait without holding claim/guard locks or spinning;
            // only a genuinely released exact owner opens this capacity epoch.
            if (reportCapacity) capacityBlocked?.Invoke();
            await capacity!.WaitAsync(cancellationToken);
        }
    }

    internal enum DeletionAdmissionStatus { Acquired, NotFound, Active, Unavailable }
    internal readonly record struct DeletionAdmission(DeletionAdmissionStatus Status, DeletionLease? Lease = null);
    internal enum DeletionAliasNamespace { CronJob }
    internal readonly record struct DeletionAlias(DeletionAliasNamespace Namespace, Guid Id);
    internal readonly record struct DeletionAliasRecovery(Guid OwnerUserId, DeletionAlias Alias);

    internal IReadOnlyList<DeletionAliasRecovery> SnapshotQuarantinedCronAliases()
    {
        lock (_conversations)
            return _deletions.Where(owned => owned.NativeUnknown && owned.Controller is null
                    && !owned.AcquisitionPending && owned.Alias is { Namespace: DeletionAliasNamespace.CronJob })
                .Select(owned => new DeletionAliasRecovery(owned.OwnerUserId, owned.Alias!.Value)).ToArray();
    }

    internal Task<DeletionAdmission> AcquireConversationDeletionAsync(string connectionString,
        Guid ownerUserId, Guid conversationId, Action released, CancellationToken cancellationToken, DeletionAlias? alias = null) =>
        AcquireDeletionAsync(connectionString, ownerUserId, conversationId, false, released, cancellationToken, alias);

    internal Task<DeletionAdmission> AcquireAgentDeletionAsync(string connectionString,
        Guid ownerUserId, Guid agentId, Action released, CancellationToken cancellationToken) =>
        AcquireDeletionAsync(connectionString, ownerUserId, agentId, true, released, cancellationToken);

    internal Task<DeletionAdmission> AcquireDeletionAliasRecoveryAsync(Guid ownerUserId, DeletionAlias alias, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DeletionOwner? recovery;
        lock (_conversations)
        {
            if (_deletionAdmissionClosed) return Task.FromResult(new DeletionAdmission(DeletionAdmissionStatus.Unavailable));
            recovery = _deletions.SingleOrDefault(lease => lease.OwnerUserId == ownerUserId && lease.Alias == alias);
            if (recovery is null) return Task.FromResult(new DeletionAdmission(DeletionAdmissionStatus.NotFound));
            if (!TryReserveRecoveryLocked(recovery, out var blocked)) return Task.FromResult(blocked);
        }
        return AcquireReservedRecoveryAsync(recovery, token);
    }

    private static bool TryReserveRecoveryLocked(DeletionOwner recovery, out DeletionAdmission blocked)
    {
        if (recovery.Controller is not null || recovery.AcquisitionPending)
        {
            blocked = new(recovery.NativeUnknown ? DeletionAdmissionStatus.Unavailable : DeletionAdmissionStatus.Active);
            return false;
        }
        recovery.AcquisitionPending = true;
        blocked = default;
        return true;
    }

    private DeletionOwner? FindDeletionOwnerLocked(Guid ownerUserId, Guid targetId, bool wholeAgent,
        DeletionAlias? alias, out bool conflict)
    {
        var exact = _deletions.SingleOrDefault(lease => lease.OwnerUserId == ownerUserId
            && (wholeAgent ? lease.RootConversationId is null && lease.AgentId == targetId
                : lease.RootConversationId == targetId));
        var aliased = alias is { } value
            ? _deletions.SingleOrDefault(lease => lease.OwnerUserId == ownerUserId && lease.Alias == value) : null;
        conflict = exact is not null && aliased is not null && !ReferenceEquals(exact, aliased);
        var owned = aliased ?? exact;
        conflict |= owned is not null && alias is not null && owned.Alias is not null && owned.Alias != alias;
        return owned;
    }

    private async Task<DeletionAdmission> AcquireReservedRecoveryAsync(DeletionOwner recovery, CancellationToken token,
        DeletionAlias? alias = null)
    {
        var gateEntered = false;
        var published = false;
        try
        {
            await _claimGate.WaitAsync(token);
            gateEntered = true;
            lock (_conversations)
            {
                if (_deletionAdmissionClosed) return new(DeletionAdmissionStatus.Unavailable);
                if (alias is { } value && _deletions.Any(lease => lease.OwnerUserId == recovery.OwnerUserId
                        && lease.Alias == value && !ReferenceEquals(lease, recovery)))
                    return new(DeletionAdmissionStatus.Unavailable);
                var controller = new DeletionLease(this, recovery);
                recovery.Alias ??= alias;
                recovery.Controller = controller;
                recovery.AcquisitionPending = false;
                published = true;
                return new(DeletionAdmissionStatus.Acquired, controller);
            }
        }
        finally
        {
            Action? wake = null;
            if (!published)
                lock (_conversations)
                {
                    recovery.AcquisitionPending = false;
                    wake = RetireDeletionLocked(recovery);
                }
            if (gateEntered) _claimGate.Release();
            wake?.Invoke();
        }
    }

    private async Task<DeletionAdmission> AcquireDeletionAsync(string connectionString,
        Guid ownerUserId, Guid targetId, bool wholeAgent, Action released, CancellationToken token, DeletionAlias? alias = null)
    {
        ArgumentNullException.ThrowIfNull(released);
        token.ThrowIfCancellationRequested();
        DeletionOwner? recovery;
        var pendingReservation = false;
        lock (_conversations)
        {
            if (_deletionAdmissionClosed) return new(DeletionAdmissionStatus.Unavailable);
            recovery = FindDeletionOwnerLocked(ownerUserId, targetId, wholeAgent, alias, out var conflict);
            if (conflict) return new(DeletionAdmissionStatus.Unavailable);
            if (recovery is not null)
            {
                // Recover the saved owner before fresh target/existence checks.
                // A deleted row or newly queued input cannot strand an old RPC.
                if (!TryReserveRecoveryLocked(recovery, out var blocked)) return blocked;
            }
            else
            {
                // Pending acquisitions share the native-owner envelope. Recovery
                // borrows its existing slot, with at most one waiting controller.
                if (_deletions.Count + _pendingDeletionAdmissions >= MaximumDeletionLeases)
                    return new(DeletionAdmissionStatus.Unavailable);
                _pendingDeletionAdmissions++;
                pendingReservation = true;
            }
        }
        if (recovery is not null) return await AcquireReservedRecoveryAsync(recovery, token, alias);
        var gateEntered = false;
        // Acquire before caller mutation/row/global locks. Claims hold this gate
        // through SQL and registration; caller-held SQL locks can invert order.
        try
        {
            await _claimGate.WaitAsync(token);
            gateEntered = true;
            lock (_conversations)
            {
                if (_deletionAdmissionClosed) return new(DeletionAdmissionStatus.Unavailable);
                // Another acquisition may have published this exact scope/alias
                // while this request waited. Reconcile before any fresh lookup;
                // otherwise duplicate aliases could strand a saved native RPC.
                var saved = FindDeletionOwnerLocked(ownerUserId, targetId, wholeAgent, alias, out var conflict);
                if (conflict) return new(DeletionAdmissionStatus.Unavailable);
                if (saved is not null)
                {
                    if (saved.Controller is not null || saved.AcquisitionPending)
                        return new(saved.NativeUnknown ? DeletionAdmissionStatus.Unavailable : DeletionAdmissionStatus.Active);
                    var controller = new DeletionLease(this, saved);
                    saved.Controller = controller;
                    saved.Alias ??= alias;
                    _pendingDeletionAdmissions--;
                    pendingReservation = false;
                    return new(DeletionAdmissionStatus.Acquired, controller);
                }
            }
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
            var connection = ownerDb.Connection;
            await using var lookup = new NpgsqlCommand(wholeAgent
                ? "SELECT id FROM agents WHERE id=@target AND owner_user_id=@owner"
                : "SELECT agent_id FROM conversations WHERE id=@target AND owner_user_id=@owner", connection);
            lookup.Parameters.AddWithValue("target", targetId);
            lookup.Parameters.AddWithValue("owner", ownerUserId);
            if (await lookup.ExecuteScalarAsync(token) is not Guid agentId)
                return new(DeletionAdmissionStatus.NotFound);
            Guid[] guarded;
            Guid[] roots;
            Guid[] recoveryRoots;
            lock (_conversations)
            {
                if (_deletionAdmissionClosed) return new(DeletionAdmissionStatus.Unavailable);
                var overlapping = _deletions.Where(lease => lease.AgentId == agentId
                    && (wholeAgent || lease.RootConversationId is null)).ToArray();
                if (overlapping.Length != 0)
                    return new(overlapping.Any(lease => lease.RequiresRecovery)
                        ? DeletionAdmissionStatus.Unavailable : DeletionAdmissionStatus.Active);
                if (wholeAgent && _conversations.Values.Any(execution => execution.Claim.AgentId == agentId))
                    return new(DeletionAdmissionStatus.Active);
                guarded = wholeAgent ? [] : [.. _conversations.Where(pair => pair.Value.Claim.AgentId == agentId).Select(pair => pair.Key)];
                roots = wholeAgent ? [] : [.. _deletions.Where(lease => lease.AgentId == agentId).Select(lease => lease.RootConversationId!.Value)];
                recoveryRoots = wholeAgent ? [] : [.. _deletions.Where(lease => lease.AgentId == agentId && lease.RequiresRecovery).Select(lease => lease.RootConversationId!.Value)];
            }
            if (!wholeAgent && (guarded.Length != 0 || roots.Length != 0))
            {
                // Each seed follows only the UNIQUE child-conversation parent
                // index. UNION terminates historical cycles; no descendant list.
                const string overlapSql = """
                    WITH RECURSIVE ancestors(origin,id) AS (
                        SELECT seed,seed FROM unnest(@seeds::uuid[]) seed
                        UNION
                        SELECT ancestor.origin,task.parent_conversation_id
                        FROM ancestors ancestor JOIN team_members task
                          ON task.conversation_id=ancestor.id AND task.owner_user_id=@owner
                    )
                    SELECT CASE
                        WHEN EXISTS(SELECT 1 FROM ancestors
                            WHERE (id=@root AND origin=ANY(@recovery_roots))
                               OR (origin=@root AND id=ANY(@recovery_roots))) THEN 2
                        WHEN EXISTS(SELECT 1 FROM ancestors
                            WHERE (id=@root AND origin=ANY(@protected))
                               OR (origin=@root AND id=ANY(@roots))) THEN 1
                        ELSE 0 END;
                    """;
                await using var overlap = new NpgsqlCommand(overlapSql, connection);
                overlap.Parameters.AddWithValue("owner", ownerUserId);
                overlap.Parameters.AddWithValue("root", targetId);
                overlap.Parameters.AddWithValue("seeds", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
                    guarded.Concat(roots).Append(targetId).Distinct().ToArray());
                overlap.Parameters.AddWithValue("protected", NpgsqlDbType.Array | NpgsqlDbType.Uuid, guarded.Concat(roots).ToArray());
                overlap.Parameters.AddWithValue("roots", NpgsqlDbType.Array | NpgsqlDbType.Uuid, roots);
                overlap.Parameters.AddWithValue("recovery_roots", NpgsqlDbType.Array | NpgsqlDbType.Uuid, recoveryRoots);
                var conflict = (int)(await overlap.ExecuteScalarAsync(token))!;
                if (conflict != 0)
                    return new(conflict == 2 ? DeletionAdmissionStatus.Unavailable : DeletionAdmissionStatus.Active);
            }
            token.ThrowIfCancellationRequested();
            lock (_conversations)
            {
                if (_deletionAdmissionClosed) return new(DeletionAdmissionStatus.Unavailable);
                var owned = new DeletionOwner(ownerUserId, agentId, wholeAgent ? null : targetId, released) { Alias = alias };
                var controller = new DeletionLease(this, owned);
                owned.Controller = controller;
                _deletions.Add(owned);
                _pendingDeletionAdmissions--;
                pendingReservation = false;
                return new(DeletionAdmissionStatus.Acquired, controller);
            }
        }
        finally
        {
            lock (_conversations)
            {
                if (pendingReservation) _pendingDeletionAdmissions--;
            }
            if (gateEntered) _claimGate.Release();
        }
    }

    private Action? RetireDeletionLocked(DeletionOwner owned)
    {
        if (owned.Released || owned.Controller is not null || owned.AcquisitionPending || owned.NativeUnknown) return null;
        if (!_deletions.Remove(owned))
            throw new InvalidOperationException("Deletion no longer owns this exact admission record.");
        owned.Released = true;
        return owned.Wake;
    }

    // Cleanup owns its actual task beyond the worker's observation deadline.
    // Only a successful operation (including required subagent settlement) is
    // proof. An observation timeout never releases the conversation guard.
    internal async Task RetireAsync(Execution execution, Func<CancellationToken, Task> cleanup,
        TimeSpan initialObservation, CancellationToken stoppingToken,
        Action pending, Action confirmed, Func<Exception, Task> failed)
    {
        if (!execution.OwnedBy(this)) throw new ArgumentException("Cleanup belongs to a different settlement owner.", nameof(execution));
        ArgumentOutOfRangeException.ThrowIfNegative(initialObservation.Ticks);
        execution.BeginCleanup();
        Task operation;
        try { operation = cleanup(stoppingToken) ?? throw new InvalidOperationException("Cleanup returned no owned task."); }
        catch (Exception failure) { await FailCleanupAsync(execution, failure, failed); return; }
        try { await operation.WaitAsync(initialObservation); }
        catch (TimeoutException)
        {
            // A real operation timeout may race the observation timer. Observe
            // the actual task in either case instead of substituting that timer.
            if (!operation.IsCompleted && TryAdopt(execution, operation, confirmed, failed, out var retirement))
            {
                try { pending(); }
                finally { retirement!.Start(); }
                return;
            }
            // At capacity the current worker remains the owner: no unbounded
            // waiting queue or abandoned operation is created.
            await CompleteCleanupAsync(execution, operation, failed);
            return;
        }
        catch (Exception failure) { await FailCleanupAsync(execution, failure, failed); return; }
        execution.ConfirmCleanup();
    }

    private bool TryAdopt(Execution execution, Task operation, Action confirmed,
        Func<Exception, Task> failed, out PendingRetirement? retirement)
    {
        lock (_retirementGate)
        {
            if (_retirementClosing) throw new InvalidOperationException("Cleanup retirement admission is closed.");
            if (_retirements.Count >= MaximumPendingRetirements) { retirement = null; return false; }
            var owned = new PendingRetirement(async () =>
            {
                if (await CompleteCleanupAsync(execution, operation, failed)) confirmed();
            });
            retirement = owned;
            _retirements.Add(owned);
            _ = owned.Task.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully)
                {
                    lock (_retirementGate) _retirements.Remove(owned);
                }
                else
                {
                    // Retain failed tasks until shutdown joins every outcome.
                    // The worker also observes this signal while others wait.
                    _retirementFailure.TrySetResult((Exception?)completed.Exception ?? new TaskCanceledException(completed));
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }
    }

    private static async Task<bool> CompleteCleanupAsync(Execution execution, Task operation,
        Func<Exception, Task> failed)
    {
        try { await operation; }
        catch (Exception failure) { await FailCleanupAsync(execution, failure, failed); return false; }
        execution.ConfirmCleanup();
        return true;
    }

    private static async Task FailCleanupAsync(Execution execution, Exception failure, Func<Exception, Task> failed)
    {
        execution.RetainAfterCleanupFailure();
        try { await failed(failure); }
        catch (Exception diagnosticFailure)
        {
            throw new AggregateException("Foreground cleanup and its required diagnostic failed.", failure, diagnosticFailure);
        }
    }

    // Call after worker admission has stopped. Their shared lifetime has already
    // requested cancellation; joining, not that request, retires these owners.
    internal async Task DrainRetirementsAsync()
    {
        // Stop new deletion admission without evicting an unproved native owner.
        // Its service owns the actual operation; cancellation is not retirement.
        lock (_conversations) _deletionAdmissionClosed = true;
        PendingRetirement[] owned;
        lock (_retirementGate) { _retirementClosing = true; owned = [.. _retirements]; }
        var joined = Task.WhenAll(owned.Select(retirement => retirement.Task));
        try { await joined; }
        catch (Exception) when (joined.Exception is not null) { throw joined.Exception; }
        finally
        {
            lock (_retirementGate)
                foreach (var retirement in owned) _retirements.Remove(retirement);
        }
    }

    private sealed record GenerationQuarantine(
        Execution Execution, Guid OwnerUserId, Guid Generation, Func<Task>? Settled, Action? NotifyChanged);

    internal bool IsGenerationQuarantined(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        lock (_quarantined)
            return _quarantined.Any(item => item.OwnerUserId == ownerUserId
                && item.Execution.Claim.ConversationId == conversationId && item.Execution.Claim.Id == runId);
    }

    internal bool HasGenerationQuarantine(Guid ownerUserId, Guid generation)
    {
        lock (_quarantined)
            return _quarantined.Any(item => item.OwnerUserId == ownerUserId && item.Generation == generation);
    }

    internal (Guid OwnerUserId, Guid Generation)[] GenerationsAwaitingTermination()
    {
        lock (_quarantined)
            return [.. _quarantined.Select(item => (item.OwnerUserId, item.Generation)).Distinct()];
    }

    internal bool IsCleanupPending(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        Execution? execution;
        lock (_conversations)
            if (!_conversations.TryGetValue(conversationId, out execution)
                || execution.Claim.OwnerUserId != ownerUserId || execution.Claim.Id != runId)
                return false;
        return execution.CleanupPending;
    }

    /// <summary>
    /// A cleanup that failed on one lifecycle generation has only that generation left to fear: once its processes are proved gone
    /// (spec 13.5) nothing of the run can still be running, so its conversation can go on without restarting the server for everyone.
    /// </summary>
    internal void QuarantineUntilGenerationEnds(Execution execution, Guid ownerUserId, Guid generation,
        Func<Task>? settled = null, Action? notifyChanged = null)
    {
        lock (_quarantined) _quarantined.Add(new(execution, ownerUserId, generation, settled, notifyChanged));
    }

    /// <summary>Called only with the proof. Returns how many conversations this releases.</summary>
    internal async Task<int> ReleaseAfterGenerationEndedAsync(Guid ownerUserId, Guid generation)
    {
        GenerationQuarantine[] ended;
        lock (_quarantined)
        {
            ended = [.. _quarantined.Where(item => item.OwnerUserId == ownerUserId && item.Generation == generation)];
            _quarantined.RemoveAll(item => item.OwnerUserId == ownerUserId && item.Generation == generation);
        }
        List<Exception>? failures = null;
        foreach (var item in ended)
        {
            // The proof stands whatever a diagnostic does, and every conversation it releases is owed that release.
            try { if (item.Settled is { } settled) await settled(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
            item.Execution.ReleaseProvedStopped();
            try { item.NotifyChanged?.Invoke(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
        }
        if (failures is not null) throw new AggregateException("Settling released runs failed.", failures);
        return ended.Length;
    }

    internal Guid ForegroundScopeId(Guid conversationId, Guid runId)
    {
        lock (_conversations)
            return _conversations.TryGetValue(conversationId, out var current) && current.Claim.Id == runId
                ? current.Identity.ForegroundScopeId : runId;
    }

    private void Release(Execution execution, Action released)
    {
        var claim = execution.Claim;
        TaskCompletionSource? capacity;
        lock (_conversations)
        {
            if (!_conversations.TryGetValue(claim.ConversationId, out var current)
                || !ReferenceEquals(current, execution))
                throw new InvalidOperationException("Run settlement no longer owns this conversation guard.");
            _conversations.Remove(claim.ConversationId);
            capacity = _capacityChanged;
            _capacityChanged = null;
        }
        capacity?.TrySetResult();
        released();
    }

    internal readonly record struct ClaimIdentity(Guid AgentId, Guid RunId, Guid ForegroundScopeId);

    // One stable native owner survives distinct HTTP/controller lifetimes. The
    // record, pending context and controller are all bounded by the same eight
    // native slots; there is no per-retry ticket/history chain.
    internal sealed class DeletionOwner(Guid ownerUserId, Guid agentId, Guid? rootConversationId, Action wake)
    {
        internal Guid OwnerUserId { get; } = ownerUserId;
        internal Guid AgentId { get; } = agentId;
        internal Guid? RootConversationId { get; } = rootConversationId;
        internal Action Wake { get; } = wake;
        internal DeletionAlias? Alias { get; set; }
        internal DeletionLease? Controller { get; set; }
        internal bool AcquisitionPending { get; set; }
        internal bool NativeUnknown { get; set; }
        internal bool Released { get; set; }
        internal DeletionLease.NativeCleanup? PendingNativeCleanup { get; set; }
        internal bool RequiresRecovery => NativeUnknown && Controller is null;
    }

    internal sealed class DeletionLease(RunExecutionSettlement owner, DeletionOwner owned) : IDisposable
    {
        private bool _disposed;
        private NativeCleanup? _activeOperation;
        internal Guid OwnerUserId => owned.OwnerUserId;
        internal Guid AgentId => owned.AgentId;
        internal Guid? RootConversationId => owned.RootConversationId;
        internal bool RequiresRecovery { get { lock (owner._conversations) return owned.NativeUnknown; } }
        internal NativeCleanup? PendingNativeCleanup { get { lock (owner._conversations) return owned.PendingNativeCleanup; } }

        private void RequireControllerLocked()
        {
            if (_disposed || owned.Released || !ReferenceEquals(owned.Controller, this))
                throw new InvalidOperationException("Deletion no longer owns the current controller lease.");
        }

        internal NativeCleanup BeginNativeCleanup(PlaywrightOwnershipCatalog expectedCatalog)
        {
            ArgumentNullException.ThrowIfNull(expectedCatalog);
            lock (owner._conversations)
            {
                RequireControllerLocked();
                if (_activeOperation is { Outcome: NativeOutcome.Unknown })
                    throw new InvalidOperationException("This deletion controller already owns an unresolved native request.");
                // Service first reconciles the old scope using the complete same-
                // fence catalogue: each prior slot is absent or covered by this
                // RPC's complete selected set. This capture then subsumes it.
                var operation = new NativeCleanup(this, expectedCatalog, owned.NativeUnknown);
                _activeOperation = operation;
                owned.PendingNativeCleanup = operation;
                owned.NativeUnknown = true;
                return operation;
            }
        }

        internal void ConfirmNativeCleanup(NativeCleanup operation)
        {
            RequireIssuedOperation(operation);
            Action? wake;
            lock (owner._conversations)
            {
                if (operation.Outcome == NativeOutcome.NotAdmitted)
                    throw new InvalidOperationException("A non-admitted RPC cannot supply physical cleanup proof.");
                operation.Outcome = NativeOutcome.Confirmed;
                if (ReferenceEquals(owned.PendingNativeCleanup, operation))
                {
                    owned.NativeUnknown = false;
                    owned.PendingNativeCleanup = null;
                }
                wake = owner.RetireDeletionLocked(owned);
            }
            wake?.Invoke();
        }

        internal void NativeCleanupNotAdmitted(NativeCleanup operation)
        {
            RequireIssuedOperation(operation);
            Action? wake;
            lock (owner._conversations)
            {
                if (operation.Outcome == NativeOutcome.Confirmed)
                    throw new InvalidOperationException("A confirmed RPC cannot be relabeled non-admitted.");
                operation.Outcome = NativeOutcome.NotAdmitted;
                if (ReferenceEquals(owned.PendingNativeCleanup, operation))
                {
                    // Definitive no-effect applies only to THIS RPC. Its captured
                    // complete set still covers the earlier unresolved residents.
                    owned.NativeUnknown = operation.EarlierUnknown;
                    owned.PendingNativeCleanup = operation.EarlierUnknown ? operation : null;
                }
                wake = owner.RetireDeletionLocked(owned);
            }
            wake?.Invoke();
        }

        internal void ConfirmNativeRecovery(NativeCleanup pending)
        {
            ArgumentNullException.ThrowIfNull(pending);
            if (!pending.Issuer.BelongsTo(owned))
                throw new ArgumentException("Native recovery belongs to a different deletion owner.", nameof(pending));
            lock (owner._conversations)
            {
                RequireControllerLocked();
                if (_activeOperation is { Outcome: NativeOutcome.Unknown })
                    throw new InvalidOperationException("An active RPC still owns its observation and cannot be replaced by recovery.");
                if (!owned.NativeUnknown) return;
                if (!ReferenceEquals(owned.PendingNativeCleanup, pending))
                    throw new InvalidOperationException("The pending native cleanup capture changed before recovery proof.");
                // Only service-verified same-fence absence of every old SlotId
                // permits this no-RPC retirement. IDs are never reused, and all
                // managed admissions remain excluded by this exact owner.
                owned.NativeUnknown = false;
                owned.PendingNativeCleanup = null;
            }
        }

        private void RequireIssuedOperation(NativeCleanup operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            if (!ReferenceEquals(operation.Issuer, this))
                throw new ArgumentException("Native cleanup belongs to a different controller lease.", nameof(operation));
        }

        private bool BelongsTo(DeletionOwner candidate) => ReferenceEquals(owned, candidate);

        public void Dispose()
        {
            Action? wake;
            lock (owner._conversations)
            {
                if (_disposed) return;
                _disposed = true;
                if (!ReferenceEquals(owned.Controller, this)) return;
                owned.Controller = null;
                wake = owner.RetireDeletionLocked(owned);
            }
            wake?.Invoke();
        }

        internal enum NativeOutcome { Unknown, NotAdmitted, Confirmed }
        internal sealed class NativeCleanup(DeletionLease issuer, PlaywrightOwnershipCatalog expectedCatalog, bool earlierUnknown)
        {
            internal DeletionLease Issuer { get; } = issuer;
            internal PlaywrightOwnershipCatalog ExpectedCatalog { get; } = expectedCatalog;
            internal bool EarlierUnknown { get; } = earlierUnknown;
            internal NativeOutcome Outcome { get; set; }
        }
    }

    private sealed class PendingRetirement
    {
        private readonly TaskCompletionSource _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Task { get; }
        internal PendingRetirement(Func<Task> settle) => Task = ObserveAsync(settle);
        private async Task ObserveAsync(Func<Task> settle) { await _published.Task; await settle(); }
        internal void Start() => _published.TrySetResult();
    }

    internal sealed class Execution(
        RunExecutionSettlement owner, RunWorker.RunClaim claim, Action released) : IDisposable
    {
        private readonly object _gate = new();
        private bool _disposed;
        private bool _cleanupPending;
        private bool _cleanupConfirmed;
        private bool _cleanupFailed;
        private bool _released;
        internal RunWorker.RunClaim Claim { get; } = claim;
        // Pausing permanently fences the previous attempt. A resumed claim must
        // never reopen it, since requests from the previous attempt can arrive late.
        internal ClaimIdentity Identity { get; } = new(claim.AgentId, claim.Id,
            claim.ResumeStateJson is null ? claim.Id : Guid.NewGuid());
        internal bool OwnedBy(RunExecutionSettlement candidate) => ReferenceEquals(owner, candidate);
        internal bool CleanupPending { get { lock (_gate) return _cleanupPending && !_cleanupConfirmed; } }

        internal void BeginCleanup()
        {
            lock (_gate)
            {
                if (_disposed || _cleanupPending || _released)
                    throw new InvalidOperationException("Execution cleanup already retired or has an owner.");
                _cleanupPending = true;
            }
        }

        internal void ConfirmCleanup()
        {
            bool release;
            lock (_gate)
            {
                if (!_cleanupPending || _cleanupFailed)
                    throw new InvalidOperationException("Failed or unowned cleanup cannot confirm settlement.");
                _cleanupConfirmed = true;
                release = ReleaseReadyLocked();
            }
            if (release) owner.Release(this, released);
        }

        // Cleared by proof that nothing of the run can still be running: its generation's processes ended, or it never
        // reached an execution environment. Releasing it on a timeout could overlap live processes.
        internal void ReleaseProvedStopped()
        {
            bool release;
            lock (_gate)
            {
                _cleanupFailed = false;
                _cleanupPending = true;
                _cleanupConfirmed = true;
                release = ReleaseReadyLocked();
            }
            if (release) owner.Release(this, released);
        }

        internal void RetainAfterCleanupFailure()
        {
            lock (_gate)
            {
                if (_released) throw new InvalidOperationException("A released execution cannot be quarantined again.");
                _cleanupFailed = true;
            }
        }

        private bool ReleaseReadyLocked()
        {
            if (!_disposed || _released || _cleanupFailed || _cleanupPending && !_cleanupConfirmed) return false;
            _released = true;
            return true;
        }

        public void Dispose()
        {
            bool release;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                release = ReleaseReadyLocked();
            }
            if (release) owner.Release(this, released);
        }
    }
}
