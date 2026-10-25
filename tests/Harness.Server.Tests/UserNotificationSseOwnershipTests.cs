using System.IO.Pipelines;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UserNotificationSseOwnershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DisconnectJoinsParkedReadAndHeldCancellationBeforeTimerRetirement(bool cancelBeforeDisconnect) =>
        WithFixtureAsync(async fixture =>
        {
            fixture.Release.Reset();
            fixture.Body.KeepAliveFailure = new IOException("Controlled notification disconnect.");
            fixture.OnCancellation = () =>
            {
                fixture.CancellationEntered.TrySetResult();
                Assert.True(fixture.Release.Wait(TimeSpan.FromSeconds(10)));
            };
            try
            {
                fixture.Start();
                await fixture.Clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (cancelBeforeDisconnect) fixture.BeginCancellation();
                else fixture.Clock.Tick();
                await fixture.CancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(fixture.Stream!.IsCompleted);
                Assert.False(fixture.Clock.Disposed);
                fixture.Release.Set();
                await fixture.Stream!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(fixture.Clock.Disposed);
                Assert.True(fixture.OwnedToken.IsCancellationRequested);
                // A completed loop leaves no parked read to consume the next item.
                fixture.Broadcaster.NotifyAttentionChanged(fixture.Owner);
                Assert.True(fixture.Subscription.Reader.TryRead(out var next));
                Assert.True(next.AttentionChanged);
            }
            finally { fixture.Release.Set(); }
        });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task CompletedOrCanceledFlushIsAnIoDisconnectWithoutForgingCallerCancellation(bool completed, bool canceled) =>
        WithFixtureAsync(async fixture =>
        {
            fixture.Start();
            await fixture.Clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(fixture.OwnedToken.IsCancellationRequested);
            fixture.Writer.Result = new FlushResult(canceled, completed);
            fixture.Clock.Tick();
            await fixture.Stream!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(fixture.Clock.Disposed);
        });

    [Fact]
    public Task NormalProducerClosureAndOwnCancellationAreObservedQuietly() => WithFixtureAsync(async fixture =>
    {
        fixture.Start();
        await fixture.Clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Subscription.Channel.Writer.TryComplete();
        await fixture.Stream!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fixture.OwnedToken.IsCancellationRequested);
        Assert.True(fixture.Clock.Disposed);
    });

    [Fact]
    public Task ProducerFailureIsNotNormalizedAsOrdinaryChannelClosure() => WithFixtureAsync(async fixture =>
    {
        fixture.Start();
        await fixture.Clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var producerFailure = new InvalidOperationException("Controlled producer failure.");
        fixture.Subscription.Channel.Writer.TryComplete(producerFailure);
        var failure = await fixture.ExpectFailureAsync<ChannelClosedException>();
        Assert.Same(producerFailure, failure.InnerException);
        Assert.True(fixture.Clock.Disposed);
    });

    [Fact]
    public Task ForeignCancellationIsNotReclassifiedAfterCleanupCancelsTheOwner() => WithFixtureAsync(async fixture =>
    {
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var original = new OperationCanceledException(foreign.Token);
        fixture.Start(_ => Task.FromException<IReadOnlyList<PendingUserQuestion>>(original));
        var failure = await fixture.ExpectFailureAsync<OperationCanceledException>();
        Assert.Same(original, failure);
        Assert.False(fixture.Clock.Created.Task.IsCompleted);
    });

    [Fact]
    public Task CancellationCallbackFailureRetainsThePrimaryIoDisconnect() => WithFixtureAsync(async fixture =>
    {
        var primary = new IOException("Controlled response write failure.");
        var callback = new InvalidOperationException("Controlled cancellation callback failure.");
        fixture.Body.KeepAliveFailure = primary;
        fixture.OnCancellation = () => throw callback;
        fixture.Start();
        await fixture.Clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Clock.Tick();
        var failure = await fixture.ExpectFailureAsync<AggregateException>();
        var causes = failure.Flatten().InnerExceptions;
        Assert.Contains(primary, causes);
        Assert.Contains(callback, causes);
        Assert.True(fixture.Clock.Disposed);
    });

    private static async Task WithFixtureAsync(Func<Fixture, Task> body)
    {
        var fixture = new Fixture();
        Exception? primary = null;
        try { await body(fixture); }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try { await fixture.DisposeAsync(); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Notification ownership test and fixture cleanup failed.", primary, cleanup); }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly Guid Owner = Guid.NewGuid();
        internal readonly UserNotificationBroadcaster Broadcaster = new();
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly ManualResetEventSlim Release = new(initialState: true);
        internal readonly TaskCompletionSource CancellationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ControlledClock Clock = new();
        internal readonly FailureStream Body = new();
        internal readonly TestPipeWriter Writer;
        internal readonly UserNotificationBroadcaster.Subscription Subscription;
        private readonly DefaultHttpContext context = new();
        private Exception? observedFailure;
        private Task? externalCancellation;
        private CancellationTokenRegistration cancellationRegistration;
        internal Action? OnCancellation;
        internal CancellationToken OwnedToken;
        internal Task? Stream;

        internal Fixture()
        {
            Subscription = Broadcaster.Subscribe(Owner)!;
            Writer = new(Body);
            context.Features.Set<IHttpResponseBodyFeature>(new ResponseBody(Body, Writer));
        }

        internal void Start(Func<CancellationToken, Task<IReadOnlyList<PendingUserQuestion>>>? attention = null) =>
            Stream = UserNotificationEndpoints.StreamEventsAsync(context.Response, Subscription, token =>
            {
                OwnedToken = token;
                if (OnCancellation is { } callback) cancellationRegistration = token.Register(callback);
                return attention is null ? Task.FromResult<IReadOnlyList<PendingUserQuestion>>([]) : attention(token);
            }, Lifetime.Token, Clock);
        internal void BeginCancellation() => externalCancellation = Lifetime.CancelAsync();
        internal async Task<T> ExpectFailureAsync<T>() where T : Exception
        {
            var failure = await Assert.ThrowsAsync<T>(() => Stream!.WaitAsync(TimeSpan.FromSeconds(5)));
            observedFailure = failure;
            return failure;
        }

        public async ValueTask DisposeAsync()
        {
            Release.Set();
            var tasks = new Task?[] { Stream, externalCancellation }.OfType<Task>();
            try
            {
                try { await OwnedTaskSettlement.CancelAndJoinAsync(Lifetime, tasks).WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception failure) when (ReferenceEquals(failure, observedFailure)) { }
            }
            finally
            {
                Body.KeepAliveFailure = null;
                Writer.Result = null;
                Writer.Complete();
                Body.Dispose();
                cancellationRegistration.Dispose();
                Subscription.Dispose();
                Broadcaster.Dispose();
                Lifetime.Dispose();
                Release.Dispose();
            }
        }
    }

    private sealed class FailureStream : MemoryStream
    {
        internal Exception? KeepAliveFailure;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (KeepAliveFailure is { } failure && Encoding.UTF8.GetString(buffer.Span).Contains(": keepalive", StringComparison.Ordinal))
                return ValueTask.FromException(failure);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class ResponseBody(Stream stream, PipeWriter writer) : IHttpResponseBodyFeature
    {
        public Stream Stream => stream;
        public PipeWriter Writer => writer;
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => Task.CompletedTask;
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
            Task.FromException(new NotSupportedException("This fixture sends SSE frames only."));
    }

    private sealed class TestPipeWriter(Stream stream) : PipeWriter
    {
        private readonly PipeWriter inner = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        internal FlushResult? Result;
        public override void Advance(int bytes) => inner.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            Result is { } result ? ValueTask.FromResult(result) : inner.FlushAsync(cancellationToken);
    }

    private sealed class ControlledClock : TimeProvider
    {
        private ControlledTimer? timer;
        internal readonly TaskCompletionSource Created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed => timer?.Disposed == true;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(15), dueTime);
            Assert.Equal(dueTime, period);
            timer = new(callback, state);
            Created.TrySetResult();
            return timer;
        }
        internal void Tick() => timer!.Tick();

        private sealed class ControlledTimer(TimerCallback callback, object? state) : ITimer
        {
            private int disposed;
            internal bool Disposed => Volatile.Read(ref disposed) != 0;
            internal void Tick() { if (!Disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
            public void Dispose() => Interlocked.Exchange(ref disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
