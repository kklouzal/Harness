using Xunit;

namespace Harness.Server.Tests;

public sealed class ExternalForegroundSettlementTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static ExecFileResult Success() => new("succeeded", 0, null, 0, 0);

    [Fact]
    public void BindingExternalWorkInvalidatesTheEarlierEmptyOwnerObservation()
    {
        var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = new FileProcessOwner();
        Assert.True(owner.ConfirmSettlement());
        owner.BindExternalSettlement(proof.Task, () => true, null);
        try { Assert.False(owner.ConfirmSettlement()); }
        finally { proof.TrySetResult(); }
        Assert.True(owner.ConfirmSettlement());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallbackCompletionOrFailureCannotRetireUnprovedExternalWork(bool failCallback)
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var id = Guid.NewGuid();
        var fence = registry.State().Fence;
        var callbacks = 0;
        try
        {
            var result = await registry.DispatchAsync(fence, id, (owner, _) =>
            {
                callbacks++;
                Assert.False(owner.ConfirmSettlement()); // Bound before effects/callback.
                if (failCallback) throw new IOException("Controlled callback failure.");
                return Task.FromResult(Success());
            }, default, scope, externalSettlement: proof.Task,
                externalPendingLive: () => true).WaitAsync(Deadline);
            Assert.False(result.ProcessSettlementConfirmed);
            Assert.Equal(failCallback ? "execution_failed" : "succeeded", result.Status);
            Assert.Equal(1, registry.State().Occupied);
            Assert.False(registry.Query(fence, id).SettlementConfirmed);
            await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DispatchAsync(fence, id,
                (_, _) => Task.FromResult(Success()), default, scope));
        }
        finally { proof.TrySetResult(); }
        var closed = await registry.CancelAndJoinAsync(fence, id, default).WaitAsync(Deadline);
        Assert.True(closed.SettlementConfirmed);
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(1, callbacks);
    }

    [Fact]
    public async Task ScopeClosureKeepsExternalCallbackOwnedThroughCancellationUntilProof()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var work = registry.DispatchAsync(registry.State().Fence, Guid.NewGuid(), async (_, token) =>
        {
            using var registration = token.Register(() => cancellation.TrySetResult());
            entered.TrySetResult();
            await proof.Task; // The observer's cancellation is not settlement.
            return Success();
        }, default, scope, externalSettlement: proof.Task, externalPendingLive: () => true);
        Task<int>? close = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            close = registry.CloseForegroundScopeAsync(scope.AgentId, scope.RunId, default);
            await cancellation.Task.WaitAsync(Deadline);
            Assert.False(close.IsCompleted);
            Assert.False(work.IsCompleted);
            Assert.Equal(1, registry.State().Occupied);
            await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DispatchAsync(registry.State().Fence,
                Guid.NewGuid(), (_, _) => Task.FromResult(Success()), default, scope));
        }
        finally
        {
            proof.TrySetResult();
            await work.WaitAsync(Deadline);
            if (close is not null) await close.WaitAsync(Deadline);
        }
        Assert.Equal(1, await close!.WaitAsync(Deadline));
        Assert.True((await work.WaitAsync(Deadline)).ProcessSettlementConfirmed);
    }

    [Fact]
    public async Task UnexpectedCallbackFailureCanRetryExternalOwnerWithoutReplayingWork()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid();
        var fence = registry.State().Fence;
        var retries = 0;
        var callbacks = 0;
        var result = await registry.DispatchAsync(fence, id, (_, _) =>
        {
            callbacks++;
            throw new IOException("Controlled failure after registration.");
        }, default, new(Guid.NewGuid(), Guid.NewGuid()), externalSettlement: proof.Task,
            externalPendingLive: () => false, externalRetry: () =>
            {
                retries++;
                proof.TrySetResult(); // Actual external-owner confirmation seam.
                return Task.CompletedTask;
            }).WaitAsync(Deadline);
        Assert.False(result.ProcessSettlementConfirmed);
        Assert.True((await registry.CancelAndJoinAsync(fence, id, default).WaitAsync(Deadline)).SettlementConfirmed);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, retries);
    }

    [Fact]
    public void ExternalFaultCancellationAndAnUnrelatedLocalProcessCannotInventProof()
    {
        foreach (var terminal in new[] { Task.FromException(new IOException("No proof.")), Task.FromCanceled(new CancellationToken(true)) })
        {
            var owner = new FileProcessOwner();
            owner.BindExternalSettlement(terminal, () => true, null);
            Assert.False(owner.ConfirmSettlement());
            Assert.False(owner.HasPendingExternalSettlement);
            using var unrelated = new System.Diagnostics.Process();
            Assert.Throws<InvalidOperationException>(() => owner.Prepare(unrelated, false));
            Assert.Throws<InvalidOperationException>(() => owner.Starting());
            Assert.Throws<InvalidOperationException>(() => owner.Started(false));
            Assert.Throws<InvalidOperationException>(() => owner.Dispose());
            _ = terminal.Exception; // Observe the deliberately faulted fixture; no native resource exists.
        }
    }

    [Fact]
    public async Task ResetClassifiesOnlyActuallyUnsettledOwnersAfterAnEarlierRetryProvesCompletion()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var proofA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proofB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var fence = registry.State().Fence;
        Task<ExecFileResult> Register(Task proof, Func<Task> retry) => registry.DispatchAsync(fence,
            Guid.NewGuid(), (_, _) => Task.FromResult(Success()), default, scope,
            externalSettlement: proof, externalPendingLive: () => true, externalRetry: retry);
        await Register(proofA.Task, () => { proofA.TrySetResult(); return Task.CompletedTask; }).WaitAsync(Deadline);
        await Register(proofB.Task, () => proofB.Task.IsCompletedSuccessfully
            ? Task.CompletedTask : Task.FromException(new TimeoutException("Controlled live-owner retry deadline."))).WaitAsync(Deadline);
        try
        {
            var reset = await registry.ResetAsync(fence, default).WaitAsync(Deadline);
            Assert.False(reset.SettlementConfirmed);
            Assert.True(reset.PendingLiveOwner);
            Assert.True(proofA.Task.IsCompletedSuccessfully);
            Assert.False(proofB.Task.IsCompleted);
            Assert.Equal(1, registry.State().Occupied);
            Assert.True(registry.State().Resetting);
        }
        finally
        {
            proofA.TrySetResult();
            proofB.TrySetResult();
            Assert.True((await registry.ResetAsync(registry.State().Fence, default).WaitAsync(Deadline)).SettlementConfirmed);
        }
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ResetRetainsCancellationAndExternalRetryFailuresTogether()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration callback = default;
        var fence = registry.State().Fence;
        await registry.DispatchAsync(fence, Guid.NewGuid(), (_, token) =>
        {
            callback = token.Register(() => throw new IOException("Controlled cancellation callback failure."));
            return Task.FromResult(Success());
        }, default, new(Guid.NewGuid(), Guid.NewGuid()), externalSettlement: proof.Task,
            externalPendingLive: () => true, externalRetry: () => proof.Task.IsCompletedSuccessfully
                ? Task.CompletedTask : Task.FromException(new IOException("Controlled external retry failure."))).WaitAsync(Deadline);
        try
        {
            var reset = await registry.ResetAsync(fence, default).WaitAsync(Deadline);
            Assert.False(reset.SettlementConfirmed);
            Assert.False(reset.PendingLiveOwner);
            Assert.Contains("cancellation callback failed", reset.Error);
            Assert.Contains("Controlled external retry failure", reset.Error);
        }
        finally
        {
            proof.TrySetResult();
            callback.Dispose();
            Assert.True((await registry.ResetAsync(registry.State().Fence, default).WaitAsync(Deadline)).SettlementConfirmed);
        }
    }
}
