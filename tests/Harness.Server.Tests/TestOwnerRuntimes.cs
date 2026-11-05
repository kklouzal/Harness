namespace Harness.Server.Tests;

/// <summary>
/// One runtime standing in for every owner's Pod, recording what acquired it. Status is Stopped unless a test
/// sets it. With no runtime, acquisition fails the way a deployment without owner Pods does.
/// </summary>
internal sealed class TestOwnerRuntimes(IExecRuntime? runtime = null, IReadOnlyCollection<Guid>? runningOwners = null) : IOwnerRuntimes
{
    private readonly INativeWorkerClient _native = new NoLiveWork();
    /// <summary>The runtime standing in, for tests that inspect or script it.</summary>
    internal IExecRuntime? Runtime => runtime;
    internal Guid Generation { get; } = Guid.NewGuid();
    internal OwnerRuntimeStatus Status { get; set; } = new(OwnerRuntimeStates.Stopped, null, null, null, false);
    /// <summary>Every acquisition: what would have started a Pod in production.</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<(Guid Owner, OwnerRuntimePurpose Purpose)> Acquired { get; } = new();
    internal int LiveLeases => Volatile.Read(ref _leases);
    private int _leases;
    /// <summary>Attempts, whether or not a runtime exists: what passive code must never make.</summary>
    internal int AcquireAttempts => Volatile.Read(ref _attempts);
    private int _attempts;

    public IReadOnlyCollection<Guid> RunningOwners => runningOwners ?? [];

    public Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _attempts);
        if (runtime is null)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime, "This test has no execution environment.");
        Acquired.Enqueue((owner, purpose));
        Interlocked.Increment(ref _leases);
        return Task.FromResult(new OwnerRuntimeLease(owner, Generation, runtime, _native, () => Interlocked.Decrement(ref _leases)));
    }

    /// <summary>The environment stopped: nothing is running, and an acquisition would have to start it.</summary>
    internal bool Stopped { get; set; }
    public IExecRuntime? TryRunning(Guid owner) => Stopped ? null : runtime;
    public INativeWorkerClient? TryRunningNative(Guid owner) => runtime is null ? null : _native;
    public Task<OwnerRuntimeStatus> GetStatusAsync(Guid owner, CancellationToken cancellationToken) => Task.FromResult(Status);
    public void MarkActivity(Guid owner) { }

    /// <summary>Owners a test's lifecycle asked to stop, in order.</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<Guid> AccountStops { get; } = new();
    /// <summary>What a stop leaves: a test sets quarantined to keep termination unproved.</summary>
    internal OwnerRuntimeStatus StopResult { get; set; } = new(OwnerRuntimeStates.Stopped, null, null, null, false);
    public Task<OwnerRuntimeStatus> StopForAccountAsync(Guid owner, CancellationToken cancellationToken)
    {
        AccountStops.Enqueue(owner);
        return Task.FromResult(StopResult);
    }

    private sealed class NoLiveWork : INativeWorkerClient
    {
        public Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(new NativeWorkerState(0, 0, 0, false));
    }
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
        File.WriteAllText(Path.Combine(managedRoot, WorkspaceSettings.BackingMarkerName), "");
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
    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken) =>
        ExecTool.ExecuteAsync(command, workingDirectory(root), timeout, cancellationToken: cancellationToken, executionId: executionId);
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
