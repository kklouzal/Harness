using System.Diagnostics;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TrackedFileExecutionRegistryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetOrDisposalDoesNotRetireAnInFlightCancellationCallback(bool dispose)
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 2);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var entered = NewSignal();
        var releaseCancellation = NewSignal();
        var finishExecution = NewSignal();
        var otherCallbackRan = false;
        CancellationTokenRegistration first = default;
        CancellationTokenRegistration held = default;
        var execution = registry.DispatchAsync(fence, id, async (_, token) =>
        {
            first = token.Register(() => otherCallbackRan = true);
            held = token.Register(() =>
            {
                entered.TrySetResult();
                releaseCancellation.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            });
            await finishExecution.Task;
            return Succeeded();
        }, CancellationToken.None);
        var cancellation = Task.Run(() => registry.CancelAndJoinAsync(fence, id, CancellationToken.None));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            finishExecution.TrySetResult();
            Assert.True((await execution.WaitAsync(Deadline)).ProcessSettlementConfirmed);
            if (dispose)
                await registry.DisposeAsync().AsTask().WaitAsync(Deadline);
            else
                Assert.True((await registry.ResetAsync(fence, CancellationToken.None).WaitAsync(Deadline)).SettlementConfirmed);
            Assert.False(otherCallbackRan);
        }
        finally
        {
            finishExecution.TrySetResult();
            releaseCancellation.TrySetResult();
            await cancellation.WaitAsync(Deadline);
            held.Dispose();
            first.Dispose();
        }
        Assert.True(otherCallbackRan);
    }

    [Fact]
    public async Task CancellationBeforeRegistrationFencesDelayedDispatchWithoutExecuting()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 2);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var releaseDispatch = NewSignal();
        var callbacks = 0;
        var dispatch = Task.Run(async () =>
        {
            await releaseDispatch.Task;
            return await registry.DispatchAsync(fence, id, (_, _) =>
            {
                Interlocked.Increment(ref callbacks);
                return Task.FromResult(Succeeded());
            }, CancellationToken.None);
        });
        try
        {
            var cancellation = await registry.CancelAndJoinAsync(fence, id, CancellationToken.None);
            Assert.True(cancellation.SettlementConfirmed);
            Assert.Equal(id, cancellation.ExecutionId);
            Assert.Equal(0, registry.State().Occupied);
            Assert.Equal(1, registry.State().Retained);
        }
        finally { releaseDispatch.TrySetResult(); }
        var result = await dispatch.WaitAsync(Deadline);
        Assert.Equal("cancelled", result.Status);
        Assert.True(result.ProcessSettlementConfirmed);
        Assert.Equal(fence, result.Fence);
        Assert.Equal(id, result.ExecutionId);
        Assert.Equal(0, callbacks);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task MissingCurrentIdIsNotSettlementProofAndFullCapacityCannotInventTombstone()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 1, 1);
        var fence = registry.State().Fence;
        var missing = Guid.NewGuid();
        Assert.True((await registry.CancelAndJoinAsync(fence, Guid.NewGuid(), CancellationToken.None)).SettlementConfirmed);
        var exhausted = await registry.CancelAndJoinAsync(fence, missing, CancellationToken.None);
        Assert.False(exhausted.SettlementConfirmed);
        Assert.NotNull(exhausted.Error);
        Assert.Equal(1, registry.State().Retained);
    }

    [Fact]
    public async Task DuplicateIdsNeverReplayActiveOrCompletedCommands()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 2);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var run = new ControlledRun();
        var first = registry.DispatchAsync(fence, id, run.ExecuteAsync, CancellationToken.None);
        try
        {
            await run.Entered.Task.WaitAsync(Deadline);
            AssertDispatchRejected(registry, fence, id);
            Assert.Equal(1, registry.State().Occupied);
        }
        finally { run.Release.TrySetResult(); }
        Assert.True((await first.WaitAsync(Deadline)).ProcessSettlementConfirmed);
        AssertDispatchRejected(registry, fence, id);
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(1, registry.State().Retained);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ActiveExhaustionRejectsWithoutExecutingAndReleasesOnlyAfterSettlement()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        var run = new ControlledRun();
        var first = registry.DispatchAsync(fence, Guid.NewGuid(), run.ExecuteAsync, CancellationToken.None);
        try
        {
            await run.Entered.Task.WaitAsync(Deadline);
            AssertDispatchRejected(registry, fence, Guid.NewGuid());
            Assert.Equal(1, registry.State().Occupied);
            Assert.Equal(1, registry.State().Retained);
        }
        finally { run.Release.TrySetResult(); }
        await first.WaitAsync(Deadline);
        var next = await registry.DispatchAsync(fence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
        Assert.True(next.ProcessSettlementConfirmed);
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(2, registry.State().Retained);
    }

    [Fact]
    public async Task RetainedExhaustionRequiresSuccessfulFencedResetAndThenAllowsIdReuse()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 2, 1);
        var oldFence = registry.State().Fence;
        var id = Guid.NewGuid();
        await registry.DispatchAsync(oldFence, id, (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
        await registry.DispatchAsync(oldFence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
        AssertDispatchRejected(registry, oldFence, Guid.NewGuid());
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(2, registry.State().Retained);
        var reset = await registry.ResetAsync(oldFence, CancellationToken.None).WaitAsync(Deadline);
        Assert.True(reset.SettlementConfirmed);
        Assert.Equal(oldFence.Generation + 1, reset.Fence.Generation);
        Assert.Equal(0, registry.State().Retained);
        AssertDispatchRejected(registry, oldFence, Guid.NewGuid());
        Assert.True((await registry.DispatchAsync(reset.Fence, id, (_, _) => Task.FromResult(Succeeded()), CancellationToken.None)).ProcessSettlementConfirmed);
    }

    [Fact]
    public async Task DelayedOldGenerationDispatchCannotStartAfterSuccessfulReset()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var oldFence = registry.State().Fence;
        var releaseDispatch = NewSignal();
        var callbacks = 0;
        var delayed = Task.Run(async () =>
        {
            await releaseDispatch.Task;
            return await registry.DispatchAsync(oldFence, Guid.NewGuid(), (_, _) =>
            {
                Interlocked.Increment(ref callbacks);
                return Task.FromResult(Succeeded());
            }, CancellationToken.None);
        });
        try
        {
            var reset = await registry.ResetAsync(oldFence, CancellationToken.None).WaitAsync(Deadline);
            Assert.True(reset.SettlementConfirmed);
            Assert.Equal(oldFence.Generation + 1, reset.Fence.Generation);
        }
        finally { releaseDispatch.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayed.WaitAsync(Deadline));
        Assert.Equal(0, callbacks);
        Assert.Equal(0, registry.State().Retained);
    }

    [Fact]
    public async Task ResetFencesBeforeJoiningAndOldGenerationAbsenceIsNotProofWhileDraining()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 2);
        var oldFence = registry.State().Fence;
        var run = new ControlledRun();
        var execution = registry.DispatchAsync(oldFence, Guid.NewGuid(), run.ExecuteAsync, CancellationToken.None);
        var reset = registry.ResetAsync(oldFence, CancellationToken.None);
        try
        {
            await run.CancellationRequested.Task.WaitAsync(Deadline);
            var draining = registry.State();
            Assert.True(draining.Resetting);
            Assert.Equal(oldFence.Generation + 1, draining.Fence.Generation);
            Assert.Equal(1, draining.Occupied);
            AssertDispatchRejected(registry, oldFence, Guid.NewGuid());
            AssertDispatchRejected(registry, draining.Fence, Guid.NewGuid());
            Assert.False((await registry.CancelAndJoinAsync(oldFence, Guid.NewGuid(), CancellationToken.None)).SettlementConfirmed);
            Assert.False(reset.IsCompleted);
        }
        finally { run.Release.TrySetResult(); }
        Assert.True((await execution.WaitAsync(Deadline)).ProcessSettlementConfirmed);
        Assert.True((await reset.WaitAsync(Deadline)).SettlementConfirmed);
        Assert.False(registry.State().Resetting);
        Assert.Equal(0, registry.State().Occupied);
        Assert.True((await registry.CancelAndJoinAsync(oldFence, Guid.NewGuid(), CancellationToken.None)).SettlementConfirmed);
    }

    [Fact]
    public async Task ResetCannotDiscardAnAcknowledgedCurrentGenerationCancellationFence()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 2);
        var oldFence = registry.State().Fence;
        var draining = new ControlledRun();
        var oldExecution = registry.DispatchAsync(oldFence, Guid.NewGuid(), draining.ExecuteAsync, CancellationToken.None);
        var reset = registry.ResetAsync(oldFence, CancellationToken.None);
        var releaseDispatch = NewSignal();
        Task<ExecFileResult>? delayedDispatch = null;
        ExecFileControlResult? cancellation = null;
        var callbacks = 0;
        try
        {
            await draining.CancellationRequested.Task.WaitAsync(Deadline);
            var current = registry.State();
            Assert.True(current.Resetting);
            Assert.Equal(oldFence.Generation + 1, current.Fence.Generation);
            var id = Guid.NewGuid();
            delayedDispatch = Task.Run(async () =>
            {
                await releaseDispatch.Task;
                return await registry.DispatchAsync(current.Fence, id, (_, _) =>
                {
                    Interlocked.Increment(ref callbacks);
                    return Task.FromResult(Succeeded());
                }, CancellationToken.None);
            });
            cancellation = await registry.CancelAndJoinAsync(current.Fence, id, CancellationToken.None);
            if (!cancellation.SettlementConfirmed) Assert.NotNull(cancellation.Error);
            draining.Release.TrySetResult();
            await oldExecution.WaitAsync(Deadline);
            Assert.True((await reset.WaitAsync(Deadline)).SettlementConfirmed);
            releaseDispatch.TrySetResult();
            var dispatched = await delayedDispatch.WaitAsync(Deadline);
            if (cancellation.SettlementConfirmed)
            {
                // A retained ACK is an irrevocable same-generation cancellation.
                Assert.Equal("cancelled", dispatched.Status);
                Assert.Equal(0, callbacks);
            }
            else
            {
                // Explicit uncertainty during reset grants no cancellation proof;
                // a later dispatch may run only because no ACK was issued.
                Assert.Equal("succeeded", dispatched.Status);
                Assert.Equal(1, callbacks);
            }
            Assert.True(dispatched.ProcessSettlementConfirmed);
        }
        finally
        {
            draining.Release.TrySetResult();
            await oldExecution.WaitAsync(Deadline);
            await reset.WaitAsync(Deadline);
            releaseDispatch.TrySetResult();
            if (delayedDispatch is not null)
                await Record.ExceptionAsync(() => delayedDispatch.WaitAsync(Deadline));
        }
    }

    [Fact]
    public async Task CallerCancellationWhileJoiningDoesNotReleaseOwnedExecution()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        using var caller = new CancellationTokenSource();
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var run = new ControlledRun();
        var execution = registry.DispatchAsync(fence, id, run.ExecuteAsync, CancellationToken.None);
        var joining = registry.CancelAndJoinAsync(fence, id, caller.Token);
        try
        {
            await run.CancellationRequested.Task.WaitAsync(Deadline);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joining);
            Assert.Equal(1, registry.State().Occupied);
            Assert.Equal(1, registry.State().Occupied);
            AssertDispatchRejected(registry, fence, Guid.NewGuid());
        }
        finally { run.Release.TrySetResult(); }
        await execution.WaitAsync(Deadline);
        Assert.True((await registry.CancelAndJoinAsync(fence, id, CancellationToken.None)).SettlementConfirmed);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task CallerCancellationDoesNotCancelOwnedResetOrReopenDispatch()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        using var caller = new CancellationTokenSource();
        var oldFence = registry.State().Fence;
        var run = new ControlledRun();
        var execution = registry.DispatchAsync(oldFence, Guid.NewGuid(), run.ExecuteAsync, CancellationToken.None);
        var callerReset = registry.ResetAsync(oldFence, caller.Token);
        Task<ExecFileControlResult>? sharedReset = null;
        try
        {
            await run.CancellationRequested.Task.WaitAsync(Deadline);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerReset);
            var draining = registry.State();
            Assert.True(draining.Resetting);
            AssertDispatchRejected(registry, draining.Fence, Guid.NewGuid());
            sharedReset = registry.ResetAsync(draining.Fence, CancellationToken.None);
            Assert.False(sharedReset.IsCompleted);
        }
        finally { run.Release.TrySetResult(); }
        await execution.WaitAsync(Deadline);
        Assert.True((await sharedReset!.WaitAsync(Deadline)).SettlementConfirmed);
        Assert.False(registry.State().Resetting);
        Assert.Equal(oldFence.Generation + 1, registry.State().Fence.Generation);
    }

    [Fact]
    public async Task UnconfirmedOwnerQuarantinesCapacityAndFailedResetStaysClosedUntilProof()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        FileProcessOwner? owner = null;
        var id = Guid.NewGuid();
        var result = await registry.DispatchAsync(fence, id, (process, _) =>
        {
            owner = process;
            process.Starting();
            return Task.FromResult(Succeeded());
        }, CancellationToken.None);
        try
        {
            Assert.False(result.ProcessSettlementConfirmed);
            Assert.Equal(1, registry.State().Occupied);
            Assert.Equal(1, registry.State().Occupied);
            AssertDispatchRejected(registry, fence, Guid.NewGuid());
            Assert.False((await registry.CancelAndJoinAsync(fence, id, CancellationToken.None)).SettlementConfirmed);
            var failed = await registry.ResetAsync(fence, CancellationToken.None).WaitAsync(Deadline);
            Assert.False(failed.SettlementConfirmed);
            Assert.NotNull(failed.Error);
            Assert.True(registry.State().Resetting);
            Assert.Equal(1, registry.State().Occupied);
            Assert.Equal(1, registry.State().Retained);
            AssertDispatchRejected(registry, failed.Fence, Guid.NewGuid());
        }
        finally
        {
            owner!.Started(false); // No process was launched; resolve the simulated in-progress start.
            Assert.True((await registry.ResetAsync(registry.State().Fence, CancellationToken.None).WaitAsync(Deadline)).SettlementConfirmed);
        }
        Assert.False(registry.State().Resetting);
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(0, registry.State().Retained);
    }

    [Fact]
    public async Task FailedDisposalCannotTurnUnconfirmedOwnerIntoInFlightCancellationProof()
    {
        var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var entered = NewSignal();
        var cancelled = NewSignal();
        var release = NewSignal();
        FileProcessOwner? owner = null;
        WaitHandle? cancellationHandle = null;
        var execution = registry.DispatchAsync(fence, id, async (process, token) =>
        {
            owner = process;
            process.Starting();
            cancellationHandle = token.WaitHandle; // Borrowed handle remains owned by the entry's CTS.
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            return new ExecFileResult("cancelled", null, null, 0, 0);
        }, CancellationToken.None);
        Task<ExecFileControlResult>? joining = null;
        Task? disposal = null;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            joining = registry.CancelAndJoinAsync(fence, id, CancellationToken.None);
            await cancelled.Task.WaitAsync(Deadline); // Cleanup has passed validation before registry disposal.
            Assert.False(joining.IsCompleted);
            disposal = registry.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            release.TrySetResult();
            Assert.False((await execution.WaitAsync(Deadline)).ProcessSettlementConfirmed);
            await Assert.ThrowsAsync<InvalidOperationException>(() => disposal.WaitAsync(Deadline));
            var cleanup = await joining.WaitAsync(Deadline);
            Assert.False(cleanup.SettlementConfirmed);
            Assert.NotNull(cleanup.Error);
            Assert.Equal(1, registry.State().Occupied);
            Assert.Equal(1, registry.State().Retained);
            Assert.True(registry.State().Resetting);
            Assert.NotNull(owner);
            Assert.False(owner.ConfirmSettlement());
            Assert.Throws<InvalidOperationException>(() => owner.Dispose()); // Failed disposal cannot manufacture proof.
            Assert.False(owner.ConfirmSettlement());
            Assert.NotNull(cancellationHandle);
            Assert.False(cancellationHandle.SafeWaitHandle.IsClosed);
            Assert.Throws<ObjectDisposedException>(() =>
            {
                _ = registry.DispatchAsync(fence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
            });
        }
        finally
        {
            release.TrySetResult();
            await execution.WaitAsync(Deadline);
            owner!.Started(false); // Independently resolve the simulated start: no process was launched.
            if (joining is not null) await joining.WaitAsync(Deadline);
            if (disposal is not null) await Record.ExceptionAsync(() => disposal.WaitAsync(Deadline));
            await registry.DisposeAsync(); // Retry may release retained resources only after the new proof.
        }
        Assert.True(cancellationHandle!.SafeWaitHandle.IsClosed);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ProofArtifactFailureCompletesReceiptAndClosedRecoveryRetriesWithoutReplayingCommand()
    {
        var proofPath = typeof(FileProcessOwner).GetField("_proofPath",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var processReference = typeof(FileProcessOwner).GetField("_process",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(proofPath);
        Assert.NotNull(processReference);
        var artifact = Directory.CreateTempSubdirectory("harness-proof-artifact-fixture-");
        var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        using var process = new System.Diagnostics.Process(); // Never started: no child or live runtime is involved.
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var callbacks = 0;
        FileProcessOwner? owner = null;
        try
        {
            var completion = registry.DispatchAsync(fence, id, (owned, _) =>
            {
                Interlocked.Increment(ref callbacks);
                owner = owned;
                Assert.Null(owned.Prepare(process, trusted: false));
                // The one private fault injection is a test-owned directory:
                // File.Delete must fail without touching production control paths.
                proofPath.SetValue(owned, artifact.FullName);
                return Task.FromResult(Succeeded() with { OutputDrainConfirmed = true });
            }, CancellationToken.None);
            var receipt = await completion.WaitAsync(Deadline);
            Assert.Equal("execution_failed", receipt.Status);
            Assert.Null(receipt.ExitCode);
            Assert.True(receipt.ProcessSettlementConfirmed);
            Assert.True(receipt.OutputDrainConfirmed);
            Assert.Equal(fence, receipt.Fence);
            Assert.Equal(id, receipt.ExecutionId);
            Assert.NotNull(receipt.Error);
            Assert.Contains("proof artifact cleanup failed", receipt.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(artifact.FullName, receipt.Error, StringComparison.Ordinal);
            Assert.NotNull(owner);
            Assert.True(owner.ConfirmSettlement());
            Assert.Equal(artifact.FullName, proofPath.GetValue(owner));
            Assert.Null(processReference.GetValue(owner));
            Assert.Equal(0, registry.State().Occupied);
            Assert.Equal(1, registry.State().Retained);
            AssertDispatchRejected(registry, fence, id);
            Assert.True((await registry.CancelAndJoinAsync(fence, id, CancellationToken.None)).SettlementConfirmed);

            var failedReset = await registry.ResetAsync(fence, CancellationToken.None).WaitAsync(Deadline);
            Assert.False(failedReset.SettlementConfirmed);
            Assert.NotNull(failedReset.Error);
            Assert.DoesNotContain(artifact.FullName, failedReset.Error, StringComparison.Ordinal);
            Assert.True(registry.State().Resetting);
            Assert.Equal(1, registry.State().Retained);
            Assert.Equal(artifact.FullName, proofPath.GetValue(owner));
            AssertDispatchRejected(registry, failedReset.Fence, Guid.NewGuid());
            Assert.Equal(1, callbacks);

            Directory.Delete(artifact.FullName); // Only this fixture's owned, empty directory.
            var recovered = await registry.ResetAsync(failedReset.Fence, CancellationToken.None).WaitAsync(Deadline);
            Assert.True(recovered.SettlementConfirmed);
            Assert.False(registry.State().Resetting);
            Assert.Equal(0, registry.State().Retained);
            Assert.Null(proofPath.GetValue(owner));
            Assert.True(owner.ConfirmSettlement());
            AssertDispatchRejected(registry, fence, id);
            Assert.Equal(1, callbacks);
        }
        finally
        {
            if (Directory.Exists(artifact.FullName)) Directory.Delete(artifact.FullName);
            await registry.DisposeAsync().AsTask().WaitAsync(Deadline);
        }
    }

    [Fact]
    public async Task RuntimeLifetimeCancellationIsOwnedAndJoinsBeforeReleasingCapacity()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        using var lifetime = new CancellationTokenSource();
        var fence = registry.State().Fence;
        var run = new ControlledRun();
        var execution = registry.DispatchAsync(fence, Guid.NewGuid(), run.ExecuteAsync, lifetime.Token);
        try
        {
            await run.Entered.Task.WaitAsync(Deadline);
            lifetime.Cancel();
            await run.CancellationRequested.Task.WaitAsync(Deadline);
            Assert.Equal(1, registry.State().Occupied);
            Assert.False(execution.IsCompleted);
        }
        finally { run.Release.TrySetResult(); }
        var result = await execution.WaitAsync(Deadline);
        Assert.Equal("cancelled", result.Status);
        Assert.True(result.ProcessSettlementConfirmed);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ThrowingCancellationCallbackDoesNotReplaceOwnedJoinOrLeakRawDiagnostic()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var run = new ControlledRun(throwOnCancellation: true);
        var execution = registry.DispatchAsync(fence, id, run.ExecuteAsync, CancellationToken.None);
        var joining = registry.CancelAndJoinAsync(fence, id, CancellationToken.None);
        try
        {
            await run.CancellationRequested.Task.WaitAsync(Deadline);
            Assert.False(joining.IsCompleted);
            Assert.Equal(1, registry.State().Occupied);
        }
        finally { run.Release.TrySetResult(); }
        Assert.True((await execution.WaitAsync(Deadline)).ProcessSettlementConfirmed);
        var result = await joining.WaitAsync(Deadline);
        Assert.True(result.SettlementConfirmed);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("private callback payload", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ResetRequestsEveryCancellationEvenAfterAnotherCallbackThrows()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 2);
        var fence = registry.State().Fence;
        var first = new ControlledRun(throwOnCancellation: true);
        var second = new ControlledRun(throwOnCancellation: true);
        var firstExecution = registry.DispatchAsync(fence, Guid.NewGuid(), first.ExecuteAsync, CancellationToken.None);
        var secondExecution = registry.DispatchAsync(fence, Guid.NewGuid(), second.ExecuteAsync, CancellationToken.None);
        var reset = registry.ResetAsync(fence, CancellationToken.None);
        try
        {
            // This assertion is independent of dictionary enumeration order:
            // whichever callback runs first must not prevent the other's cancel.
            await Task.WhenAll(first.CancellationRequested.Task, second.CancellationRequested.Task).WaitAsync(Deadline);
            Assert.True(registry.State().Resetting);
            Assert.Equal(2, registry.State().Occupied);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
        }
        await Task.WhenAll(firstExecution, secondExecution).WaitAsync(Deadline);
        var result = await reset.WaitAsync(Deadline);
        Assert.True(result.SettlementConfirmed);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("private callback payload", result.Error, StringComparison.Ordinal);
        Assert.False(registry.State().Resetting);
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(0, registry.State().Retained);
    }

    [Fact]
    public async Task ConcurrentCancelCompletionAndResetDoNotDisposeCancellationOwnershipPrematurely()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        for (var iteration = 0; iteration < 32; iteration++)
        {
            var fence = registry.State().Fence;
            var id = Guid.NewGuid();
            var run = new ControlledRun();
            var execution = registry.DispatchAsync(fence, id, run.ExecuteAsync, CancellationToken.None);
            var cancel = Task.Run(() => registry.CancelAndJoinAsync(fence, id, CancellationToken.None));
            var reset = registry.ResetAsync(fence, CancellationToken.None);
            run.Release.TrySetResult();
            var results = await Task.WhenAll(cancel, reset).WaitAsync(Deadline);
            Assert.All(results, result => Assert.True(result.SettlementConfirmed));
            Assert.True((await execution.WaitAsync(Deadline)).ProcessSettlementConfirmed);
            Assert.Equal(0, registry.State().Occupied);
            Assert.Equal(0, registry.State().Retained);
        }
    }

    [Fact]
    public async Task ForeignAndFutureFencesCannotDispatchCancelOrReset()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        var invalid = new[] { fence with { RuntimeInstanceId = Guid.NewGuid() }, fence with { Generation = 1 }, fence with { Generation = -1 } };
        foreach (var rejected in invalid)
        {
            AssertDispatchRejected(registry, rejected, Guid.NewGuid());
            await Assert.ThrowsAsync<InvalidOperationException>(() => registry.CancelAndJoinAsync(rejected, Guid.NewGuid(), CancellationToken.None));
            Assert.Throws<InvalidOperationException>(() => { _ = registry.ResetAsync(rejected, CancellationToken.None); });
        }
        Assert.Equal(0, registry.State().Retained);
        Assert.Equal(fence, registry.State().Fence);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(65_537, 1)]
    [InlineData(1, 0)]
    [InlineData(64, 33)]
    [InlineData(1, 2)]
    public void InvalidCapacityFailsBeforeAnyExecution(int retained, int active)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TrackedFileExecutionRegistry(Guid.NewGuid(), retained, active));
    }

    [Fact]
    public async Task EmptyExecutionIdCannotAcquireTrackingOrCancellationProof()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        Assert.Throws<ArgumentException>(() =>
        {
            _ = registry.DispatchAsync(fence, Guid.Empty, (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
        });
        await Assert.ThrowsAsync<ArgumentException>(() => registry.CancelAndJoinAsync(fence, Guid.Empty, CancellationToken.None));
        Assert.Equal(0, registry.State().Retained);
    }

    // A start can throw before or after a child exists. Without one nothing ran and the slot is free at once; with one it is
    // held until the child is stopped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartThatThrowsHoldsItsSlotOnlyWhileAChildExists(bool childExists)
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 4, 1);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var result = await registry.DispatchAsync(fence, id, (owner, _) =>
        {
            var process = new Process
            {
                StartInfo = new(childExists ? "/usr/bin/sleep" : "/nonexistent/launcher")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = childExists ? new FailingDecoderEncoding() : null,
                    ArgumentList = { "60" }
                }
            };
            owner.Prepare(process, trusted: false);
            owner.Start();
            return Task.FromResult(Succeeded());
        }, CancellationToken.None).WaitAsync(Deadline);
        Assert.Equal(("execution_failed", !childExists), (result.Status, result.ProcessSettlementConfirmed));
        Assert.Equal(childExists ? 1 : 0, registry.State().Occupied);
        Assert.True((await registry.CancelAndJoinAsync(fence, id, CancellationToken.None)).SettlementConfirmed);
        Assert.Equal(0, registry.State().Occupied);
    }

    // The bound of the production registry, reached several times over, with a command that runs through all of it.
    [Theory]
    [InlineData(8, 200)]
    [InlineData(65_536, 200_000)]
    public async Task NumberedRequestsNeverExhaustTheRegistryAndNeverForgetUnsettledWork(int capacity, int commands)
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), capacity, 2);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var run = new ControlledRun();
        var held = registry.DispatchAsync(fence, id, run.ExecuteAsync, CancellationToken.None, request: Number(fence, 1));
        for (var number = 2; number < commands; number++)
        {
            // Every third ID is only ever cancelled, as when its dispatch never arrives.
            if (number % 3 == 0)
                Assert.True((await registry.CancelAndJoinAsync(fence, Guid.NewGuid(), CancellationToken.None, Number(fence, number))).SettlementConfirmed);
            else
                Assert.True((await registry.DispatchAsync(fence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()),
                    CancellationToken.None, request: Number(fence, number))).ProcessSettlementConfirmed);
            Assert.True(registry.State().Retained < capacity);
        }
        Assert.False(held.IsCompleted);
        Assert.Equal(1, registry.State().Occupied);
        AssertDispatchRejected(registry, fence, id, Number(fence, commands));
        var cancellation = registry.CancelAndJoinAsync(fence, id, CancellationToken.None, Number(fence, commands + 1));
        await run.CancellationRequested.Task.WaitAsync(Deadline);
        Assert.False(cancellation.IsCompleted);
        run.Release.TrySetResult();
        Assert.True((await cancellation.WaitAsync(Deadline)).SettlementConfirmed);
        Assert.True((await held.WaitAsync(Deadline)).ProcessSettlementConfirmed);
        Assert.Equal(0, registry.State().Occupied);
        Assert.Equal(fence, registry.State().Fence);
    }

    [Fact]
    public async Task ALateOrDuplicateDispatchOfAForgottenCommandNeverRuns()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 8, 2);
        var fence = registry.State().Fence;
        var (completed, cancelled) = (Guid.NewGuid(), Guid.NewGuid());
        await registry.DispatchAsync(fence, completed, (_, _) => Task.FromResult(Succeeded()), CancellationToken.None, request: Number(fence, 1));
        // The dispatch of the second ID (2) is still on its way when its cancellation (3) arrives.
        Assert.True((await registry.CancelAndJoinAsync(fence, cancelled, CancellationToken.None, Number(fence, 3))).SettlementConfirmed);
        AssertDispatchRejected(registry, fence, completed, Number(fence, 1));
        Assert.Equal("cancelled", (await registry.DispatchAsync(fence, cancelled,
            (_, _) => throw new Xunit.Sdk.XunitException("A cancelled command ran."), CancellationToken.None, request: Number(fence, 2))).Status);

        await SettleAsync(registry, fence, 4, 20);
        AssertLate(registry, fence, completed, Number(fence, 1));
        AssertLate(registry, fence, cancelled, Number(fence, 2));
        AssertLate(registry, fence, Guid.NewGuid(), null);
        // Cancelling a forgotten command again confirms what was proved before it was forgotten, and opens nothing.
        Assert.True((await registry.CancelAndJoinAsync(fence, completed, CancellationToken.None, Number(fence, 21))).SettlementConfirmed);
        AssertLate(registry, fence, completed, Number(fence, 1));
    }

    [Fact]
    public async Task ARequestNumberCountsOnlyWithinItsGeneration()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 8, 2);
        var old = registry.State().Fence;
        await SettleAsync(registry, old, 1_000, 1_020);
        AssertLate(registry, old, Guid.NewGuid(), Number(old, 1));
        var fence = (await registry.ResetAsync(old, CancellationToken.None).WaitAsync(Deadline)).Fence;
        // A new server numbers from one again. A close its predecessor sent late must not make those numbers look old.
        await registry.CloseForegroundScopeAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None, Number(old, 1_000_000));
        await SettleAsync(registry, fence, 1, 20);
        AssertDispatchRejected(registry, old, Guid.NewGuid(), Number(old, 1_000_001));
    }

    [Fact]
    public async Task ACommandWhoseCleanupIsUnfinishedIsKeptUntilItCanBeRetired()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 8, 2);
        var fence = registry.State().Fence;
        var id = Guid.NewGuid();
        var release = NewSignal();
        Task? cleanup = null;
        var receipt = await registry.DispatchAsync(fence, id, (owner, _) =>
        {
            cleanup = owner.RetryCleanupAsync();
            return Task.FromResult(Succeeded());
        }, CancellationToken.None, externalSettlement: Task.CompletedTask, externalRetry: () => release.Task, request: Number(fence, 1));
        Assert.True(receipt.ProcessSettlementConfirmed);
        try
        {
            await SettleAsync(registry, fence, 2, 40);
            var kept = await registry.CancelAndJoinAsync(fence, id, CancellationToken.None, Number(fence, 41));
            Assert.True(kept.SettlementConfirmed);
            Assert.NotNull(kept.Error);
        }
        finally
        {
            release.TrySetResult();
            await cleanup!.WaitAsync(Deadline);
        }
    }

    // A server that does not number its requests: nothing is forgotten, and the full registry says so.
    [Fact]
    public async Task UnnumberedRequestsKeepEveryRecordUntilAReset()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 8, 2);
        var fence = registry.State().Fence;
        var first = Guid.NewGuid();
        await registry.DispatchAsync(fence, first, (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
        for (var index = 1; index < 8; index++)
            await registry.DispatchAsync(fence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()), CancellationToken.None);
        Assert.Equal(registry.State().Capacity, registry.State().Retained);
        var refusal = Assert.Throws<InvalidOperationException>(() => { _ = registry.DispatchAsync(fence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()), CancellationToken.None); });
        Assert.Equal(ForegroundExecutionScope.ExhaustedCommandError, refusal.Message);
        AssertDispatchRejected(registry, fence, first);
        Assert.Equal(8, registry.State().Retained);
    }

    [Theory]
    [InlineData("")]
    [InlineData("7")]
    [InlineData("7/")]
    [InlineData("7/-1")]
    [InlineData("7/1/2")]
    [InlineData("7/ 1")]
    [InlineData("7/9223372036854775808")]
    public void AMalformedRequestNumberIsRefused(string value)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        Assert.Null(ExecRequestNumber.Read(context));
        context.Request.Headers[ExecRequestNumber.Header] = new ExecRequestNumber(7, 42).ToString();
        Assert.Equal(new ExecRequestNumber(7, 42), ExecRequestNumber.Read(context));
        context.Request.Headers[ExecRequestNumber.Header] = value;
        Assert.Throws<ArgumentException>(() => ExecRequestNumber.Read(context));
    }

    private static ExecRequestNumber Number(ExecFileFence fence, long value) => new(fence.Generation, value);

    private static async Task SettleAsync(TrackedFileExecutionRegistry registry, ExecFileFence fence, int from, int through)
    {
        for (var number = from; number <= through; number++)
            Assert.True((await registry.DispatchAsync(fence, Guid.NewGuid(), (_, _) => Task.FromResult(Succeeded()),
                CancellationToken.None, request: Number(fence, number))).ProcessSettlementConfirmed);
    }

    private static void AssertLate(TrackedFileExecutionRegistry registry, ExecFileFence fence, Guid id, ExecRequestNumber? request) =>
        Assert.Equal(ForegroundExecutionScope.LateCommandError, AssertDispatchRejected(registry, fence, id, request).Message);

    private sealed class FailingDecoderEncoding : UTF8Encoding
    {
        public override Decoder GetDecoder() => throw new IOException("Synthetic failure after the child started.");
    }

    private static InvalidOperationException AssertDispatchRejected(TrackedFileExecutionRegistry registry, ExecFileFence fence, Guid id,
        ExecRequestNumber? request = null) =>
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = registry.DispatchAsync(fence, id, (_, _) => throw new Xunit.Sdk.XunitException("Rejected dispatch executed a callback."),
                CancellationToken.None, request: request);
        });

    private static ExecFileResult Succeeded() => new("succeeded", 0, null, 0, 0);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ControlledRun(bool throwOnCancellation = false)
    {
        internal readonly TaskCompletionSource Entered = NewSignal();
        internal readonly TaskCompletionSource CancellationRequested = NewSignal();
        internal readonly TaskCompletionSource Release = NewSignal();

        internal async Task<ExecFileResult> ExecuteAsync(FileProcessOwner _, CancellationToken token)
        {
            using var registration = token.Register(() =>
            {
                CancellationRequested.TrySetResult();
                if (throwOnCancellation) throw new InvalidOperationException("private callback payload");
            });
            Entered.TrySetResult();
            await Release.Task;
            return token.IsCancellationRequested ? new("cancelled", null, null, 0, 0) : Succeeded();
        }
    }
}
