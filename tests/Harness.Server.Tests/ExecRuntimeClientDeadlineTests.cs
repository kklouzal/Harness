using System.Net;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ExecRuntimeClientFileExecutionTests
{
    public static TheoryData<string, bool> DeadlineCases => new()
    {
        { "list", false }, { "list", true },
        { "read", false }, { "read", true },
        { "interactive", false }, { "interactive", true },
        { "browser", false }, { "browser", true },
        { "foreground", false }, { "foreground", true },
        { "recovery_state", false }, { "recovery_state", true },
        { "recovery_reset", false }, { "recovery_reset", true },
        { "cancel", false }, { "cancel", true },
        { "finite_background", false }, { "finite_background", true },
        { "close_all", false }, { "close_all", true },
        { "close_run", false }, { "close_run", true },
        { "live_work", false }, { "live_work", true },
        { "identity", false }, { "identity", true }
    };

    [Theory]
    [MemberData(nameof(DeadlineCases))]
    public async Task RuntimeDeadlineBoundsHeadersAndBodyWithoutReplayingOrInventingSettlement(string operation, bool body)
    {
        var clock = new DeadlineClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = body ? new StalledReplyStream(entered) : null;
        var armed = false;
        using var fixture = new RuntimeFixture(async (request, token) =>
        {
            if (!armed || request.Path == "/health/live") return JsonResponse(request.Path switch
            {
                "/v1/file-executions/state" => State(),
                "/v1/file-executions/reset" => Proof(Fence with { Generation = 8 }),
                _ => "{}"
            });
            if (operation == "recovery_reset" && request.Method == HttpMethod.Get) return JsonResponse(State());
            if (body) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream!) };
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Xunit.Sdk.XunitException("Cancelled header wait continued.");
        }, clock);
        if (operation is "foreground" or "interactive" or "browser") await fixture.Client.RecoverFileExecutionsAsync(default);
        fixture.Handler.Requests.Clear();
        armed = true;
        var call = InvokeDeadlineOperation(fixture.Client, operation, default);
        await entered.Task.WaitAsync(Deadline);
        Assert.Equal(ExpectedReplyBudget(operation), clock.Last!.DueTime);
        clock.Last.Fire();
        if (operation == "foreground")
        {
            var exception = await Assert.ThrowsAsync<ForegroundSettlementException>(() => call.WaitAsync(Deadline));
            Assert.IsType<TimeoutException>(exception.InnerException);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<TimeoutException>(() => call.WaitAsync(Deadline));
            Assert.Contains("may have been received", exception.Message, StringComparison.Ordinal);
        }
        Assert.True(clock.Last.Disposed);
        if (stream is not null) Assert.True(stream.Disposed);
        Assert.Equal(operation is "recovery_state" or "live_work" or "identity" ? 0 : 1,
            fixture.Handler.Requests.Count(request => request.Method == HttpMethod.Post));
        if (operation.StartsWith("recovery_", StringComparison.Ordinal)) Assert.Null(fixture.Client.FileExecutionFence);
    }

    [Fact]
    public async Task CallerCancellationKeepsCancellationStatusAndRetiresReplyDeadline()
    {
        var clock = new DeadlineClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new RuntimeFixture(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return JsonResponse("{}");
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Xunit.Sdk.XunitException("Cancelled runtime request continued.");
        }, clock);
        using var caller = new CancellationTokenSource();
        var call = fixture.Client.ListInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), caller.Token);
        await entered.Task.WaitAsync(Deadline);
        caller.Cancel();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Deadline));
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(clock.Last!.Disposed);
        Assert.Single(fixture.Handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ExplicitUnlimitedBackgroundHasNoReplyDeadlineAndRemainsCallerOwned()
    {
        var clock = new DeadlineClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new RuntimeFixture(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Xunit.Sdk.XunitException("Cancelled unlimited service observer continued.");
        }, clock);
        using var caller = new CancellationTokenSource();
        var call = fixture.Client.ExecuteBackgroundAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Execution, Fence, "fixture-service",
            "stdout.log", "stderr.log", null, caller.Token);
        await entered.Task.WaitAsync(Deadline);
        Assert.Null(clock.Last);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Deadline));
        Assert.Single(fixture.Handler.Requests);
    }

    private static Task InvokeDeadlineOperation(ExecRuntimeClient client, string operation, CancellationToken token) => operation switch
    {
        "list" => client.ListInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), token),
        "read" => client.ReadInteractiveAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, 30, token),
        "interactive" => client.ExecuteInteractiveAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Guid.NewGuid(),
            new ExecInteractiveTool.Arguments("start", "fixture-command", null, null, null, false, 15, 24, 80), null, token),
        "browser" => client.ExecutePlaywrightAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new PlaywrightPageTool.Arguments("list", null, null, null, null, null, null), token),
        "foreground" => client.ExecuteAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Guid.NewGuid(), "fixture-command", TimeSpan.FromSeconds(1), Execution, token),
        "recovery_state" or "recovery_reset" => client.RecoverFileExecutionsAsync(token),
        "cancel" => client.CancelFileExecutionAsync(Fence, Execution, token),
        "finite_background" => client.ExecuteBackgroundAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Guid.NewGuid()), Execution, Fence, "fixture-command",
            "stdout.log", "stderr.log", TimeSpan.FromMilliseconds(501), token),
        "close_all" => client.CloseAllInteractiveSessionsAsync(token),
        "close_run" => client.CloseInteractiveSessionsAsync(Guid.NewGuid(), Guid.NewGuid(), token),
        "live_work" => client.GetLiveWorkAsync(token),
        "identity" => client.GetIdentityAsync(token),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static TimeSpan ExpectedReplyBudget(string operation) => operation switch
    {
        "list" => ExecRuntimeClient.MetadataResponseTimeout,
        "read" => TimeSpan.FromSeconds(30) + ExecRuntimeClient.MetadataResponseTimeout,
        "interactive" => TimeSpan.FromSeconds(15) + ExecRuntimeClient.RuntimeResponseGrace,
        "browser" => PlaywrightPageTool.Timeout + ExecRuntimeClient.RuntimeResponseGrace,
        "foreground" or "finite_background" => TimeSpan.FromSeconds(1) + ExecRuntimeClient.RuntimeResponseGrace,
        "recovery_state" or "recovery_reset" => ExecRuntimeClient.RecoveryResponseTimeout,
        "cancel" => ExecRuntimeClient.FileControlResponseTimeout,
        "close_all" or "close_run" => ExecRuntimeClient.ScopeCloseResponseTimeout,
        "live_work" or "identity" => ExecRuntimeClient.MetadataResponseTimeout,
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private sealed class DeadlineClock : TimeProvider
    {
        internal DeadlineTimer? Last { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Last = new(callback, state, dueTime);

        internal sealed class DeadlineTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            internal TimeSpan DueTime { get; private set; } = dueTime;
            internal bool Disposed { get; private set; }
            internal void Fire() { Assert.False(Disposed); callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Disposed) return false;
                DueTime = dueTime;
                return true;
            }
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class StalledReplyStream(TaskCompletionSource entered) : Stream
    {
        internal bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Xunit.Sdk.XunitException("Cancelled runtime body read continued.");
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
