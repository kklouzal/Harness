namespace Harness.Server.Tests;

/// <summary>
/// An owner Pod's execution registry with real commands in this process, up to the HTTP boundary: what the server sees of a
/// foreground command that can move to the background.
/// </summary>
internal sealed class MovableExecRuntime(Func<ExecRootDescriptor, string> workingDirectory) : NoopExecRuntimeBase, IExecRuntime, IAsyncDisposable
{
    internal TrackedFileExecutionRegistry Files { get; } = new(Guid.NewGuid());
    /// <summary>A Pod of the release before the move existed.</summary>
    internal bool EarlierRelease { get; init; }
    /// <summary>Runs once the Pod has answered a move and before the server has its answer; a failure loses that answer.</summary>
    internal Func<ExecFileMoveResult, Task>? AfterMove { get; set; }
    /// <summary>What opens connections to SSH hosts for this Pod.</summary>
    internal IExecRuntime? Relay { get; set; }
    public Task<(Stream? Stream, TcpRelay.Failure? Failure)> OpenTcpRelayAsync(string host, int port, TimeSpan connectTimeout, CancellationToken cancellationToken) =>
        Relay!.OpenTcpRelayAsync(host, port, connectTimeout, cancellationToken);
    internal int Moves => Volatile.Read(ref _moves);
    private int _moves;

    public ExecFileFence FileExecutionFence => Files.State().Fence;
    public override Task<ExecLiveWork> GetLiveWorkAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ExecLiveWork(Files.State().Occupied, 0, 0));
    public Task<ExecFileControlResult> RecoverFileExecutionsAsync(CancellationToken token) => Files.ResetAsync(FileExecutionFence, token);
    public Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token) =>
        Files.CancelAndJoinAsync(fence, id, token);

    public Task<ExecFileResult> ExecuteBackgroundAsync(ExecRootDescriptor root, Guid id, ExecFileFence fence, string command, string stdoutPath, string stderrPath,
        TimeSpan? timeout, CancellationToken token) =>
        Files.DispatchAsync(fence, id, (owner, lifetime) => ExecFileExecution.ExecuteAsync(command, workingDirectory(root), stdoutPath, stderrPath, timeout,
            lifetime, false, owner), CancellationToken.None).WaitAsync(token);

    public async Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
        ForegroundRequest request, int maximumOutputBytes)
    {
        request.StartDeadline(ExecRuntimeClient.ReplyBudget(timeout));
        ExecFileResult receipt;
        ExecTool.ExecResult? result;
        // An HTTP request that is cancelled does not wait for the command to end.
        try { (receipt, result) = await HostAsync().WaitAsync(request.Token); }
        catch (OperationCanceledException) when (request.OwnerStopped is { } stopped) { throw new OperationCanceledException(stopped); }
        return result! with
        {
            Status = receipt.Status,
            ExitCode = receipt.ExitCode,
            Error = receipt.Error,
            ProcessSettlementConfirmed = receipt.ProcessSettlementConfirmed,
            Fence = receipt.Fence,
            ExecutionId = receipt.ExecutionId
        };

        async Task<(ExecFileResult, ExecTool.ExecResult?)> HostAsync()
        {
            using var movable = EarlierRelease ? null : new MovableExecution();
            return await RunAsync(Files, new(root.AgentId, runId), executionId, command, workingDirectory(root), timeout, movable, request.Token);
        }
    }

    /// <summary>One foreground command the way the Pod's host runs it.</summary>
    internal static async Task<(ExecFileResult Receipt, ExecTool.ExecResult? Result)> RunAsync(TrackedFileExecutionRegistry files,
        ForegroundExecutionScope scope, Guid executionId, string command, string directory, TimeSpan timeout, MovableExecution? movable,
        CancellationToken caller = default)
    {
        ExecTool.ExecResult? foreground = null;
        var receipt = await files.DispatchAsync(files.State().Fence, executionId, async (owner, token) =>
        {
            foreground = await ExecTool.ExecuteAsync(command, directory, timeout, token, executionId, processOwner: owner, movable: movable);
            return new ExecFileResult(foreground.Status, foreground.ExitCode, foreground.Error, foreground.StdoutByteCount, foreground.StderrByteCount);
        }, CancellationToken.None, scope, caller, movable: movable);
        return (receipt, foreground);
    }

    public async Task<ExecFileMoveResult?> MoveToBackgroundAsync(ExecFileMoveRequest move, CancellationToken token)
    {
        Interlocked.Increment(ref _moves);
        if (EarlierRelease) return null;
        var result = await Files.MoveToBackgroundAsync(move, token);
        if (AfterMove is { } after) await after(result);
        return result;
    }

    Task IExecRuntime.CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        Files.CloseForegroundScopeAsync(agentId, runId, cancellationToken);
    Task<IReadOnlyList<InteractiveSessionSummary>> IExecRuntime.ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);

    public ValueTask DisposeAsync() => Files.DisposeAsync();
}
