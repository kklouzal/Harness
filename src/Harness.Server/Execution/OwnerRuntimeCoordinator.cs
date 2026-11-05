using System.Collections.Concurrent;

/// <summary>A held claim on a Ready generation: while any exists, the Pod is not idle-stopped.</summary>
internal sealed class OwnerRuntimeLease : IAsyncDisposable
{
    private readonly Action _release;
    private int _released;

    internal OwnerRuntimeLease(Guid owner, Guid generation, IExecRuntime runtime, INativeWorkerClient native, Action release)
    {
        OwnerUserId = owner;
        Generation = generation;
        Runtime = runtime;
        Native = native;
        _release = release;
    }

    internal Guid OwnerUserId { get; }
    internal Guid Generation { get; }
    internal IExecRuntime Runtime { get; }
    internal INativeWorkerClient Native { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) _release();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Per-owner access to execution. Acquire starts the Pod when needed; TryRunning never does.</summary>
internal interface IOwnerRuntimes
{
    Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken);
    IExecRuntime? TryRunning(Guid owner);
    INativeWorkerClient? TryRunningNative(Guid owner);
    /// <summary>Owners with a connected generation right now, for passive observation. Never wakes anything.</summary>
    IReadOnlyCollection<Guid> RunningOwners { get; }
    Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken);
    void MarkActivity(Guid owner);
    /// <summary>
    /// The account lost its authority: drains the owner's Pod now, live work included, and never starts one. Repeat until
    /// it reports stopped; a generation whose end cannot be proved stays quarantined and is reported as such (spec 16.3).
    /// </summary>
    Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken);
}

/// <summary>
/// Account purge's one need from native storage (spec 9.2.3). Removes the owner's native home, including its durable sign-in
/// journals, and their network policy object. It refuses until that owner's runtime is proved stopped, so it cannot race a live
/// writer, and is safe to repeat.
/// </summary>
internal interface IOwnerNativeStateRetirement
{
    Task RetireNativeStateAsync(Guid owner, CancellationToken cancellationToken);
    /// <summary>Bounded retention of native session files (spec 9.2.3, 11.3). Skipped, returning zero, unless the runtime is proved stopped.</summary>
    Task<int> SweepNativeSessionsAsync(Guid owner, CancellationToken cancellationToken);
}

/// <summary>Connects to a generation's two components and proves each is the exact Pod the server expects.</summary>
internal interface IOwnerRuntimeConnector
{
    Task<OwnerRuntimeConnection> ConnectAsync(Guid owner, Guid generation, string podUid, CancellationToken cancellationToken);
    /// <summary>True when neither component accepts a connection: each is its container's PID 1, so its container's processes ended.</summary>
    Task<bool> BothComponentsGoneAsync(Guid owner, Guid generation, CancellationToken cancellationToken);
}

