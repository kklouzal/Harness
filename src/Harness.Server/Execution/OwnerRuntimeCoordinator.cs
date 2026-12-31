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

/// <summary>Per-owner access to execution. Acquire starts the Pod when needed; AcquireIfRunning and TryRunning never do.</summary>
internal interface IOwnerRuntimes
{
    Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken);
    /// <summary>
    /// A lease on the Pod only if it is running, for automatic background work: refused with
    /// <see cref="OwnerRuntimeUnavailableException.Stopped"/> otherwise. Unlike <see cref="TryRunning"/> it holds the Pod while held.
    /// </summary>
    Task<OwnerRuntimeLease> AcquireIfRunningAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) =>
        TryRunning(owner) is null ? throw OwnerRuntimeUnavailableException.NotRunning() : AcquireAsync(owner, purpose, cancellationToken);
    /// <summary>
    /// Starts the Pod for work that will most likely need it, so that the work finds it ready. Holds nothing and reports nothing: the work
    /// acquires it as always, joins this start if it still runs, and gets any failure itself. Never takes the last free slot.
    /// </summary>
    Task StartAheadAsync(Guid owner) => Task.CompletedTask;
    IExecRuntime? TryRunning(Guid owner);
    INativeWorkerClient? TryRunningNative(Guid owner);
    /// <summary>
    /// Completes once nothing an earlier server left running in this owner's environment can still be running unobserved: this
    /// server's startup pass has reconnected the owner's live generation and recovered it (OwnerGenerationRecovery joined its
    /// commands), or that generation was proved stopped, or the owner had none. A run awaits it before it does anything, so a
    /// turn resumed after a restart never edits the worktree beside a command of the run it continues. Bounded by the start
    /// deadline, then refused with <see cref="OwnerRuntimeUnavailableException"/>. Free once settled.
    /// </summary>
    Task WaitStartupRecoveredAsync(Guid owner, CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>Owners with a connected generation right now, for passive observation. Never wakes anything.</summary>
    IReadOnlyCollection<Guid> RunningOwners { get; }
    Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken);
    void MarkActivity(Guid owner);
    /// <summary>
    /// The account lost its authority: drains the owner's Pod now, live work included, and never starts one. Repeat until
    /// it reports stopped; a generation whose end cannot be proved stays quarantined and is reported as such (spec 16.3).
    /// </summary>
    Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken);

    /// <summary>
    /// Claude sign-in in its own Pod, the only place it ever runs (spec 13.1). Fences a running worker's Claude work, starts the Pod and hands its
    /// worker to <paramref name="start"/>, which starts the login. Returns the sign-in's identity. One per owner: a second is a capacity refusal,
    /// as is a running turn that does not finish in time, and in that case nothing changed and no Pod was created.
    /// </summary>
    Task<Guid> StartClaudeSignInAsync(Guid owner, Func<INativeWorkerClient, CancellationToken, Task> start, CancellationToken cancellationToken) =>
        throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime, OwnerRuntimeUnavailableException.NoRuntimeMessage);
    /// <summary>Its worker while it is the owner's sign-in. Never starts anything, like TryRunningNative.</summary>
    INativeWorkerClient? TryRunningClaudeSignIn(Guid owner) => null;
    /// <summary>A login may still be writing this owner's Claude credentials. While true no Claude work is admitted for them, in any Pod.</summary>
    bool IsClaudeSignInPending(Guid owner) => false;
    /// <summary>It settled, or its owner gave up on it: the Pod goes. Safe to repeat, and a no-op for a sign-in that is no longer the owner's.</summary>
    Task EndClaudeSignInAsync(Guid owner, Guid signIn, CancellationToken cancellationToken) => Task.CompletedTask;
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
    /// <summary>A sign-in Pod has the one component, on its own leaf, proving the same identity plus its role.</summary>
    Task<INativeWorkerClient> ConnectSignInAsync(Guid owner, Guid signIn, string podUid, CancellationToken cancellationToken) =>
        throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "This connector has no sign-in Pods.");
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
/// One owner, one Pod (spec 13), plus at most one Claude sign-in Pod beside it. Concurrent requesters join one start. Admission, drain and capacity go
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
    DatabaseInitializationReadiness? readiness = null,
    RunExecutionSettlement? settlement = null) : BackgroundService, IOwnerRuntimes, IOwnerNativeStateRetirement
{
    internal static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    // Waits on the API poll fast for the first 5 s, which covers a measured cold start (4.0 s in staging, 06d-memory), then every 2 s:
    // at most about 60 reads over a 120 s deadline instead of 240.
    private const int FastPolls = 10;
    private static readonly TimeSpan SlowPollInterval = TimeSpan.FromSeconds(2);
    private static TimeSpan PollDelay(int attempt) => attempt < FastPolls ? PollInterval : SlowPollInterval;
    // A run waits once, for its first tool. All 64 runs an installation executes at once can be one owner's, beside its other work.
    internal const int MaximumWaitersPerOwner = 64 + 32;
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
        // In memory by design: a restarted server deletes every sign-in Pod, since no row claims one. Set under Gate, cleared once its end is proved.
        internal volatile SignInPod? SignIn;
        internal int StartingAhead;
        // Why the last start ahead failed, until work is told or its remains are gone. Under Gate.
        internal OwnerRuntimeUnavailableException? AheadFailure;
    }

    // One owner's Claude sign-in Pod. Not a generation: it has no row, holds no slot of MaximumActivePods, and recovery never sees it.
    private sealed class SignInPod(Guid id, string podName, DateTimeOffset expiresAt)
    {
        internal Guid Id { get; } = id;
        internal string PodName { get; } = podName;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal CancellationTokenSource Starting { get; } = new();
        internal TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile INativeWorkerClient? Worker;
        // The starter has returned, so no create can still arrive: only then can absence from the API mean gone.
        internal volatile bool StartDone;
        internal volatile bool LoginStarted;
        internal volatile bool Stopping;
        // The worker itself said no login or writer remains. Until then the fence holds, however the Pod is doing.
        internal volatile bool Settled;
        internal int Watching;
    }

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    // Pods startup found that no row claims and that are not yet proved gone, by owner. Only that owner waits for them (spec 13.5); the
    // rest are admitted. In memory: a restarted server lists the same API objects again. Changed only at startup or under the owner's gate.
    private readonly ConcurrentDictionary<Guid, UnclaimedPods> _unclaimed = new();

    private sealed record UnclaimedPods(OwnerPodObservation[] Pods, DateTimeOffset Since);
    private readonly TaskCompletionSource _reconciled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Generations an earlier server left admitting work (ready or starting) that the startup pass could not reconnect and recover,
    // by owner, until each is proved stopped (SettleStoppedAsync, or no live row names it any more: ReconcileOnceAsync). These are where the runs a restart interrupted were working: a
    // run's work goes to its owner's row generation. Draining and failed generations reject new work but can still hold
    // work admitted earlier, including a paused attempt. Written only by the startup pass, before _reconciled completes.
    private readonly ConcurrentDictionary<Guid, StartupHeld> _startupHeld = new();
    private sealed record StartupHeld(Guid Generation, TaskCompletionSource Settled);

    /// <summary>Completes when startup reconciliation has finished and acquisitions are admitted.</summary>
    internal Task StartupReconciled => _reconciled.Task;
    private readonly CancellationTokenSource _closing = new();
    private int _waiters;
    private int _signInPods;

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
        var status = row is null
            ? new OwnerRuntimeStatus(OwnerRuntimeStates.Stopped, null, null, null, false)
            : new OwnerRuntimeStatus(row.State, row.Generation, row.LastActivityAt, row.ReasonCode, row.State == OwnerRuntimeStates.Quarantined);
        // A Pod an earlier server left, which no row claims, is this owner's until it is proved gone.
        if (status.State == OwnerRuntimeStates.Stopped && _unclaimed.TryGetValue(owner, out var unclaimed))
            return timeProvider.GetUtcNow() - unclaimed.Since > 2 * settings.TerminationGrace
                ? status with { State = OwnerRuntimeStates.Quarantined, ReasonCode = "unclaimed_pod", OperatorActionRequired = true }
                : status with { State = OwnerRuntimeStates.Draining, ReasonCode = "unclaimed_pod" };
        return status;
    }

    // Whether nothing a previous server left for this owner can still be running. Not reconciled yet is not known, so it is no.
    private bool NoUnclaimedPods(Guid owner) => _reconciled.Task.IsCompleted && !_unclaimed.ContainsKey(owner);

    /// <summary>
    /// Settles what startup found unclaimed for this owner: gone from the API by its exact identity, and its components refusing with their
    /// locks free, as for any generation (spec 13.5). With <paramref name="delete"/> the graceful exact delete is repeated first. True when
    /// nothing remains. Called at startup, then only under the owner's gate.
    /// </summary>
    private async Task<bool> SettleUnclaimedAsync(Guid owner, bool delete, CancellationToken cancellationToken)
    {
        if (!_unclaimed.TryGetValue(owner, out var unclaimed)) return true;
        var remaining = new List<OwnerPodObservation>();
        foreach (var pod in unclaimed.Pods)
        {
            if (await pods.GetPodAsync(pod.Name, cancellationToken) is { } still && still.Uid == pod.Uid)
            {
                if (delete) await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
                remaining.Add(pod);
            }
            else if (!await connector.BothComponentsGoneAsync(pod.Owner, pod.Generation, cancellationToken)) remaining.Add(pod);
            else files.RetireGeneration(pod.Owner, pod.Generation);
        }
        // Conditional on what was read, so a concurrent settlement's result is never overwritten with an older one.
        if (remaining.Count == 0) _unclaimed.TryRemove(KeyValuePair.Create(owner, unclaimed));
        else if (remaining.Count < unclaimed.Pods.Length) _unclaimed.TryUpdate(owner, unclaimed with { Pods = [.. remaining] }, unclaimed);
        return remaining.Count == 0;
    }

    private async Task RequireNoUnclaimedPodsAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (!await SettleUnclaimedAsync(entry.Owner, delete: false, cancellationToken))
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Quarantined,
                "This execution environment is waiting for a Pod an earlier server left to be confirmed stopped.");
    }

    public async Task WaitStartupRecoveredAsync(Guid owner, CancellationToken cancellationToken)
    {
        if (_reconciled.Task.IsCompleted && !_startupHeld.ContainsKey(owner)) return;
        using var deadline = new CancellationTokenSource(settings.StartupDeadline, timeProvider);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            if (!_reconciled.Task.IsCompleted)
            {
                // Before the pass: only an owner whose row names a generation can have anything left running.
                if (await store.GetAsync(owner, bounded.Token) is null or { State: OwnerRuntimeStates.Stopped }) return;
                await _reconciled.Task.WaitAsync(bounded.Token);
            }
            if (_startupHeld.TryGetValue(owner, out var held)) await held.Settled.Task.WaitAsync(bounded.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Quarantined,
                "This conversation's execution environment from before the server restarted is not yet confirmed stopped, so " +
                "nothing runs until it is. Try again shortly; if it persists, an Administrator has to end that Pod.");
        }
    }

    private async Task WaitForReconciliationAsync(CancellationToken cancellationToken)
    {
        try { await _reconciled.Task.WaitAsync(settings.StartupDeadline, timeProvider, cancellationToken); }
        catch (TimeoutException)
        {
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                "Execution environments are not available yet: the server has not finished reconciling them.");
        }
    }

    public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) =>
        AcquireAsync(owner, start: true, ahead: false, cancellationToken);

    public Task<OwnerRuntimeLease> AcquireIfRunningAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken) =>
        AcquireAsync(owner, start: false, ahead: false, cancellationToken);

    // On the server's lifetime: other work may have joined this start, so a run that is stopped must not cancel it.
    public async Task StartAheadAsync(Guid owner)
    {
        var entry = EntryFor(owner);
        // One at a time: each call a model writes asks for it, and every request more would take a place of the work that waits.
        if (entry.Connection is not null || Interlocked.Exchange(ref entry.StartingAhead, 1) != 0) return;
        try { await using var lease = await AcquireAsync(owner, start: true, ahead: true, _closing.Token); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(exception, "An execution environment was not started ahead of its work");
        }
        finally { Volatile.Write(ref entry.StartingAhead, 0); }
    }

    private async Task<OwnerRuntimeLease> AcquireAsync(Guid owner, bool start, bool ahead, CancellationToken cancellationToken)
    {
        await WaitForReconciliationAsync(cancellationToken);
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
                if (!await AccountDirectory.IsActiveAsync(ConnectionString, owner, deadline.Token))
                    throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.AccountInactive, "This account cannot start work.");
                await RequireNoUnclaimedPodsAsync(entry, deadline.Token);
                // Under the gate the idle drain also takes, so a lease taken here holds a Pod the drain has not begun to stop.
                var connection = entry.Connection
                    ?? (start ? await StartAsync(entry, ahead, deadline.Token) : throw OwnerRuntimeUnavailableException.NotRunning());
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
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw NotInTime(); }
        finally
        {
            Interlocked.Decrement(ref entry.Waiters);
            Interlocked.Decrement(ref _waiters);
        }
    }

    // This wait's own deadline, or a Kubernetes request's. Its caller cancelled nothing, and a run would end on a bare cancellation.
    private static OwnerRuntimeUnavailableException NotInTime() =>
        new(OwnerRuntimeUnavailableException.StartFailed, "The execution environment did not become available in time.");

    public async Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken)
    {
        var entry = EntryFor(owner);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            if (entry.SignIn is { } signIn)
            {
                RequestSignInStop(entry, signIn);
                await TryFinishSignInAsync(entry, signIn, delete: true, cancellationToken);
            }
            await SettleUnclaimedAsync(owner, delete: true, cancellationToken);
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
        var status = await GetStatusAsync(owner, cancellationToken);
        // Stopped is what purge waits for, and a sign-in Pod still has the native home mounted. Before startup has listed every Pod, one an
        // earlier server left may exist unseen.
        if (status.State != OwnerRuntimeStates.Stopped) return status;
        if (entry.SignIn is not null) return status with { State = OwnerRuntimeStates.Draining, ReasonCode = "sign_in_stopping" };
        return _reconciled.Task.IsCompleted ? status : status with { State = OwnerRuntimeStates.Draining, ReasonCode = "reconciling" };
    }

    // Under the gate every start takes, so a start cannot begin while the home goes. Purge has already made the account inactive.
    public async Task RetireNativeStateAsync(Guid owner, CancellationToken cancellationToken)
    {
        var entry = EntryFor(owner);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            var row = await store.GetAsync(owner, cancellationToken);
            if (entry.Connection is not null || entry.SignIn is not null || !NoUnclaimedPods(owner) || row is not null && row.State != OwnerRuntimeStates.Stopped)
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
            return entry.Connection is not null || entry.SignIn is not null || !NoUnclaimedPods(owner) || row is not null && row.State != OwnerRuntimeStates.Stopped
                ? 0 : files.SweepNativeSessions(owner, timeProvider.GetUtcNow());
        }
        finally { entry.Gate.Release(); }
    }

    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    // ---- Claude sign-in. The fence spans Pods in three layers, each covering what the one before cannot: this server refuses Claude work
    // while a sign-in is pending; a running worker's exclusive lease proves its turns ended before the durable mark goes in the shared home;
    // and every worker reads that mark at each admission, whichever Pod it is in and whatever this process remembers.

    public INativeWorkerClient? TryRunningClaudeSignIn(Guid owner) =>
        _entries.TryGetValue(owner, out var entry) && entry.SignIn is { Stopping: false } signIn ? signIn.Worker : null;

    public bool IsClaudeSignInPending(Guid owner) =>
        _entries.TryGetValue(owner, out var entry) && entry.SignIn is { Settled: false };

    public async Task<Guid> StartClaudeSignInAsync(Guid owner, Func<INativeWorkerClient, CancellationToken, Task> start, CancellationToken cancellationToken)
    {
        await WaitForReconciliationAsync(cancellationToken);
        var entry = EntryFor(owner);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(settings.StartupDeadline + settings.TerminationGrace);
        SignInPod signIn;
        INativeWorkerClient? running;
        try { (signIn, running) = await ReserveSignInAsync(entry, deadline.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw NotInTime(); }
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, signIn.Starting.Token);
        var token = starting.Token;
        NativeAuthScope? fenced = null;
        var launching = false;
        try
        {
            if (running is not null)
            {
                // Pinned through the wait, so the Pod whose turns this waits for cannot be idle-stopped from under it.
                try { fenced = await running.FenceExternalSignInAsync(new(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid()), token); }
                finally { Interlocked.Decrement(ref entry.Leases); }
            }
            files.PrepareNativeHome(owner);
            // The same step as an owner Pod's start, so whatever it establishes about the network boundary holds here too.
            var allowlist = await AccountDirectory.NetworkAllowlistAsync(ConnectionString, owner, token);
            await pods.ApplyNetworkAllowlistAsync(owner, allowlist, token);
            entry.AppliedAllowlist = AllowlistKey(allowlist);
            files.PrepareSignIn(owner, signIn.Id);
            var uid = await pods.CreateSignInPodAsync(owner, signIn.Id, token);
            await WaitForRunningAsync(signIn.PodName, timeProvider.GetUtcNow() + settings.StartupDeadline, token);
            var worker = await connector.ConnectSignInAsync(owner, signIn.Id, uid, token);
            signIn.Worker = worker;
            launching = true;
            await start(worker, token);
            signIn.LoginStarted = true;
            signIn.StartDone = true;
            return signIn.Id;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Nothing launched, so nothing changed: the owner's account must not read as a sign-in that went wrong.
            if (!launching && fenced is { Unresolved: false, Generation: { } generation } && entry.Connection?.Native is { } owning)
                try { await owning.ReleaseExternalSignInFenceAsync(new(ProviderTypes.ClaudeCode, OperationId: Guid.NewGuid(), AuthGeneration: generation), CancellationToken.None); }
                catch (Exception failure) when (failure is ProviderUnavailableException or HttpRequestException or IOException or OperationCanceledException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Could not lift the sign-in fence of generation {Generation}; the account needs a sign-in.", generation);
                }
            signIn.StartDone = true;
            RequestSignInStop(entry, signIn);
            if (exception is OwnerRuntimeUnavailableException or ProviderAuthenticationCapacityException or ProviderUnavailableException
                or ProviderProtocolException or UnsupportedProviderCapabilityException
                || exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Sign-in Pod start failed for {SignIn}", signIn.Id);
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "The sign-in environment did not start.");
        }
    }

    // Under the gate, like a start: the account check, the running worker and any writer of an earlier generation are all read together.
    private async Task<(SignInPod SignIn, INativeWorkerClient? Running)> ReserveSignInAsync(Entry entry, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? stopping = null;
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                if (!await AccountDirectory.IsActiveAsync(ConnectionString, entry.Owner, cancellationToken))
                    throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.AccountInactive, "This account cannot start work.");
                await RequireNoUnclaimedPodsAsync(entry, cancellationToken);
                if (entry.SignIn is { } current)
                {
                    if (!current.Stopping) throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Capacity, "A sign-in is already in progress for this account.");
                    stopping = current.Gone.Task;
                }
                else
                {
                    if (entry.Connection is null) await SettlePreviousGenerationAsync(entry, cancellationToken);
                    if (Interlocked.Increment(ref _signInPods) > settings.MaximumSignInPods)
                    {
                        Interlocked.Decrement(ref _signInPods);
                        throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Capacity, "Too many sign-ins are in progress. Try again in a few minutes.");
                    }
                    var id = Guid.NewGuid();
                    var signIn = new SignInPod(id, OwnerRuntimeSettings.SignInPodName(entry.Owner, id),
                        timeProvider.GetUtcNow() + settings.StartupDeadline + OwnerRuntimeSettings.SignInLifetime + settings.TerminationGrace);
                    entry.SignIn = signIn;
                    var running = entry.Connection?.Native;
                    if (running is not null) Interlocked.Increment(ref entry.Leases);
                    return (signIn, running);
                }
            }
            finally { entry.Gate.Release(); }
            // The previous one was told to stop, and a retry right after a cancel should not be refused for it.
            await stopping.WaitAsync(cancellationToken);
        }
    }

    public async Task EndClaudeSignInAsync(Guid owner, Guid signIn, CancellationToken cancellationToken)
    {
        if (!_entries.TryGetValue(owner, out var entry) || entry.SignIn is not { } current || current.Id != signIn) return;
        await TryMarkSignInSettledAsync(current, cancellationToken);
        RequestSignInStop(entry, current);
    }

    private async Task TryMarkSignInSettledAsync(SignInPod signIn, CancellationToken cancellationToken)
    {
        if (signIn.Worker is not { } worker) return;
        try
        {
            var state = await worker.GetStateAsync(cancellationToken);
            if (state is { PendingLogins: 0, CredentialWriters: 0, Quarantined: false }) signIn.Settled = true;
        }
        catch (Exception exception) when (exception is ProviderUnavailableException or HttpRequestException or IOException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Unknown is not settled: the fence holds until the Pod's end is proved.
            if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation(exception, "Could not read sign-in {SignIn}'s state", signIn.Id);
        }
    }

    private void RequestSignInStop(Entry entry, SignInPod signIn)
    {
        signIn.Stopping = true;
        signIn.Starting.Cancel();
        if (Interlocked.Exchange(ref signIn.Watching, 1) == 0) _ = WatchSignInStopAsync(entry, signIn);
    }

    // Prompt, so a new attempt or a purge is not left waiting for the next pass, which remains what finishes anything this gives up on.
    private async Task WatchSignInStopAsync(Entry entry, SignInPod signIn)
    {
        await Task.Yield();
        var giveUp = timeProvider.GetUtcNow() + 2 * settings.TerminationGrace;
        try
        {
            // One graceful delete, once its starter has returned and so no create can still arrive; after that only its end is watched for.
            // A pass repeats the delete if this one did not take.
            var deleted = false;
            for (var attempt = 0; ; attempt++)
            {
                var startDone = signIn.StartDone;
                if (await TryFinishSignInAsync(entry, signIn, delete: !deleted, _closing.Token) || timeProvider.GetUtcNow() >= giveUp) break;
                deleted |= startDone;
                await Task.Delay(PollDelay(attempt), timeProvider, _closing.Token);
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Stopping sign-in {SignIn} failed; the next pass retries it.", signIn.Id);
        }
    }

    // Same proof as a generation's: gone from the API by its exact identity, and its socket refusing, since a force-delete also empties the API.
    private async Task<bool> TryFinishSignInAsync(Entry entry, SignInPod signIn, bool delete, CancellationToken cancellationToken)
    {
        if (!signIn.StartDone) return false;
        if (await pods.GetPodAsync(signIn.PodName, cancellationToken) is { } pod)
        {
            if (!delete) return false;
            await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
            if (await pods.GetPodAsync(signIn.PodName, cancellationToken) is not null) return false;
        }
        if (!await connector.BothComponentsGoneAsync(entry.Owner, signIn.Id, cancellationToken)) return false;
        files.RetireGeneration(entry.Owner, signIn.Id);
        (signIn.Worker as IDisposable)?.Dispose();
        if (Interlocked.CompareExchange(ref entry.SignIn, null, signIn) == signIn) Interlocked.Decrement(ref _signInPods);
        signIn.Gone.TrySetResult();
        return true;
    }

    // Expiry, a Pod that died, and a sign-in that settled with nobody watching: it ended, so the Pod goes.
    private async Task ReviewSignInAsync(Entry entry, SignInPod signIn, CancellationToken cancellationToken)
    {
        if (!signIn.StartDone)
        {
            if (timeProvider.GetUtcNow() >= signIn.ExpiresAt) signIn.Starting.Cancel();
            return;
        }
        if (signIn.Stopping)
        {
            await TryFinishSignInAsync(entry, signIn, delete: true, cancellationToken);
            return;
        }
        var pod = await pods.GetPodAsync(signIn.PodName, cancellationToken);
        if (timeProvider.GetUtcNow() >= signIn.ExpiresAt || pod is null || pod.Terminated)
        {
            RequestSignInStop(entry, signIn);
            return;
        }
        if (!signIn.LoginStarted) return;
        await TryMarkSignInSettledAsync(signIn, cancellationToken);
        if (signIn.Settled) RequestSignInStop(entry, signIn);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _closing.CancelAsync();
        await base.StopAsync(cancellationToken);
    }

    // Draining finishes first; a request during drain waits for the next generation, never the closing one. What is left blocks: it may still be writing.
    private async Task SettlePreviousGenerationAsync(Entry entry, CancellationToken cancellationToken)
    {
        var owner = entry.Owner;
        var existing = await store.GetAsync(owner, cancellationToken);
        if (existing is not null && existing.State != OwnerRuntimeStates.Stopped)
        {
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
    }

    private async Task<OwnerRuntimeConnection> StartAsync(Entry entry, bool ahead, CancellationToken cancellationToken)
    {
        var owner = entry.Owner;
        try { await SettlePreviousGenerationAsync(entry, cancellationToken); }
        catch (OwnerRuntimeUnavailableException) when (!ahead && entry.AheadFailure is not null)
        {
            // What blocks is a start ahead that failed. Its work is told why and that another try can help, as if the start had been its own.
            var untold = entry.AheadFailure;
            entry.AheadFailure = null;
            throw untold;
        }
        entry.AheadFailure = null;
        files.PrepareOwner(owner);
        var allowlist = await AccountDirectory.NetworkAllowlistAsync(ConnectionString, owner, cancellationToken);
        var generation = Guid.NewGuid();
        var podName = OwnerRuntimeSettings.PodName(owner, generation);
        var deadline = timeProvider.GetUtcNow() + settings.StartupDeadline;
        if (await store.ElectStartAsync(owner, generation, podName, settings.MaximumActivePods - (ahead ? 1 : 0), deadline, cancellationToken) is null)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Capacity,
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
            var failure = cancelled ? NotInTime() : exception as OwnerRuntimeUnavailableException ?? new OwnerRuntimeUnavailableException(
                OwnerRuntimeUnavailableException.StartFailed, "The execution environment did not start.");
            if (ahead) entry.AheadFailure = failure;
            if (cancelled) throw;
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Owner runtime start failed for generation {Generation}", generation);
            throw failure;
        }
    }

    private static string AllowlistKey(IReadOnlyList<string> ranges) => string.Join(',', ranges);

    private async Task WaitForRunningAsync(string podName, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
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
            await Task.Delay(PollDelay(attempt), timeProvider, cancellationToken);
        }
    }

    // Under the owner's gate, so the drain's end is settled as soon as it is proved instead of at the next pass, up to 30 s later. A pass
    // still repeats the delete and quarantines an overdue one.
    private async Task WaitForSettledAsync(Entry entry, OwnerRuntimeRow row, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var current = await store.GetAsync(entry.Owner, cancellationToken);
            if (current is not { State: OwnerRuntimeStates.Draining, Generation: { } generation, PodName: { } podName } || generation != row.Generation) return;
            try
            {
                if ((await pods.GetPodAsync(podName, cancellationToken))?.Uid != current.PodUid
                    && await connector.BothComponentsGoneAsync(entry.Owner, generation, cancellationToken))
                {
                    await SettleStoppedAsync(entry.Owner, generation);
                    return;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not check draining generation {Generation}; trying again.", generation);
            }
            await Task.Delay(PollDelay(attempt), timeProvider, cancellationToken);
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
                await SettleStoppedAsync(row.OwnerUserId, generation);
                return await store.GetAsync(row.OwnerUserId, cancellationToken);
            }
            await store.TransitionAsync(row.OwnerUserId, generation, row.State, OwnerRuntimeStates.Quarantined, null, "termination_unproved", null, cancellationToken);
            return await store.GetAsync(row.OwnerUserId, cancellationToken);
        }
        // Terminated containers still leave the API object, and only its delete lets the next request settle it.
        await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
        return await store.GetAsync(row.OwnerUserId, cancellationToken);
    }

    // On the server's lifetime, not its caller's: a cancelled run that waited for this end would leave the generation's jobs unsettled once
    // no live row names it, and then only the owner's next generation settles them.
    private async Task SettleStoppedAsync(Guid owner, Guid generation)
    {
        if (!await store.MarkStoppedAsync(owner, generation, _closing.Token)) return;
        ReleaseStartupHold(owner, generation);
        // Stopped is proved and recorded; a leaf left behind is the next pass's sweep (RemoveStaleControlLeavesAsync).
        try { files.RetireGeneration(owner, generation); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not remove the control files of stopped generation {Generation}", generation);
        }
        foreach (var recovery in recoveries)
        {
            // The owner is already stopped. A failure here leaves rows for the next generation's recovery, never a stuck owner.
            try { await recovery.OnGenerationStoppedAsync(owner, generation, _closing.Token); }
            catch (Exception exception) when (exception is not OperationCanceledException || !_closing.IsCancellationRequested)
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
        // A Pod no row claims may be its owner's about to be started, and one owner never has two, so that owner admits nothing until it is
        // proved gone; nobody else waits for it. A sign-in Pod is always unclaimed here: no row is ever written for one, and this server cannot
        // follow its sign-in up. Its mark stays in the home, so that account reads as needing a sign-in.
        foreach (var owner in actual.Where(pod => !known.ContainsKey(pod.Name)).GroupBy(pod => pod.Owner))
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Deleting {Count} Pods of owner {Owner}: no durable generation claims them.", owner.Count(), owner.Key);
            _unclaimed[owner.Key] = new([.. owner], timeProvider.GetUtcNow());
            try { await SettleUnclaimedAsync(owner.Key, delete: true, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not settle owner {Owner}'s unclaimed Pods yet; that owner waits.", owner.Key);
            }
        }
        // Nothing can start before this pass ends, so every leaf no live row or unclaimed Pod names is one no process can still hold.
        foreach (var owner in files.ControlLeafOwners())
            files.RemoveStaleControlLeaves(owner, LiveGenerations(owner, rows.FirstOrDefault(row => row.OwnerUserId == owner)));
        foreach (var row in rows)
        {
            if (row.State is OwnerRuntimeStates.Ready && row.Generation is { } generation && row.PodUid is { } uid)
            {
                var pod = actual.FirstOrDefault(candidate => candidate.Name == row.PodName && candidate.Uid == uid);
                if (pod is { AllRunning: true })
                {
                    OwnerRuntimeConnection? connection = null;
                    // Every owner waits for this pass, so one Pod that does not answer (frozen, or a recovery join that keeps
                    // reporting live owners) is given up on, as a start would be, instead of holding everyone back.
                    using var deadline = new CancellationTokenSource(settings.StartupDeadline, timeProvider);
                    using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                    try
                    {
                        var entry = EntryFor(row.OwnerUserId);
                        if (entry.Connection is not null && entry.Generation == generation) continue; // A retried pass.
                        connection = await connector.ConnectAsync(row.OwnerUserId, generation, uid, reconnect.Token);
                        foreach (var recovery in recoveries)
                            await recovery.OnGenerationReadyAsync(row.OwnerUserId, generation, connection.Execution, reconnect.Token);
                        // This server lost every sign-in's session binding, so none can be followed up. Pending ones would only pin the Pod.
                        await connection.Native.AbandonLoginsAsync(reconnect.Token);
                        entry.Generation = generation;
                        entry.PodUid = uid;
                        entry.Connection = connection;
                        Volatile.Write(ref entry.LastActivityTicks, timeProvider.GetUtcNow().UtcTicks);
                        continue;
                    }
                    catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (connection is not null) await connection.DisposeAsync();
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not reconnect to generation {Generation}", generation);
                    }
                }
                await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Unavailable, null, "reconnect_failed", null, cancellationToken);
                HoldUntilStopped(row.OwnerUserId, generation);
            }
            else if (row.State == OwnerRuntimeStates.Starting && row.Generation is { } starting)
            {
                await store.TransitionAsync(row.OwnerUserId, starting, OwnerRuntimeStates.Starting, OwnerRuntimeStates.Unavailable, null, "server_restarted", null, cancellationToken);
                HoldUntilStopped(row.OwnerUserId, starting);
            }
            else if (row is
            {
                State: OwnerRuntimeStates.Draining or OwnerRuntimeStates.Unavailable or OwnerRuntimeStates.Quarantined,
                Generation: { } retiring
            })
                HoldUntilStopped(row.OwnerUserId, retiring);
        }
        await ReconcileOnceAsync(cancellationToken);
        _reconciled.TrySetResult();
    }

    private void HoldUntilStopped(Guid owner, Guid generation) =>
        _startupHeld[owner] = new(generation, new(TaskCreationOptions.RunContinuationsAsynchronously));

    private void ReleaseStartupHold(Guid owner, Guid generation)
    {
        if (_startupHeld.TryGetValue(owner, out var held) && held.Generation == generation
            && _startupHeld.TryRemove(new(owner, held))) held.Settled.TrySetResult();
    }

    // The generations whose control leaves something may still use: the owner's live row, an unclaimed Pod not yet proved gone, and a sign-in.
    private HashSet<Guid> LiveGenerations(Guid owner, OwnerRuntimeRow? row)
    {
        var live = new HashSet<Guid>();
        if (row is { State: not OwnerRuntimeStates.Stopped, Generation: { } generation }) live.Add(generation);
        if (_unclaimed.TryGetValue(owner, out var unclaimed)) live.UnionWith(unclaimed.Pods.Select(pod => pod.Generation));
        if (_entries.TryGetValue(owner, out var entry) && entry.SignIn is { } signIn) live.Add(signIn.Id);
        return live;
    }

    // A stopped generation whose leaf could not be removed then. Read again under the owner's gate, which every start and sign-in reservation
    // takes before it creates a leaf, so a leaf that appears meanwhile is never mistaken for a stale one.
    private async Task RemoveStaleControlLeavesAsync(IReadOnlyList<OwnerRuntimeRow> rows, CancellationToken cancellationToken)
    {
        foreach (var owner in files.ControlLeafOwners())
        {
            var listed = LiveGenerations(owner, rows.FirstOrDefault(row => row.OwnerUserId == owner));
            if (files.ControlLeafGenerations(owner).All(listed.Contains)) continue;
            var entry = EntryFor(owner);
            if (!await entry.Gate.WaitAsync(0, cancellationToken)) continue;
            try { files.RemoveStaleControlLeaves(owner, LiveGenerations(owner, await store.GetAsync(owner, cancellationToken))); }
            finally { entry.Gate.Release(); }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        // Capture holds before the database read so its absence proof cannot be applied to a newer hold.
        var foregroundHolds = settlement?.GenerationsAwaitingTermination() ?? [];
        var rows = await store.ListLiveAsync(cancellationToken);
        // A held generation no live row names any more was proved stopped (only MarkStoppedAsync clears a generation, and a
        // new one starts only from stopped), also when SettleStoppedAsync did not observe its own write (committed, then
        // cancelled or disconnected; or recorded by another path): without this its owner's tools would wait out the start
        // deadline and be refused until the next restart.
        foreach (var (owner, held) in _startupHeld)
            if (!rows.Any(row => row.OwnerUserId == owner && row.Generation == held.Generation))
                ReleaseStartupHold(owner, held.Generation);
        if (settlement is not null)
        {
            foreach (var (owner, generation) in foregroundHolds)
            {
                if (rows.Any(row => row.OwnerUserId == owner && row.Generation == generation)) continue;
                try { await settlement.ReleaseAfterGenerationEndedAsync(owner, generation); }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Settling foreground holds of proved-stopped generation {Generation} failed.", generation);
                }
            }
        }
        foreach (var row in rows)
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
        foreach (var entry in _entries.Values)
        {
            if (entry.SignIn is not { } signIn) continue;
            try { await ReviewSignInAsync(entry, signIn, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Reviewing sign-in {SignIn} failed; retrying next pass.", signIn.Id);
            }
        }
        foreach (var owner in _unclaimed.Keys)
        {
            var entry = EntryFor(owner);
            if (!await entry.Gate.WaitAsync(0, cancellationToken)) continue;
            try { await SettleUnclaimedAsync(owner, delete: true, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Settling owner {Owner}'s unclaimed Pods failed; retrying next pass.", owner);
            }
            finally { entry.Gate.Release(); }
        }
        try { await RemoveStaleControlLeavesAsync(rows, cancellationToken); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Removing stale control leaves failed; retrying next pass.");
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
        // A failed foreground close already fences the conversation. Ordinary pending cleanup keeps
        // observing its live owner and never enters this branch. With no in-generation proof left,
        // gracefully retire exactly this generation, even if its other leases would pin idle stop.
        if (settlement?.HasGenerationQuarantine(row.OwnerUserId, generation) == true)
        {
            if (!await entry.Gate.WaitAsync(0, cancellationToken)) return;
            try
            {
                if (settlement.HasGenerationQuarantine(row.OwnerUserId, generation))
                    await BeginReadyDrainAsync(row, generation, entry, "foreground_cleanup", cancellationToken);
            }
            finally { entry.Gate.Release(); }
            return;
        }
        var pod = await pods.GetPodAsync(row.PodName!, cancellationToken);
        if (pod is null || pod.Uid != row.PodUid || !pod.AllRunning)
        {
            // Failure of one container does not prove its sibling or external effects ended.
            await DropConnectionAsync(entry, generation);
            await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Unavailable, null, "component_failed", null, cancellationToken);
            return;
        }
        await ReconcileAllowlistAsync(entry, cancellationToken);
        // A full execution registry refuses every new command until its generation ends, and frees no room by itself. The
        // Pod can then only be replaced, also under leases and live work, which would otherwise pin it for good.
        if (await TrackingExhaustedAsync(entry, generation, cancellationToken))
        {
            if (!await entry.Gate.WaitAsync(0, cancellationToken)) return;
            try { await BeginReadyDrainAsync(row, generation, entry, "tracking_exhausted", cancellationToken); }
            finally { entry.Gate.Release(); }
            return;
        }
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
            await BeginReadyDrainAsync(row, generation, entry, null, cancellationToken);
        }
        finally { entry.Gate.Release(); }
    }

    // False too when the Pod does not answer: activity and idle stop do not depend on this, and the next pass asks again.
    private async Task<bool> TrackingExhaustedAsync(Entry entry, Guid generation, CancellationToken cancellationToken)
    {
        if (entry.Connection is not { } connection) return false;
        try
        {
            return await connection.Execution.GetFileExecutionStateAsync(cancellationToken) is { } tracking
                && tracking.Retained >= tracking.Capacity;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Could not read the execution registry of generation {Generation}; trying again next pass.", generation);
            return false;
        }
    }

    // Called under the owner's admission gate. The conditional transition fences a stale review
    // before any connection is dropped or UID-bound Kubernetes delete is sent.
    private async Task BeginReadyDrainAsync(OwnerRuntimeRow row, Guid generation, Entry entry, string? reason,
        CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetUtcNow() + settings.TerminationGrace;
        if (!await store.TransitionAsync(row.OwnerUserId, generation, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Draining,
                null, reason, deadline, cancellationToken)) return;
        await DropConnectionAsync(entry, generation);
        await pods.DeletePodAsync(row.PodName!, row.PodUid!, cancellationToken);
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
                await SettleStoppedAsync(row.OwnerUserId, generation);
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
        if (pod is not null && (row.PodUid is null || pod.Uid == row.PodUid))
        {
            // Graceful and exact, so safe to repeat; a quarantined Pod is otherwise stuck if its one delete never took.
            await pods.DeletePodAsync(pod.Name, pod.Uid, cancellationToken);
            return;
        }
        if (await connector.BothComponentsGoneAsync(row.OwnerUserId, generation, cancellationToken))
            await SettleStoppedAsync(row.OwnerUserId, generation);
    }

    private async Task DropConnectionAsync(Entry entry, Guid generation)
    {
        if (entry.Generation != generation) return;
        var connection = entry.Connection;
        entry.Connection = null;
        if (connection is not null) await connection.DisposeAsync();
    }
}
