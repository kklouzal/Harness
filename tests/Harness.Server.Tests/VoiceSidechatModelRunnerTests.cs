using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VoiceSidechatModelRunnerTests
{
    private static readonly VoiceSidechatRequest Scene = new("Nova", "h1", "What about tomorrow?", [], false);

    [Fact]
    public async Task TimedOutNativeWorkKeepsItsSlotAndModelUntilCompletion()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var firstContact = new TestModel(() =>
        {
            entered.TrySetResult();
            release.Wait();
            return 0.5;
        });
        var continuation = new TestModel(() => 0.25);
        await using var runner = new VoiceSidechatModelRunner(() => continuation, () => firstContact, NullLogger.Instance);
        await runner.WarmupCompletion.WaitAsync(token);

        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = Assert.IsAssignableFrom<Task<double?>>(runner.TryStart(Scene, firstContact: true, budget.Token));
            await entered.Task.WaitAsync(token);
            budget.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(budget.Token));
            Assert.Null(runner.TryStart(Scene, firstContact: true, token));
            var ordinary = Assert.IsAssignableFrom<Task<double?>>(runner.TryStart(Scene, firstContact: false, token));
            Assert.Equal(0.25, await ordinary.WaitAsync(token));

            var dispose = runner.DisposeAsync().AsTask();
            Assert.Same(dispose, runner.DisposeAsync().AsTask());
            Assert.False(dispose.IsCompleted);
            Assert.False(firstContact.Disposed);
            Assert.Null(runner.TryStart(Scene, firstContact: false, token));
            release.Set();
            await dispose.WaitAsync(token);
            Assert.True(firstContact.Disposed);
            Assert.True(continuation.Disposed);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task InvalidLocalModelAndInvalidProbabilityHaveNoScore()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runner = new VoiceSidechatModelRunner(() => new TestModel(() => double.NaN),
            () => throw new DllNotFoundException("fixture"), NullLogger.Instance);
        await runner.WarmupCompletion.WaitAsync(token);
        foreach (var firstContact in new[] { false, true })
        {
            var pending = Assert.IsAssignableFrom<Task<double?>>(runner.TryStart(Scene, firstContact, token));
            Assert.Null(await pending.WaitAsync(token));
        }
    }

    private sealed class TestModel(Func<double> score) : IVoiceSidechatModel
    {
        internal bool Disposed { get; private set; }
        public double Score(VoiceSidechatRequest request) => score();
        public void Dispose() => Disposed = true;
    }
}
