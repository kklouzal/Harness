using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ManualConversationCompactionServiceTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DuplicateAndFourAdmissionCapacityAreRejectedBeforeAnyAdditionalPreparation()
    {
        var owner = Guid.NewGuid(); var provider = Provider(owner);
        var conversations = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        using var entered = new SemaphoreSlim(0);
        var preparations = 0;
        using var service = new ManualConversationCompactionService(async (_, _, _, token) =>
        {
            Interlocked.Increment(ref preparations); entered.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new("no_eligible_history", "No source was changed.");
        }, NullLogger.Instance);
        Assert.Equal(ManualCompactionAdmission.Stopping, service.TrySchedule(owner, conversations[0], provider));
        await service.StartAsync(default);
        try
        {
            for (var i = 0; i < 4; i++) Assert.Equal(ManualCompactionAdmission.Accepted,
                service.TrySchedule(owner, conversations[i], provider));
            Assert.Equal(ManualCompactionAdmission.Duplicate, service.TrySchedule(owner, conversations[0], provider));
            Assert.Equal(ManualCompactionAdmission.Capacity, service.TrySchedule(owner, conversations[4], provider));
            for (var i = 0; i < 4; i++) await entered.WaitAsync().WaitAsync(Deadline);
            Assert.Equal(4, Volatile.Read(ref preparations));
        }
        finally { await service.StopAsync(default).WaitAsync(Deadline); }
        Assert.Equal(ManualCompactionAdmission.Stopping, service.TrySchedule(owner, conversations[4], provider));
        Assert.Equal(4, Volatile.Read(ref preparations));
    }

    // An operation can end without a compaction row; what it came to is kept for the surface that started it.
    [Fact]
    public async Task StateReportsARunningOperationThenWhatItCameToUntilTheNextOneStarts()
    {
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var provider = Provider(owner);
        var release = Signal();
        var outcome = new ConversationCompactionOutcome("not_needed", "Usage is below the automatic maintenance threshold.", UsageBefore: 12);
        using var service = new ManualConversationCompactionService(async (_, _, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return outcome;
        }, NullLogger.Instance);
        await service.StartAsync(default);
        try
        {
            Assert.Equal(new ManualCompactionState(false, null), service.State(owner, conversation));
            Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, conversation, provider));
            Assert.Equal(new ManualCompactionState(true, null), service.State(owner, conversation));
            release.TrySetResult();
            var deadline = DateTime.UtcNow + Deadline;
            while (service.State(owner, conversation).Running && DateTime.UtcNow < deadline) await Task.Delay(10);
            // Status, reason and the usage figures (a channel's /compact says them); the rest stays with the compaction rows.
            Assert.Equal(new ManualCompactionState(false, new("not_needed", "Usage is below the automatic maintenance threshold.", UsageBefore: 12)),
                service.State(owner, conversation));
            // Another account, or another conversation, sees nothing.
            Assert.Equal(new ManualCompactionState(false, null), service.State(Guid.NewGuid(), conversation));
            Assert.Equal(new ManualCompactionState(false, null), service.State(owner, Guid.NewGuid()));
            // The next admission replaces the report at once: a stale outcome is never shown for a running operation.
            release = Signal();
            Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, conversation, provider));
            Assert.Equal(new ManualCompactionState(true, null), service.State(owner, conversation));
            release.TrySetResult();
        }
        finally { await service.StopAsync(default).WaitAsync(Deadline); }
    }

    [Fact]
    public async Task ShutdownCancelsPreparationButStillJoinsItsCleanupEvenAfterHostDeadline()
    {
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid();
        var entered = Signal(); var cancelling = Signal(); var cleanup = Signal();
        using var service = new ManualConversationCompactionService(async (_, _, _, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { cancelling.TrySetResult(); await cleanup.Task; throw; }
            return new("no_eligible_history", "No source was changed.");
        }, NullLogger.Instance);
        await service.StartAsync(default);
        Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, conversation, Provider(owner)));
        await entered.Task.WaitAsync(Deadline);
        using var expired = new CancellationTokenSource(); expired.Cancel();
        var stopping = service.StopAsync(expired.Token);
        try
        {
            await cancelling.Task.WaitAsync(Deadline);
            Assert.False(stopping.IsCompleted);
            Assert.Equal(ManualCompactionAdmission.Stopping, service.TrySchedule(owner, Guid.NewGuid(), Provider(owner)));
        }
        finally { cleanup.TrySetResult(); await stopping.WaitAsync(Deadline); }
    }

    [Fact]
    public async Task ObservedOrdinaryOutcomeReleasesAdmissionWithoutStoppingTheHost()
    {
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var entered = Signal();
        var outcome = new TaskCompletionSource<ConversationCompactionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new ManualConversationCompactionService((_, _, _, _) =>
        { entered.TrySetResult(); return outcome.Task; }, NullLogger.Instance);
        await service.StartAsync(default);
        try
        {
            Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, conversation, Provider(owner)));
            await entered.Task.WaitAsync(Deadline);
            outcome.TrySetResult(new("failed", "Expected provider failure was durably recorded."));
            using var bound = new CancellationTokenSource(Deadline);
            ManualCompactionAdmission next;
            do
            {
                next = service.TrySchedule(owner, conversation, Provider(owner));
                if (next == ManualCompactionAdmission.Duplicate) await Task.Delay(1, bound.Token);
            } while (next == ManualCompactionAdmission.Duplicate);
            Assert.Equal(ManualCompactionAdmission.Accepted, next);
            Assert.False(service.ExecuteTask!.IsCompleted);
        }
        finally { outcome.TrySetResult(new("no_eligible_history", "No source was changed.")); await service.StopAsync(default).WaitAsync(Deadline); }
    }

    [Fact]
    public async Task EscapingPersistenceFailureIsObservedByHostingAndJoinsOtherAdmissions()
    {
        var owner = Guid.NewGuid(); var broken = Guid.NewGuid(); var other = Guid.NewGuid();
        var entered = Signal(); var fail = Signal(); var otherJoined = Signal();
        var primary = new InvalidOperationException("Owned primary failure");
        var persistence = new IOException("Owned settlement failure");
        var failure = new CompactionFailureSettlementException(primary, persistence);
        using var service = new ManualConversationCompactionService(async (_, conversation, _, token) =>
        {
            if (conversation == broken) { await fail.Task; throw failure; }
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { otherJoined.TrySetResult(); }
            return new("no_eligible_history", "No source was changed.");
        }, NullLogger.Instance);
        await service.StartAsync(default);
        Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, broken, Provider(owner)));
        Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, other, Provider(owner)));
        await entered.Task.WaitAsync(Deadline); fail.TrySetResult();
        var observed = await Assert.ThrowsAsync<CompactionFailureSettlementException>(() => service.ExecuteTask!.WaitAsync(Deadline));
        Assert.Same(failure, observed); Assert.Same(primary, observed.InnerExceptions[0]);
        Assert.Same(persistence, observed.InnerExceptions[1]); Assert.True(otherJoined.Task.IsCompletedSuccessfully);
        Assert.Equal(ManualCompactionAdmission.Stopping, service.TrySchedule(owner, Guid.NewGuid(), Provider(owner)));
        await Assert.ThrowsAsync<CompactionFailureSettlementException>(() => service.StopAsync(default).WaitAsync(Deadline));
    }

    [Fact]
    public async Task InterruptedSettlementFailureIsNotMistakenForOrdinaryShutdownCancellation()
    {
        var owner = Guid.NewGuid(); var entered = Signal();
        var persistence = new IOException("Owned interruption could not be persisted");
        using var service = new ManualConversationCompactionService(async (_, _, _, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException primary) when (token.IsCancellationRequested)
            { throw new CompactionFailureSettlementException(primary, persistence); }
            return new("no_eligible_history", "No source was changed.");
        }, NullLogger.Instance);
        await service.StartAsync(default);
        Assert.Equal(ManualCompactionAdmission.Accepted, service.TrySchedule(owner, Guid.NewGuid(), Provider(owner)));
        await entered.Task.WaitAsync(Deadline);
        var failure = await Assert.ThrowsAsync<CompactionFailureSettlementException>(() => service.StopAsync(default).WaitAsync(Deadline));
        Assert.IsType<TaskCanceledException>(failure.InnerExceptions[0]); Assert.Same(persistence, failure.InnerExceptions[1]);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ProviderConfig Provider(Guid owner) => new(Guid.NewGuid(), owner, "Manual fixture", ProviderTypes.Vllm,
        new Uri("http://unused.invalid/"), "fixture", TimeSpan.FromSeconds(30), true, 0);
}