internal sealed record OwnerRuntimeConnection(IExecRuntime Execution, INativeWorkerClient Native) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        (Execution as IDisposable)?.Dispose();
        (Native as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>What a generation's start and end owe the owner's durable state.</summary>
internal interface IOwnerRuntimeRecovery
{
    /// <summary>A generation connected, new or after a server restart. Runs before any work is admitted to it.</summary>
    Task OnGenerationReadyAsync(Guid owner, Guid generation, IExecRuntime runtime, CancellationToken cancellationToken);
    /// <summary>The generation's termination was proved.</summary>
    Task OnGenerationStoppedAsync(Guid owner, Guid generation, CancellationToken cancellationToken);
}

/// <summary>
/// One owner, one Pod (spec 13). Concurrent requesters join one start. Admission, drain and capacity go
/// through PostgreSQL conditional transitions, so a restarted server reconciles rather than overlaps. An
/// identity that cannot be proved terminated stays reserved and blocks replacement: there is no
/// force-delete-and-replace path and no fallback to another runtime.
/// </summary>
internal sealed class OwnerRuntimeCoordinator(
    OwnerRuntimeSettings settings,
    OwnerRuntimeStore store,
    OwnerRuntimeFiles files,
    IOwnerPodApi pods,
    IOwnerRuntimeConnector connector,
    IEnumerable<IOwnerRuntimeRecovery> recoveries,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<OwnerRuntimeCoordinator> logger,
    DatabaseInitializationReadiness? readiness = null) : BackgroundService, IOwnerRuntimes, IOwnerNativeStateRetirement
{
    internal static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    internal const int MaximumWaitersPerOwner = 32;
    internal const int MaximumWaiters = 256;

    private sealed class Entry(Guid owner)
    {
        internal Guid Owner { get; } = owner;
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal volatile OwnerRuntimeConnection? Connection;
        internal Guid Generation;
        internal int Leases;
        internal int Waiters;
        internal long LastActivityTicks;
        internal string? PodUid;
        // What the owner's policy object was last set to, so an unchanged list costs no API call.
        internal string? AppliedAllowlist;
    }

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly TaskCompletionSource _reconciled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _waiters;

    private Entry EntryFor(Guid owner) => _entries.GetOrAdd(owner, static key => new Entry(key));

    public IExecRuntime? TryRunning(Guid owner) =>
        _entries.TryGetValue(owner, out var entry) ? entry.Connection?.Execution : null;

    public INativeWorkerClient? TryRunningNative(Guid owner) =>
        _entries.TryGetValue(owner, out var entry) ? entry.Connection?.Native : null;

    public IReadOnlyCollection<Guid> RunningOwners =>
        _entries.Where(entry => entry.Value.Connection is not null).Select(entry => entry.Key).ToArray();

    public void MarkActivity(Guid owner)
    {
        if (_entries.TryGetValue(owner, out var entry))
            Volatile.Write(ref entry.LastActivityTicks, timeProvider.GetUtcNow().UtcTicks);
    }

    public async Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken)
    {
        var row = await store.GetAsync(owner, cancellationToken);
        return row is null
            ? new OwnerRuntimeStatus(OwnerRuntimeStates.Stopped, null, null, null, false)
            : new OwnerRuntimeStatus(row.State, row.Generation, row.LastActivityAt, row.ReasonCode, row.State == OwnerRuntimeStates.Quarantined);
    }

    public async Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken)
    {
        try { await _reconciled.Task.WaitAsync(settings.StartupDeadline, timeProvider, cancellationToken); }
        catch (TimeoutException)
        {
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                "Execution environments are not available yet: the server has not finished reconciling them.");
        }
        var entry = EntryFor(owner);
        var waiters = Interlocked.Increment(ref _waiters);
        if (Interlocked.Increment(ref entry.Waiters) > MaximumWaitersPerOwner || waiters > MaximumWaiters)
        {
            Interlocked.Decrement(ref entry.Waiters);
            Interlocked.Decrement(ref _waiters);
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Capacity, "Too much work is waiting for this execution environment.");
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(settings.StartupDeadline + settings.TerminationGrace);
            await entry.Gate.WaitAsync(deadline.Token);
            try
            {
                // Under the gate: a disablement commits before StopForAccountAsync takes it, so either this lease exists
                // when that drain begins, or this read sees the account denied. Neither order leaves work behind.
                if (purpose != OwnerRuntimePurpose.Settlement
                    && !await AccountDirectory.IsActiveAsync(ConnectionString, owner, deadline.Token))
                    throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.AccountInactive, "This account cannot start work.");
                var connection = entry.Connection ?? await StartAsync(entry, deadline.Token);
                Interlocked.Increment(ref entry.Leases);
                Volatile.Write(ref entry.LastActivityTicks, timeProvider.GetUtcNow().UtcTicks);
                return new OwnerRuntimeLease(owner, entry.Generation, connection.Execution, connection.Native, () =>
                {
                    Interlocked.Decrement(ref entry.Leases);
                    Volatile.Write(ref entry.LastActivityTicks, timeProvider.GetUtcNow().UtcTicks);
                });
            }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            Interlocked.Decrement(ref entry.Waiters);
            Interlocked.Decrement(ref _waiters);
        }
    }

    public async Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken)
    {
        var entry = EntryFor(owner);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            if (await store.GetAsync(owner, cancellationToken) is { } row && row.Generation is { } generation && row.PodName is not null)
                switch (row.State)
                {
                    case OwnerRuntimeStates.Ready:
                        var drainDeadline = timeProvider.GetUtcNow() + settings.TerminationGrace;
                        if (await store.TransitionAsync(owner, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Draining, null, "account_revoked", drainDeadline, cancellationToken))
                        {
                            await DropConnectionAsync(entry, generation);
                            await pods.DeletePodAsync(row.PodName, row.PodUid!, cancellationToken);
                        }
                        break;
                    case OwnerRuntimeStates.Starting:
                        // This process is not starting it (the gate is free), so an earlier lifetime was. Its Pod may exist.
                        await store.TransitionAsync(owner, generation, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Unavailable, null, "account_revoked", null, cancellationToken);
                        break;
                }
            // Settling needs no idle or settled work, so it can run at once rather than wait for the next pass.
            if (await store.GetAsync(owner, cancellationToken) is { } current && current.Generation is { } live && current.PodName is not null)
                switch (current.State)
                {
                    case OwnerRuntimeStates.Draining:
                        await FinishDrainAsync(current, live, cancellationToken);
                        break;
                    case OwnerRuntimeStates.Unavailable:
                    case OwnerRuntimeStates.Quarantined:
                        await TrySettleAsync(current, live, cancellationToken);
                        break;
                }
        }
        finally { entry.Gate.Release(); }
        return await GetStatusAsync(owner, cancellationToken);
    }

    // Under the gate every start takes, so a start cannot begin while the home goes. Purge has already made the account inactive.
    public async Task RetireNativeStateAsync(Guid owner, CancellationToken cancellationToken)
    {
        var entry = EntryFor(owner);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            var row = await store.GetAsync(owner, cancellationToken);
            if (entry.Connection is not null || row is not null && row.State != OwnerRuntimeStates.Stopped)
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Quarantined,
                    "This account's execution environment has not been proved stopped.");
            files.EraseNativeHome(owner);
            await pods.DeleteNetworkAllowlistAsync(owner, cancellationToken);
            entry.AppliedAllowlist = null;
        }
        finally { entry.Gate.Release(); }
    }

    // Same fence as erasing, without waiting: nothing can write while it walks, and a start in progress just means another hour.
    public async Task<int> SweepNativeSessionsAsync(Guid owner, CancellationToken cancellationToken)
    {
        var entry = EntryFor(owner);
        if (!await entry.Gate.WaitAsync(0, cancellationToken)) return 0;
        try
        {
            var row = await store.GetAsync(owner, cancellationToken);
            return entry.Connection is not null || row is not null && row.State != OwnerRuntimeStates.Stopped
                ? 0 : files.SweepNativeSessions(owner, timeProvider.GetUtcNow());
        }
        finally { entry.Gate.Release(); }
    }

    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    private async Task<OwnerRuntimeConnection> StartAsync(Entry entry, CancellationToken cancellationToken)
    {
        var owner = entry.Owner;
        var existing = await store.GetAsync(owner, cancellationToken);
        if (existing is not null && existing.State != OwnerRuntimeStates.Stopped)
        {
            // Draining finishes first; a request during drain waits for the next generation, never the closing one.
            if (existing.State == OwnerRuntimeStates.Draining)
            {
                await WaitForSettledAsync(entry, existing, cancellationToken);
                existing = await store.GetAsync(owner, cancellationToken);
            }
            if (existing is not null && existing.State is OwnerRuntimeStates.Unavailable or OwnerRuntimeStates.Starting or OwnerRuntimeStates.Ready)
                existing = await RetireUnusableAsync(existing, cancellationToken);
            if (existing is not null && existing.State != OwnerRuntimeStates.Stopped)
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Quarantined,
                    "This execution environment is waiting for its previous processes to be confirmed stopped.");
        }

        files.PrepareOwner(owner);
        var allowlist = await AccountDirectory.NetworkAllowlistAsync(ConnectionString, owner, cancellationToken);
        var generation = Guid.NewGuid();
        var podName = OwnerRuntimeSettings.PodName(owner, generation);
        var deadline = timeProvider.GetUtcNow() + settings.StartupDeadline;
        var row = await store.ElectStartAsync(owner, generation, podName, settings.MaximumActivePods, deadline, cancellationToken)
            ?? throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Capacity,
                "Every execution slot is in use. Try again when another environment has stopped.");
        OwnerRuntimeConnection? connection = null;
        try
        {
            await pods.ApplyNetworkAllowlistAsync(owner, allowlist, cancellationToken);
            entry.AppliedAllowlist = AllowlistKey(allowlist);
            files.PrepareGeneration(owner, generation);
            var uid = await pods.CreatePodAsync(owner, generation, cancellationToken);
            entry.PodUid = uid;
            await store.TransitionAsync(owner, generation, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Starting, uid, null, deadline, cancellationToken);
            await WaitForRunningAsync(podName, deadline, cancellationToken);
            connection = await connector.ConnectAsync(owner, generation, uid, cancellationToken);
            foreach (var recovery in recoveries)
                await recovery.OnGenerationReadyAsync(owner, generation, connection.Execution, cancellationToken);
            await store.TransitionAsync(owner, generation, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Ready, uid, null, null, cancellationToken);
            entry.Generation = generation;
            entry.Connection = connection;
            return connection;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (connection is not null) await connection.DisposeAsync();
            // The Pod may exist, also when the last waiter gave up. Its identity stays reserved until termination is established,
            // and Unavailable is what reconciliation settles: no later request of this owner has to come along for that.
            var cancelled = exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
            await store.TransitionAsync(owner, generation, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Unavailable, null,
                cancelled ? "start_cancelled" : "start_failed", null, CancellationToken.None);
            if (cancelled) throw;
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Owner runtime start failed for generation {Generation}", generation);
            throw exception as OwnerRuntimeUnavailableException ?? new OwnerRuntimeUnavailableException(
                OwnerRuntimeUnavailableException.StartFailed, "The execution environment did not start.");
        }
    }

    private static string AllowlistKey(IReadOnlyList<string> ranges) => string.Join(',', ranges);

    private async Task WaitForRunningAsync(string podName, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pod = await pods.GetPodAsync(podName, cancellationToken);
            if (pod is { AllRunning: true }) return;
            // One component is enough: nothing restarts it, so the rest of the deadline could only keep the person waiting (a bad native home, found in staging).
            if (pod is { AnyTerminated: true } || pod?.Phase is "Failed" or "Succeeded")
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "The execution environment exited during startup.");
            if (timeProvider.GetUtcNow() >= deadline)
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                    pod?.WaitingReason is { } reason ? $"The execution environment did not start in time ({reason})." : "The execution environment did not start in time.");
            await Task.Delay(PollInterval, timeProvider, cancellationToken);
        }
    }

    private async Task WaitForSettledAsync(Entry entry, OwnerRuntimeRow row, CancellationToken cancellationToken)
    {
        while (true)
        {
            var current = await store.GetAsync(entry.Owner, cancellationToken);
            if (current is null || current.State != OwnerRuntimeStates.Draining || current.Generation != row.Generation) return;
            await Task.Delay(PollInterval, timeProvider, cancellationToken);
        }
    }

    /// <summary>A generation this process cannot use: settle it if its end can be proved, else it stays and blocks.</summary>
    private async Task<OwnerRuntimeRow?> RetireUnusableAsync(OwnerRuntimeRow row, CancellationToken cancellationToken)
    {
        if (row.Generation is not { } generation || row.PodName is null) return row;
        var pod = await pods.GetPodAsync(row.PodName, cancellationToken);
        if (pod is null)
        {
            // API absence alone is not proof. A generation that recorded no Pod UID never reached a create that returned;
            // the sockets give direct evidence for one that did.
            if (await connector.BothComponentsGoneAsync(row.OwnerUserId, generation, cancellationToken))
            {
                await SettleStoppedAsync(row.OwnerUserId, generation, cancellationToken);
                return await store.GetAsync(row.OwnerUserId, cancellationToken);
            }
            await store.TransitionAsync(row.OwnerUserId, generation, row.State, OwnerRuntimeStates.Quarantined, null, "termination_unproved", null, cancellationToken);
            return await store.GetAsync(row.OwnerUserId, cancellationToken);
        }
        if (!pod.Terminated)
            await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
        return await store.GetAsync(row.OwnerUserId, cancellationToken);
    }

    private async Task SettleStoppedAsync(Guid owner, Guid generation, CancellationToken cancellationToken)
    {
        if (!await store.MarkStoppedAsync(owner, generation, cancellationToken)) return;
        files.RetireGeneration(owner, generation);
        foreach (var recovery in recoveries)
        {
            // The owner is already stopped. A failure here leaves rows for the next generation's recovery, never a stuck owner.
            try { await recovery.OnGenerationStoppedAsync(owner, generation, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Settling stopped generation {Generation} failed; the next generation retries it", generation);
            }
        }
        if (_entries.TryGetValue(owner, out var entry) && entry.Generation == generation)
        {
            var connection = entry.Connection;
            entry.Connection = null;
            if (connection is not null) await connection.DisposeAsync();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (readiness is not null) await readiness.WaitAsync(stoppingToken);
        // Server readiness never depends on this: while Kubernetes is unreachable, accounts and pages work,
        // and acquisition reports execution unavailable.
        while (true)
        {
            try { await ReconcileAtStartupAsync(stoppingToken); break; }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Owner runtime startup reconciliation failed; retrying.");
                await Task.Delay(ReconcileInterval, timeProvider, stoppingToken);
            }
        }
        _reconciled.TrySetResult();
        using var timer = new PeriodicTimer(ReconcileInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await ReconcileOnceAsync(stoppingToken); }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Owner runtime reconciliation failed; retrying.");
            }
        }
    }

    // Rebuilds reservations from durable rows and every actual Pod, including generations no row knows about,
    // before admitting anything. Live Pods are connected, not replaced.
    internal async Task ReconcileAtStartupAsync(CancellationToken cancellationToken)
    {
        var actual = await pods.ListPodsAsync(cancellationToken);
        var rows = await store.ListLiveAsync(cancellationToken);
        var known = rows.Where(row => row.PodName is not null).ToDictionary(row => row.PodName!, StringComparer.Ordinal);
        var unclaimed = actual.Where(pod => !known.ContainsKey(pod.Name)).ToArray();
        foreach (var pod in unclaimed)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Deleting owner Pod {Pod}: no durable generation claims it.", pod.Name);
            await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
        }
        await WaitForUnclaimedPodsAsync(unclaimed, cancellationToken);
        foreach (var row in rows)
        {
            if (row.State is OwnerRuntimeStates.Ready && row.Generation is { } generation && row.PodUid is { } uid)
            {
                var pod = actual.FirstOrDefault(candidate => candidate.Name == row.PodName && candidate.Uid == uid);
                if (pod is { AllRunning: true })
                {
                    try
                    {
                        var entry = EntryFor(row.OwnerUserId);
                        if (entry.Connection is not null && entry.Generation == generation) continue; // A retried pass.
                        var connection = await connector.ConnectAsync(row.OwnerUserId, generation, uid, cancellationToken);
                        foreach (var recovery in recoveries)
                            await recovery.OnGenerationReadyAsync(row.OwnerUserId, generation, connection.Execution, cancellationToken);
                        // This server lost every sign-in's session binding, so none can be followed up. Pending ones would only pin the Pod.
                        await connection.Native.AbandonLoginsAsync(cancellationToken);
                        entry.Generation = generation;
                        entry.PodUid = uid;
                        entry.Connection = connection;
                        Volatile.Write(ref entry.LastActivityTicks, timeProvider.GetUtcNow().UtcTicks);
                        continue;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not reconnect to generation {Generation}", generation);
                    }
                }
                await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Unavailable, null, "reconnect_failed", null, cancellationToken);
            }
            else if (row.State == OwnerRuntimeStates.Starting && row.Generation is { } starting)
            {
                await store.TransitionAsync(row.OwnerUserId, starting, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Unavailable, null, "server_restarted", null, cancellationToken);
            }
        }
        await ReconcileOnceAsync(cancellationToken);
    }

    // A Pod no row claims may be the owner's about to be started, and one owner never has two: nothing is admitted while one
    // still terminates. Past the bound the pass fails, so admission stays closed and startup reconciliation runs again.
    private async Task WaitForUnclaimedPodsAsync(IReadOnlyList<OwnerPodObservation> unclaimed, CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetUtcNow() + 2 * settings.TerminationGrace;
        foreach (var pod in unclaimed)
            while (await pods.GetPodAsync(pod.Name, cancellationToken) is { } still && still.Uid == pod.Uid)
            {
                if (timeProvider.GetUtcNow() >= deadline)
                    throw new InvalidOperationException($"Owner Pod {pod.Name}, which no durable generation claims, has not terminated.");
                await Task.Delay(PollInterval, timeProvider, cancellationToken);
            }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var row in await store.ListLiveAsync(cancellationToken))
        {
            if (row.Generation is not { } generation || row.PodName is null) continue;
            // One owner's failure stays that owner's: the rest still get their idle stop and settlement this pass.
            try
            {
                switch (row.State)
                {
                    case OwnerRuntimeStates.Ready:
                        await ReviewReadyAsync(row, generation, cancellationToken);
                        break;
                    case OwnerRuntimeStates.Starting:
                        await ReviewStartingAsync(row, generation, cancellationToken);
                        break;
                    case OwnerRuntimeStates.Draining:
                        await FinishDrainAsync(row, generation, cancellationToken);
                        break;
                    case OwnerRuntimeStates.Unavailable:
                    case OwnerRuntimeStates.Quarantined:
                        await TrySettleAsync(row, generation, cancellationToken);
                        break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Reconciling generation {Generation} failed; retrying next pass.", generation);
            }
        }
    }

    // A start past its deadline with nobody holding the gate lost its starter: its failure could not be recorded when it ended.
    private async Task ReviewStartingAsync(OwnerRuntimeRow row, Guid generation, CancellationToken cancellationToken)
    {
        if (row.TransitionDeadline is { } deadline && timeProvider.GetUtcNow() <= deadline) return;
        var entry = EntryFor(row.OwnerUserId);
        if (!await entry.Gate.WaitAsync(0, cancellationToken)) return;
        try { await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Unavailable, null, "start_abandoned", null, cancellationToken); }
        finally { entry.Gate.Release(); }
    }

    // A changed list reaches a running Pod without restarting it (spec 14.5). The Pod keeps what it had until this succeeds,
    // which the next pass retries.
    private async Task ReconcileAllowlistAsync(Entry entry, CancellationToken cancellationToken)
    {
        var ranges = await AccountDirectory.NetworkAllowlistAsync(ConnectionString, entry.Owner, cancellationToken);
        var key = AllowlistKey(ranges);
        if (key == entry.AppliedAllowlist) return;
        await pods.ApplyNetworkAllowlistAsync(entry.Owner, ranges, cancellationToken);
        entry.AppliedAllowlist = key;
    }

    private async Task ReviewReadyAsync(OwnerRuntimeRow row, Guid generation, CancellationToken cancellationToken)
    {
        var entry = EntryFor(row.OwnerUserId);
        var pod = await pods.GetPodAsync(row.PodName!, cancellationToken);
        if (pod is null || pod.Uid != row.PodUid || !pod.AllRunning)
        {
            // Failure of one container does not prove its sibling or external effects ended.
            await DropConnectionAsync(entry, generation);
            await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Unavailable, null, "component_failed", null, cancellationToken);
            return;
        }
        await ReconcileAllowlistAsync(entry, cancellationToken);
        if (Volatile.Read(ref entry.Leases) > 0 || entry.Connection is null) return;
        var last = new DateTimeOffset(Volatile.Read(ref entry.LastActivityTicks), TimeSpan.Zero);
        // Status reads the durable row, with the server's own clock; a client's timestamp never reaches this.
        if (last > row.LastActivityAt) await store.TouchAsync(row.OwnerUserId, cancellationToken);
        if (timeProvider.GetUtcNow() - last < settings.IdleTimeout) return;
        if (!await entry.Gate.WaitAsync(0, cancellationToken)) return;
        try
        {
            if (Volatile.Read(ref entry.Leases) > 0) return;
            if (!await IsSettledForDrainAsync(entry.Connection!, cancellationToken)) return;
            // Idle native hosts close before the Pod is deleted, so their processes settle under the grace period rather than be killed by it.
            if (!(await entry.Connection!.Native.RetireIdleHostsAsync(cancellationToken)).SettlementConfirmed) return;
            var drainDeadline = timeProvider.GetUtcNow() + settings.TerminationGrace;
            if (!await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Draining, null, null, drainDeadline, cancellationToken)) return;
            await DropConnectionAsync(entry, generation);
            await pods.DeletePodAsync(row.PodName!, row.PodUid!, cancellationToken);
        }
        finally { entry.Gate.Release(); }
    }

    // A background service, terminal or browser is live work even with no output. Native settlement is checked the same way.
    private static async Task<bool> IsSettledForDrainAsync(OwnerRuntimeConnection connection, CancellationToken cancellationToken)
    {
        var state = await connection.Execution.GetLiveWorkAsync(cancellationToken);
        if (state.HasLiveWork) return false;
        var native = await connection.Native.GetStateAsync(cancellationToken);
        return !native.HasLiveWork;
    }

    private async Task FinishDrainAsync(OwnerRuntimeRow row, Guid generation, CancellationToken cancellationToken)
    {
        var pod = await pods.GetPodAsync(row.PodName!, cancellationToken);
        if (pod is null || pod.Uid != row.PodUid)
        {
            // Our delete was graceful, but someone else's force-delete also empties the API, with processes still running (spec 13.5).
            if (await connector.BothComponentsGoneAsync(row.OwnerUserId, generation, cancellationToken))
            {
                await SettleStoppedAsync(row.OwnerUserId, generation, cancellationToken);
                return;
            }
        }
        // Repeating a graceful delete changes nothing, and it is what rescues one the API failed to take when the drain began.
        else await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
        if (row.TransitionDeadline is { } deadline && timeProvider.GetUtcNow() > deadline + settings.TerminationGrace)
            await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Draining, OwnerRuntimeStates.Quarantined, null, "termination_overdue", null, cancellationToken);
    }

    private async Task TrySettleAsync(OwnerRuntimeRow row, Guid generation, CancellationToken cancellationToken)
    {
        var pod = await pods.GetPodAsync(row.PodName!, cancellationToken);
        if (pod is not null)
        {
            // Graceful and exact, so safe to repeat; a quarantined Pod is otherwise stuck if its one delete never took.
            await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
            return;
        }
        if (await connector.BothComponentsGoneAsync(row.OwnerUserId, generation, cancellationToken))
            await SettleStoppedAsync(row.OwnerUserId, generation, cancellationToken);
    }

    private async Task DropConnectionAsync(Entry entry, Guid generation)
    {
        if (entry.Generation != generation) return;
        var connection = entry.Connection;
        entry.Connection = null;
        if (connection is not null) await connection.DisposeAsync();
    }
}
