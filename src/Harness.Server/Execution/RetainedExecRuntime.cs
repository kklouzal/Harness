/// <summary>
/// A run's hold on its owner's execution environment (spec 13.3). Nothing happens until the run first needs
/// the runtime, so a run with no shell, PTY or browser work starts no Pod. From then on the lease is kept
/// across the gaps between tool calls, so its browser and PTY state outlive them, and is released once the
/// run's resources are closed. Waiting for a cold start spends none of a tool's own timeout: each timeout
/// starts when the call reaches the runtime.
/// </summary>
internal sealed class RetainedExecRuntime(IOwnerRuntimes owners, Guid owner, OwnerRuntimePurpose purpose, Guid? foregroundScopeId = null) : IExecRuntime, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private OwnerRuntimeLease? _lease;
    private Guid? _generation;

    /// <summary>The generation this run last used, also after the lease went: what a failed cleanup has to wait for.</summary>
    internal Guid? Generation => _generation;

    private async Task<IExecRuntime> RuntimeAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _lease) is { } held) return held.Runtime;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var lease = _lease ?? await owners.AcquireAsync(owner, purpose, cancellationToken);
            _generation = lease.Generation;
            Volatile.Write(ref _lease, lease);
            return lease.Runtime;
        }
        finally { _gate.Release(); }
    }

    public ExecFileFence? FileExecutionFence => Volatile.Read(ref _lease)?.Runtime.FileExecutionFence;

    public async Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
        Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) =>
        await (await RuntimeAsync(cancellationToken)).ExecuteAsync(root, foregroundScopeId ?? runId, command, timeout, executionId, cancellationToken,
            maximumOutputBytes);

    public async Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
        Guid executionId, ForegroundRequest request, int maximumOutputBytes) =>
        await (await RuntimeAsync(request.Token)).ExecuteAsync(root, foregroundScopeId ?? runId, command, timeout, executionId, request, maximumOutputBytes);

    // Only a command this run already started can move, so nothing here starts a Pod.
    public Task<ExecFileMoveResult?> MoveToBackgroundAsync(ExecFileMoveRequest move, CancellationToken token) =>
        Volatile.Read(ref _lease) is { } lease
            ? lease.Runtime.MoveToBackgroundAsync(foregroundScopeId is { } scope ? move with { RunId = scope } : move, token)
            : Task.FromResult<ExecFileMoveResult?>(new(move.Fence, move.ExecutionId, ExecFileMoveResult.NotRunning));

    public async Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit, CancellationToken cancellationToken) =>
        await (await RuntimeAsync(cancellationToken)).ExecuteInteractiveAsync(root, foregroundScopeId ?? runId, arguments, activeSessionLimit, cancellationToken);

    public async Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
        PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) =>
        await (await RuntimeAsync(cancellationToken)).ExecutePlaywrightAsync(agentId, foregroundScopeId ?? runId, conversationId, arguments, cancellationToken);

    public async Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
        CancellationToken cancellationToken) =>
        await (await RuntimeAsync(cancellationToken)).ReadInteractiveAsync(agentId, foregroundScopeId ?? runId, sessionId, offset, waitSeconds, cancellationToken);

    public async Task<(Stream? Stream, TcpRelay.Failure? Failure)> OpenTcpRelayAsync(string host, int port, TimeSpan connectTimeout,
        CancellationToken cancellationToken) =>
        await (await RuntimeAsync(cancellationToken)).OpenTcpRelayAsync(host, port, connectTimeout, cancellationToken);

    public async Task<IExecRuntime> ReadyAsync(CancellationToken cancellationToken) => await RuntimeAsync(cancellationToken);

    // A run that never reached the runtime owns nothing in it, so closing must not start a Pod to find that out.
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        Volatile.Read(ref _lease) is { } lease
            ? lease.Runtime.ListInteractiveSessionsAsync(agentId, foregroundScopeId ?? runId, cancellationToken)
            : Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);

    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        Volatile.Read(ref _lease) is { } lease
            ? lease.Runtime.CloseInteractiveSessionsAsync(agentId, foregroundScopeId ?? runId, cancellationToken)
            : Task.CompletedTask;

    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("A run closes only its own scope; a generation's recovery closes everything.");

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return Interlocked.Exchange(ref _lease, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
