using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The on-demand analysis scheduler (ledger §B1) against a controllable executor: coalescing and
/// debounce, single flight per worktree, one analysis at a time per owner (owners in parallel, bounded), busy deferral, supersession,
/// removal and shutdown cancellation, the queue bound, and that requests never block the caller.
/// </summary>
public sealed class ProjectDiagnosticsSchedulerTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private sealed class GatedExecutor : IProjectAnalysisExecutor
    {
        internal readonly ConcurrentQueue<(Guid Worktree, bool Requested)> Calls = new();
        internal readonly ConcurrentQueue<Guid> Reruns = new();
        internal readonly ConcurrentQueue<Guid> Cancelled = new();
        private int _running;
        internal int MaximumConcurrent;
        internal volatile TaskCompletionSource? Gate;
        internal readonly SemaphoreSlim Started = new(0);
        internal readonly SemaphoreSlim Finished = new(0);

        public async Task<ProjectAnalysisOutcome> AnalyzeAsync(Guid ownerUserId, Guid conversationId, bool requested, bool rerun, CancellationToken cancellationToken)
        {
            Calls.Enqueue((conversationId, requested));
            if (rerun) Reruns.Enqueue(conversationId);
            var running = Interlocked.Increment(ref _running);
            lock (this) MaximumConcurrent = Math.Max(MaximumConcurrent, running);
            Started.Release();
            try
            {
                if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
                return ProjectAnalysisOutcome.Analyzed;
            }
            catch (OperationCanceledException)
            {
                Cancelled.Enqueue(conversationId);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _running);
                Finished.Release();
            }
        }
    }

    private static async Task<(ProjectDiagnosticsScheduler, GatedExecutor)> StartAsync(TimeSpan? debounce = null, int queued = 1_024)
    {
        var executor = new GatedExecutor();
        var scheduler = new ProjectDiagnosticsScheduler(executor, NullLogger<ProjectDiagnosticsScheduler>.Instance,
            new ProjectDiagnosticsSchedulerOptions { ChangeDebounce = debounce ?? TimeSpan.FromMilliseconds(150), MaximumQueued = queued });
        await scheduler.StartAsync(Token);
        return (scheduler, executor);
    }

    private static async Task WaitAsync(SemaphoreSlim signal, int count = 1)
    {
        for (var index = 0; index < count; index++)
            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(10), Token), "The executor was not reached in time.");
    }

    [Fact]
    public async Task NothingRunsWithoutActivity()
    {
        var (scheduler, executor) = await StartAsync();
        using (scheduler)
        {
            await Task.Delay(Settle, Token);
            Assert.Empty(executor.Calls);
            Assert.Equal(ProjectAnalysisActivity.Idle, scheduler.Activity(Guid.NewGuid()));
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task BurstsOfChangesCoalesceIntoOneDebouncedAnalysis()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.FromMilliseconds(400));
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            for (var index = 0; index < 5; index++)
                Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Changed));
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Activity(worktree));
            await Task.Delay(TimeSpan.FromMilliseconds(100), Token);
            Assert.Empty(executor.Calls); // still inside the debounce window
            await WaitAsync(executor.Finished);
            await Task.Delay(Settle, Token);
            Assert.Equal([(worktree, false)], executor.Calls);
            Assert.Equal(ProjectAnalysisActivity.Idle, scheduler.Activity(worktree));
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task AnExplicitRequestRunsAtOnceAndIsMarkedRequested()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.FromMinutes(10));
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Changed);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested); // pulls the ten-minute debounce in
            await WaitAsync(executor.Finished);
            Assert.Equal([(worktree, true)], executor.Calls);
            Assert.Empty(executor.Reruns);

            // The owner's Re-run is a request that also re-analyses an unchanged tree; the flag is spent by its run.
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Rerun);
            await WaitAsync(executor.Finished);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Finished);
            Assert.Equal([(worktree, true), (worktree, true), (worktree, true)], executor.Calls);
            Assert.Equal([worktree], executor.Reruns);
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task OneWorktreeHasOneAnalysisInFlightAndOneQueued()
    {
        var (scheduler, executor) = await StartAsync();
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started);
            // Requests while running neither start a second analysis nor cancel the first.
            Assert.Equal(ProjectAnalysisActivity.Running, scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested));
            Assert.Equal(ProjectAnalysisActivity.Running, scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Initial));
            await Task.Delay(Settle, Token);
            Assert.Single(executor.Calls);
            executor.Gate.SetResult();
            await WaitAsync(executor.Finished, 2);
            await Task.Delay(Settle, Token);
            Assert.Equal(2, executor.Calls.Count);
            Assert.Empty(executor.Cancelled);
            Assert.Equal(1, executor.MaximumConcurrent);
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task AnOwnerRunsOneAnalysisAtATime()
    {
        var (scheduler, executor) = await StartAsync();
        using (scheduler)
        {
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var worktrees = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
            foreach (var worktree in worktrees) scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started);
            await Task.Delay(Settle, Token);
            Assert.Single(executor.Calls);
            executor.Gate.SetResult();
            await WaitAsync(executor.Finished, 4);
            Assert.Equal(worktrees, executor.Calls.Select(call => call.Worktree)); // in request order
            Assert.Equal(1, executor.MaximumConcurrent);
            await scheduler.StopAsync(Token);
        }
    }

    // Each owner's checks run in that owner's own Pod, so one owner's long analysis must not hold up
    // another's; the server-wide bound still applies.
    [Fact]
    public async Task OwnersAnalyseInParallelUpToTheServerBound()
    {
        var executor = new GatedExecutor { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var scheduler = new ProjectDiagnosticsScheduler(executor, NullLogger<ProjectDiagnosticsScheduler>.Instance,
            new ProjectDiagnosticsSchedulerOptions { ChangeDebounce = TimeSpan.FromMilliseconds(150), MaximumConcurrent = 2 });
        await scheduler.StartAsync(Token);
        using (scheduler)
        {
            var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var (a1, a2, b1, c1) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            scheduler.Request(a, a1, ProjectAnalysisTrigger.Requested);
            scheduler.Request(a, a2, ProjectAnalysisTrigger.Requested);
            scheduler.Request(b, b1, ProjectAnalysisTrigger.Requested);
            scheduler.Request(c, c1, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started, 2);
            await Task.Delay(Settle, Token);
            // Owner A's first worktree and owner B's run together; A's second waits for A, C for the bound.
            Assert.Equal(new[] { a1, b1 }.Order(), executor.Calls.Select(call => call.Worktree).Order());
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Activity(a2));
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Activity(c1));
            executor.Gate.SetResult();
            await WaitAsync(executor.Finished, 4);
            Assert.Equal(2, executor.MaximumConcurrent);
            var order = executor.Calls.Select(call => call.Worktree).ToList();
            Assert.True(order.IndexOf(a2) > order.IndexOf(a1));
            await scheduler.StopAsync(Token);
        }
    }

    // Spec 16.3: an account that loses its authority loses its analyses, running and queued; nobody else's.
    [Fact]
    public async Task ForgettingAnOwnerCancelsAndDropsOnlyThatOwnersAnalyses()
    {
        var (scheduler, executor) = await StartAsync();
        using (scheduler)
        {
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
            var (a1, a2, b1) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            scheduler.Request(a, a1, ProjectAnalysisTrigger.Requested);
            scheduler.Request(a, a2, ProjectAnalysisTrigger.Requested);
            scheduler.Request(b, b1, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started, 2);
            scheduler.ForgetOwner(a);
            await WaitAsync(executor.Finished);
            Assert.Equal([a1], executor.Cancelled);
            Assert.Equal(ProjectAnalysisActivity.Idle, scheduler.Activity(a1));
            Assert.Equal(ProjectAnalysisActivity.Idle, scheduler.Activity(a2));
            Assert.Equal(ProjectAnalysisActivity.Running, scheduler.Activity(b1));
            executor.Gate.SetResult();
            await WaitAsync(executor.Finished);
            await Task.Delay(Settle, Token);
            Assert.DoesNotContain(executor.Calls, call => call.Worktree == a2);
            Assert.Equal([a1], executor.Cancelled);
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task ChangedFilesWaitWhileARunWorksInTheWorktreeButRequestsAndFirstAnalysesDoNot()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.Zero);
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            var parent = Guid.NewGuid();
            var child = Guid.NewGuid();
            scheduler.TurnStarted(Owner, parent, worktree);
            scheduler.TurnStarted(Owner, child, worktree);
            scheduler.TurnStarted(Owner, child, worktree); // idempotent per run
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Changed);
            await Task.Delay(Settle, Token);
            Assert.Empty(executor.Calls);
            scheduler.TurnEnded(child, changedFiles: false);
            await Task.Delay(Settle, Token);
            Assert.Empty(executor.Calls); // the parent still works
            scheduler.TurnEnded(parent, changedFiles: false);
            await WaitAsync(executor.Finished);
            Assert.Equal([(worktree, false)], executor.Calls);

            var other = Guid.NewGuid();
            scheduler.TurnStarted(Owner, parent, other);
            scheduler.Request(Owner, other, ProjectAnalysisTrigger.Initial);
            await WaitAsync(executor.Finished);
            scheduler.Request(Owner, other, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Finished);
            Assert.Equal([(worktree, false), (other, false), (other, true)], executor.Calls);
            scheduler.TurnEnded(Guid.NewGuid(), changedFiles: true); // an unknown run changes nothing
            await Task.Delay(Settle, Token);
            Assert.Equal(3, executor.Calls.Count);
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task ATurnThatChangedFilesQueuesAndSupersedesARunningAnalysis()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.Zero);
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            var run = Guid.NewGuid();
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Initial);
            await WaitAsync(executor.Started);
            scheduler.TurnStarted(Owner, run, worktree);
            scheduler.TurnEnded(run, changedFiles: true);
            await WaitAsync(executor.Finished);
            Assert.Equal([worktree], executor.Cancelled);
            executor.Gate.SetResult();
            await WaitAsync(executor.Finished);
            Assert.Equal(2, executor.Calls.Count);
            scheduler.TurnStarted(Owner, run, worktree);
            scheduler.TurnEnded(run, changedFiles: false); // no change: nothing queued
            await Task.Delay(Settle, Token);
            Assert.Equal(2, executor.Calls.Count);
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task ARerunThatAChangeSupersedesIsAnsweredByTheNextAnalysis()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.Zero);
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            var run = Guid.NewGuid();
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Rerun);
            await WaitAsync(executor.Started);
            scheduler.TurnStarted(Owner, run, worktree);
            scheduler.TurnEnded(run, changedFiles: true);
            await WaitAsync(executor.Finished);
            executor.Gate.SetResult();
            await WaitAsync(executor.Finished);
            Assert.Equal([(worktree, true), (worktree, true)], executor.Calls);
            Assert.Equal([worktree, worktree], executor.Reruns);
            // Answered: a later change is automatic again.
            scheduler.TurnStarted(Owner, run, worktree);
            scheduler.TurnEnded(run, changedFiles: true);
            await WaitAsync(executor.Finished);
            Assert.Equal((worktree, false), executor.Calls.Last());
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task ForgettingAWorktreeCancelsItsAnalysisAndDropsQueuedWork()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.FromMilliseconds(200));
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started);
            scheduler.Forget(worktree);
            await WaitAsync(executor.Finished);
            Assert.Equal([worktree], executor.Cancelled);
            var queued = Guid.NewGuid();
            scheduler.Request(Owner, queued, ProjectAnalysisTrigger.Changed);
            scheduler.Forget(queued);
            await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
            Assert.Single(executor.Calls);
            Assert.Equal(ProjectAnalysisActivity.Idle, scheduler.Activity(queued));
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task ShutdownCancelsTheRunningAnalysis()
    {
        var (scheduler, executor) = await StartAsync();
        using (scheduler)
        {
            var worktree = Guid.NewGuid();
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Request(Owner, worktree, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started);
            await scheduler.StopAsync(Token);
            Assert.Equal([worktree], executor.Cancelled);
            // Runs that settle after shutdown still report their turns; that must never throw.
            scheduler.Dispose();
            var late = Guid.NewGuid();
            scheduler.TurnStarted(Owner, late, worktree);
            scheduler.TurnEnded(late, changedFiles: true);
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Activity(worktree));
        }
    }

    [Fact]
    public async Task RequestsNeverBlockTheCallerWhileAnAnalysisRuns()
    {
        var (scheduler, executor) = await StartAsync();
        using (scheduler)
        {
            executor.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = Guid.NewGuid();
            scheduler.Request(Owner, busy, ProjectAnalysisTrigger.Requested);
            await WaitAsync(executor.Started);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var index = 0; index < 1_000; index++)
            {
                var worktree = Guid.NewGuid();
                var run = Guid.NewGuid();
                scheduler.TurnStarted(Owner, run, worktree);
                scheduler.TurnEnded(run, changedFiles: true);
                scheduler.Request(Owner, busy, ProjectAnalysisTrigger.Changed);
            }
            // Synchronous, in-memory bookkeeping only: far below any turn's own latency.
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"1,000 request rounds took {watch.Elapsed}.");
            executor.Gate.SetResult();
            await scheduler.StopAsync(Token);
        }
    }

    [Fact]
    public async Task TheQueueIsBoundedByDroppingTheOldestAutomaticRequest()
    {
        var (scheduler, executor) = await StartAsync(TimeSpan.FromMinutes(10), queued: 2);
        using (scheduler)
        {
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            var third = Guid.NewGuid();
            scheduler.Request(Owner, first, ProjectAnalysisTrigger.Changed);
            scheduler.Request(Owner, second, ProjectAnalysisTrigger.Changed);
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Request(Owner, third, ProjectAnalysisTrigger.Changed));
            Assert.Equal(ProjectAnalysisActivity.Idle, scheduler.Activity(first));
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Activity(second));
            Assert.Equal(ProjectAnalysisActivity.Queued, scheduler.Activity(third));
            Assert.Empty(executor.Calls);
            await scheduler.StopAsync(Token);
        }
    }
}
