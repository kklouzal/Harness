using Xunit;

namespace Harness.Server.Tests;

/// <summary>The execution environment's part of moving a running foreground command to the background, with real commands.</summary>
public sealed class MovableExecutionTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private const int Background = 3_600;
    private readonly string _workspace = Directory.CreateTempSubdirectory("harness-move-").FullName;
    private readonly TrackedFileExecutionRegistry _files = new(Guid.NewGuid());
    private readonly ForegroundExecutionScope _run = new(Guid.NewGuid(), Guid.NewGuid());
    private readonly Guid _conversation = Guid.NewGuid();
    private readonly Guid _id = Guid.NewGuid();

    public void Dispose()
    {
        _files.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Directory.Delete(_workspace, true);
    }

    private string InWorkspace(string name) => Path.Combine(_workspace, name);
    private string Log(string name) => InWorkspace(ExecJobStore.JobOutputPath(_conversation, _id, name));

    private async Task<(ExecFileResult Receipt, ExecTool.ExecResult? Result)> RunAsync(string command, double seconds = 60, TrackedFileExecutionRegistry? files = null)
    {
        using var movable = new MovableExecution();
        return await MovableExecRuntime.RunAsync(files ?? _files, _run, _id, command, _workspace, TimeSpan.FromSeconds(seconds), movable);
    }

    private Task<ExecFileMoveResult> MoveAsync(int seconds = Background, TrackedFileExecutionRegistry? files = null) =>
        (files ?? _files).MoveToBackgroundAsync(new((files ?? _files).State().Fence, _id, _run.AgentId, _run.RunId, _conversation, seconds), default).WaitAsync(Deadline);

    // Writes the file "started", runs what comes first, and goes on once the test writes "go".
    private const string UntilGo = "; touch started; while [ ! -e go ]; do sleep 0.02; done; ";
    private Task StartedAsync() => TestWait.UntilAsync(() => File.Exists(InWorkspace("started")));
    private void Go() => File.WriteAllText(InWorkspace("go"), "");

    [Fact]
    public async Task AMovedCommandLeavesItsRunAndOutlivesTheRunsEnd()
    {
        var running = RunAsync("echo $$ > pid; printf before" + UntilGo + "printf after; echo $$ >> pid");
        await StartedAsync();

        Assert.Equal(ExecFileMoveResult.Moved, (await MoveAsync()).Outcome);
        // Asked again, because the answer was lost: the same answer, and nothing else happens.
        Assert.Equal(ExecFileMoveResult.Moved, (await MoveAsync()).Outcome);
        Assert.Equal(0, await _files.CloseForegroundScopeAsync(_run.AgentId, _run.RunId, default).WaitAsync(Deadline));
        Assert.False(running.IsCompleted);
        Assert.Equal(1, _files.State().Occupied);

        Go();
        var (receipt, _) = await running.WaitAsync(Deadline);
        Assert.Equal(("succeeded", 0, true), (receipt.Status, receipt.ExitCode, receipt.ProcessSettlementConfirmed));
        Assert.Equal("beforeafter", await File.ReadAllTextAsync(Log("stdout.log")));
        Assert.Equal("", await File.ReadAllTextAsync(Log("stderr.log")));
        // One process from beginning to end.
        var processes = await File.ReadAllLinesAsync(InWorkspace("pid"));
        Assert.Equal(2, processes.Length);
        Assert.Equal(processes[0], processes[1]);
        // It stays the same answer after the end: its output is in the job's logs, whoever asks how late.
        Assert.Equal(ExecFileMoveResult.Moved, (await MoveAsync()).Outcome);
        Assert.Equal(0, _files.State().Occupied);
    }

    [Fact]
    public async Task TheCloseOfTheRunWinsWhenItComesFirst()
    {
        var running = RunAsync("trap '' TERM" + UntilGo);
        await StartedAsync();
        var closing = _files.CloseForegroundScopeAsync(_run.AgentId, _run.RunId, default);

        Assert.Equal(ExecFileMoveResult.NotRunning, (await MoveAsync()).Outcome);

        Assert.Equal(1, await closing.WaitAsync(Deadline));
        Assert.Equal("cancelled", (await running.WaitAsync(Deadline)).Receipt.Status);
        Assert.False(File.Exists(Log("stdout.log")));
    }

    // Whichever order the two take, either the run's close ended the command or the command goes on and the close left it alone.
    [Fact]
    public async Task ACloseAndAMoveAtTheSameMomentAgreeOnWhoOwnsTheCommand()
    {
        var moved = 0;
        for (var round = 0; round < 30; round++)
        {
            var (run, id) = (new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid());
            using var movable = new MovableExecution();
            var running = MovableExecRuntime.RunAsync(_files, run, id, $"touch started-{round}; while true; do sleep 0.05; done", _workspace,
                TimeSpan.FromMinutes(1), movable);
            await TestWait.UntilAsync(() => File.Exists(InWorkspace($"started-{round}")));
            using var together = new Barrier(2);
            var closing = Task.Run(() => { together.SignalAndWait(); return _files.CloseForegroundScopeAsync(run.AgentId, run.RunId, default); });
            var moving = Task.Run(() =>
            {
                together.SignalAndWait();
                return _files.MoveToBackgroundAsync(new(_files.State().Fence, id, run.AgentId, run.RunId, _conversation, Background), default);
            });
            var (closed, answer) = (await closing.WaitAsync(Deadline), await moving.WaitAsync(Deadline));

            if (answer.Outcome == ExecFileMoveResult.Moved)
            {
                moved++;
                Assert.Equal(0, closed);
                Assert.False(running.IsCompleted);
                Assert.True((await _files.CancelAndJoinAsync(_files.State().Fence, id, default).WaitAsync(Deadline)).SettlementConfirmed);
            }
            else Assert.Equal((ExecFileMoveResult.NotRunning, 1), (answer.Outcome, closed));
            Assert.Equal("cancelled", (await running.WaitAsync(Deadline)).Receipt.Status);
            Assert.Equal(0, _files.State().Occupied);
        }
        TestContext.Current.SendDiagnosticMessage($"{moved} of 30 rounds moved first.");
    }

    [Fact]
    public async Task AnEndAndAMoveAtTheSameMomentLeaveOneCompleteResult()
    {
        for (var round = 0; round < 30; round++)
        {
            var id = Guid.NewGuid();
            using var movable = new MovableExecution();
            var running = MovableExecRuntime.RunAsync(_files, _run, id, $"printf out-{round}; sleep 0.0{round % 5}; printf end", _workspace,
                TimeSpan.FromMinutes(1), movable);
            var answer = await _files.MoveToBackgroundAsync(new(_files.State().Fence, id, _run.AgentId, _run.RunId, _conversation, Background), default)
                .WaitAsync(Deadline);
            var (receipt, result) = await running.WaitAsync(Deadline);

            Assert.Equal(("succeeded", 0), (receipt.Status, receipt.ExitCode));
            var log = InWorkspace(ExecJobStore.JobOutputPath(_conversation, id, "stdout.log"));
            if (answer.Outcome == ExecFileMoveResult.Moved) Assert.Equal($"out-{round}end", await File.ReadAllTextAsync(log));
            else
            {
                Assert.Equal(ExecFileMoveResult.NotRunning, answer.Outcome);
                Assert.Equal($"out-{round}end", result!.Stdout);
                Assert.False(File.Exists(log));
            }
        }
    }

    [Theory]
    [InlineData(1_000, 1_000)] // Everything still in memory at the move.
    [InlineData(1_000, ExecTool.MaxOutputBytes * 2)] // The limit is passed after the move.
    [InlineData(ExecTool.MaxOutputBytes * 2, 1_000)] // The overflow file exists already and moves.
    [InlineData(ExecTool.MaxOutputBytes, 1)] // Exactly at the limit.
    [InlineData(0, 0)]
    public async Task TheLogsHoldTheWholeOutput(int before, int after)
    {
        var running = RunAsync($"head -c {before} /dev/zero | tr '\\0' a; printf warning >&2" + UntilGo + $"head -c {after} /dev/zero | tr '\\0' b; printf done >&2");
        await StartedAsync();
        await Task.Delay(100); // The rest of the first part may still be in the pipe.

        Assert.Equal(ExecFileMoveResult.Moved, (await MoveAsync()).Outcome);
        Assert.Equal(before, new FileInfo(Log("stdout.log")).Length);
        Go();
        var (receipt, result) = await running.WaitAsync(Deadline);

        Assert.Equal(new string('a', before) + new string('b', after), await File.ReadAllTextAsync(Log("stdout.log")));
        Assert.Equal("warningdone", await File.ReadAllTextAsync(Log("stderr.log")));
        Assert.Equal((before + after, 11), (receipt.StdoutBytes, receipt.StderrBytes));
        Assert.Null(result!.StdoutSpillError);
        // Nothing is left in, or named at, the place of a foreground command's output.
        var overflow = InWorkspace($".harness/exec-output/{_id:N}");
        Assert.True(!Directory.Exists(overflow) || Directory.GetFiles(overflow).Length == 0);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(ExecTool.MaxOutputBytes * 2)]
    public async Task WithoutAPlaceForTheLogsTheCommandStaysInTheForegroundWithAllItsOutput(int before)
    {
        Directory.CreateDirectory(InWorkspace(".harness"));
        await File.WriteAllTextAsync(InWorkspace(".harness/exec-jobs"), "in the way");
        var running = RunAsync($"head -c {before} /dev/zero | tr '\\0' a" + UntilGo + $"head -c {before} /dev/zero | tr '\\0' b");
        await StartedAsync();

        var answer = await MoveAsync();

        Assert.Equal(ExecFileMoveResult.Refused, answer.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(answer.Error));
        Go();
        var (receipt, result) = await running.WaitAsync(Deadline);
        Assert.Equal(("succeeded", 2L * before), (receipt.Status, receipt.StdoutBytes));
        var whole = new string('a', before) + new string('b', before);
        Assert.Equal(whole, before > ExecTool.MaxOutputBytes ? await File.ReadAllTextAsync(InWorkspace(result!.StdoutSpillPath!)) : result!.Stdout);
    }

    [Fact]
    public async Task TheLimitOfAMovedCommandIsTheJobsCountedFromItsStart()
    {
        var running = RunAsync(":" + UntilGo, seconds: 1.5);
        await StartedAsync();
        Assert.Equal(ExecFileMoveResult.Moved, (await MoveAsync()).Outcome);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(running.IsCompleted);
        Go();
        Assert.Equal("succeeded", (await running.WaitAsync(Deadline)).Receipt.Status);
    }

    [Fact]
    public async Task AMovedCommandEndsAtTheJobsLimit()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var running = RunAsync("printf partly" + UntilGo);
        await StartedAsync();
        Assert.Equal(ExecFileMoveResult.Moved, (await MoveAsync(seconds: 1)).Outcome);

        var (receipt, _) = await running.WaitAsync(Deadline);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15));
        Assert.Equal(("timed_out", ExecTool.BackgroundTimeoutMessage(TimeSpan.FromSeconds(1)), true), (receipt.Status, receipt.Error, receipt.ProcessSettlementConfirmed));
        Assert.Equal("partly", await File.ReadAllTextAsync(Log("stdout.log")));
    }

    [Fact]
    public async Task AFullBackgroundLaneRefusesTheMoveAndTheCommandGoesOn()
    {
        await using var files = new TrackedFileExecutionRegistry(Guid.NewGuid(), activeCapacity: 1);
        var release = new TaskCompletionSource();
        var occupying = files.DispatchAsync(files.State().Fence, Guid.NewGuid(), async (_, _) => { await release.Task; return new("succeeded", 0, null, 0, 0); }, default);
        var running = RunAsync("printf before" + UntilGo + "printf after", files: files);
        await StartedAsync();

        Assert.Equal(ExecFileMoveResult.Refused, (await MoveAsync(files: files)).Outcome);
        Go();
        Assert.Equal("beforeafter", (await running.WaitAsync(Deadline)).Result!.Stdout);

        release.SetResult();
        await occupying.WaitAsync(Deadline);
    }

    [Fact]
    public async Task OnlyItsOwnRunCanMoveACommand()
    {
        var running = RunAsync("printf x" + UntilGo);
        await StartedAsync();
        var fence = _files.State().Fence;
        Assert.Equal(ExecFileMoveResult.NotRunning,
            (await _files.MoveToBackgroundAsync(new(fence, _id, _run.AgentId, Guid.NewGuid(), _conversation, Background), default)).Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _files.MoveToBackgroundAsync(new(fence with { Generation = fence.Generation + 1 }, _id, _run.AgentId, _run.RunId, _conversation, Background), default));
        Go();
        Assert.Equal("x", (await running.WaitAsync(Deadline)).Result!.Stdout);
    }

    // Raised together with a deadline that is just passing, the change either comes first or is refused.
    [Fact]
    public void ADeadlineIsChangedOrPassesButNeverBoth()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var expired = 0;
        using (var deadline = new ExtendableDeadline(() => expired++, time))
        {
            deadline.Start(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(9));
            Assert.True(deadline.TryChange(TimeSpan.FromSeconds(30)));
            time.Advance(TimeSpan.FromSeconds(20)); // 29 s after the start.
            Assert.Equal((0, false), (expired, deadline.Passed));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal((1, true), (expired, deadline.Passed));
            Assert.False(deadline.TryChange(TimeSpan.FromSeconds(300)));
            time.Advance(TimeSpan.FromSeconds(1_000));
            Assert.Equal(1, expired);
        }
        using var ended = new ExtendableDeadline(() => expired++, time);
        ended.Start(TimeSpan.FromSeconds(1));
        ended.Dispose();
        Assert.False(ended.TryChange(TimeSpan.FromSeconds(5)));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal((1, false), (expired, ended.Passed));
    }

    [Fact]
    public void ARequestFollowsItsNewOwnerOnly()
    {
        using var run = new CancellationTokenSource();
        using var job = new CancellationTokenSource();
        using var moved = new ForegroundRequest(run.Token);
        moved.StartDeadline(TimeSpan.FromMinutes(1));
        Assert.True(moved.TryMoveTo(job.Token, TimeSpan.FromMinutes(5)));
        run.Cancel();
        Assert.False(moved.Token.IsCancellationRequested);
        Assert.Null(moved.OwnerStopped);
        job.Cancel();
        Assert.True(moved.Token.IsCancellationRequested);
        Assert.Equal(job.Token, moved.OwnerStopped);

        using var stopped = new ForegroundRequest(run.Token);
        stopped.StartDeadline(TimeSpan.FromMinutes(1));
        Assert.False(stopped.TryMoveTo(CancellationToken.None, TimeSpan.FromMinutes(5)));
        Assert.Equal(run.Token, stopped.OwnerStopped);
    }
}
