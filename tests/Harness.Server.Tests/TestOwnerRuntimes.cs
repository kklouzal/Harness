namespace Harness.Server.Tests;

/// <summary>
/// One runtime standing in for every owner's Pod, recording what acquired it. Status is Stopped unless a test
/// sets it. With no runtime, acquisition fails the way a deployment without owner Pods does.
/// </summary>
internal sealed class TestOwnerRuntimes(IExecRuntime? runtime = null, IReadOnlyCollection<Guid>? runningOwners = null, INativeWorkerClient? native = null) : IOwnerRuntimes, IOwnerNativeStateRetirement
{
    private readonly INativeWorkerClient _native = native ?? new UnusedNativeWorker();
    /// <summary>The runtime standing in, for tests that inspect or script it.</summary>
    internal IExecRuntime? Runtime => runtime;
    internal Guid Generation { get; } = Guid.NewGuid();
    internal OwnerRuntimeStatus Status { get; set; } = new(OwnerRuntimeStates.Stopped, null, null, null, false);
    /// <summary>Every acquisition: what would have started a Pod in production.</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<(Guid Owner, OwnerRuntimePurpose Purpose)> Acquired { get; } = new();
    internal int LiveLeases => Volatile.Read(ref _leases);
    internal Action? AfterRelease { get; set; }
    internal Action? AfterAcquire { get; set; }
    /// <summary>What an acquisition fails with, as when the Kubernetes API cannot be reached.</summary>
    internal Exception? AcquireFailure { get; set; }
    private int _leases;
    /// <summary>Attempts, whether or not a runtime exists: what passive code must never make.</summary>
    internal int AcquireAttempts => Volatile.Read(ref _attempts);
    private int _attempts;

    public IReadOnlyCollection<Guid> RunningOwners => runningOwners ?? [];

    public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _attempts);
        if (AcquireFailure is { } failure) throw failure;
        if (runtime is null && native is null)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime, "This test has no execution environment.");
        Acquired.Enqueue((owner, purpose));
        Interlocked.Increment(ref _leases);
        AfterAcquire?.Invoke();
        return Task.FromResult(new OwnerRuntimeLease(owner, Generation, runtime!, _native, () =>
        {
            Interlocked.Decrement(ref _leases);
            AfterRelease?.Invoke();
        }));
    }

    internal int StartsAhead => Volatile.Read(ref _startsAhead);
    private int _startsAhead;
    public Task StartAheadAsync(Guid owner)
    {
        Interlocked.Increment(ref _startsAhead);
        return Task.CompletedTask;
    }

    /// <summary>The environment stopped: nothing is running, and an acquisition would have to start it.</summary>
    internal bool Stopped { get; set; }
    public IExecRuntime? TryRunning(Guid owner) => Stopped ? null : runtime;
    public INativeWorkerClient? TryRunningNative(Guid owner) => Stopped || runtime is null && native is null ? null : _native;
    public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) => Task.FromResult(Status);
    /// <summary>What a run waits for before it starts (the owner's startup recovery); a test holds it open or fails it.</summary>
    internal Task StartupRecovered { get; set; } = Task.CompletedTask;
    public Task WaitStartupRecoveredAsync(Guid owner, CancellationToken cancellationToken) => StartupRecovered.WaitAsync(cancellationToken);
    public void MarkActivity(Guid owner) { }

    /// <summary>Owners a test's lifecycle asked to stop, in order.</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<Guid> AccountStops { get; } = new();
    /// <summary>What a stop leaves: a test sets quarantined to keep termination unproved.</summary>
    internal OwnerRuntimeStatus StopResult { get; set; } = new(OwnerRuntimeStates.Stopped, null, null, null, false);
    /// <summary>Runs as a stop begins: a test makes the step fail, or holds something while it does.</summary>
    internal Func<Guid, Task>? BeforeStop { get; set; }
    public async Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken)
    {
        AccountStops.Enqueue(owner);
        if (BeforeStop is { } before) await before(owner);
        return StopResult;
    }

    /// <summary>What retiring does once termination is proved: a test gives it the real erase.</summary>
    internal Action<Guid>? OnNativeRetired { get; set; }
    public Task RetireNativeStateAsync(Guid owner, CancellationToken cancellationToken)
    {
        if (StopResult.State != OwnerRuntimeStates.Stopped)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Quarantined, "Not proved stopped.");
        OnNativeRetired?.Invoke(owner);
        return Task.CompletedTask;
    }
    public Task<int> SweepNativeSessionsAsync(Guid owner, CancellationToken cancellationToken) => Task.FromResult(0);
}

/// <summary>A managed workspace root as deployment provisioning leaves it.</summary>
internal static class TestWorkspaces
{
    /// <summary>For tests of one runtime's side of the boundary, where the owner is not the point.</summary>
    internal static readonly Guid Owner = Guid.Parse("5a4b3c2d-0000-4000-8000-000000000001");

    internal static WorkspaceSettings Create(string managedRoot)
    {
        Provision(managedRoot);
        return new WorkspaceSettings(Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedRoot)));
    }

    internal static void Provision(string managedRoot)
    {
        Directory.CreateDirectory(Path.Combine(managedRoot, WorkspaceSettings.UsersDirectory));
        // A root that provisioning already marked keeps its marker: there it is root's file, which the
        // unprivileged end-to-end tests (scripts/test-storage-helper) cannot rewrite.
        var marker = Path.Combine(managedRoot, WorkspaceSettings.BackingMarkerName);
        if (!File.Exists(marker)) File.WriteAllText(marker, "");
    }

    /// <summary>The worktree or agent path tests compute by hand, under an owner.</summary>
    internal static string OwnerPath(this WorkspaceSettings workspaces, Guid owner, params string[] segments) =>
        Path.Combine([workspaces.OwnerRoot(owner), .. segments]);
}

/// <summary>
/// Runs a test's foreground commands in this process, in the directory the test names. Production has no such
/// path (execution needs an owner's Pod); these tests are about what surrounds a command, not its sandbox.
/// </summary>
internal sealed class InProcessExecRuntime(Func<ExecRootDescriptor, string> workingDirectory) : IExecRuntime
{
    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) =>
        ExecTool.ExecuteAsync(command, workingDirectory(root), timeout, cancellationToken: cancellationToken, executionId: executionId);
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
