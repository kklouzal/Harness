using Xunit;

namespace Harness.Server.Tests;

public sealed class ForegroundExecutionRegistryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ExecFileResult Success() => new("succeeded", 0, null, 0, 0);

    [Fact]
    public async Task CloseFencesLateDispatchBeforeAnyCommandRuns()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var called = false;
        Assert.Equal(0, await registry.CloseForegroundScopeAsync(scope.AgentId, scope.RunId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DispatchAsync(registry.State().Fence,
            Guid.NewGuid(), (_, _) => { called = true; return Task.FromResult(Success()); }, default, scope));
        Assert.False(called);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ARunStaysClosedAfterItsFenceIsForgottenAndClosingNeverRunsOut()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 8, 1);
        var fence = registry.State().Fence;
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        Task<ExecFileResult> Start(ForegroundExecutionScope selected, long number) => registry.DispatchAsync(fence, Guid.NewGuid(),
            (_, _) => Task.FromResult(Success()), default, selected, request: new(fence.Generation, number));

        // Two starts of the run (1 and 2) are still on their way when its close (3) arrives.
        await registry.CloseForegroundScopeAsync(scope.AgentId, scope.RunId, default, new(fence.Generation, 3));
        Assert.Equal(ForegroundExecutionScope.ClosedCommandError, (await Assert.ThrowsAsync<InvalidOperationException>(() => Start(scope, 1))).Message);
        for (var number = 4; number < 200; number += 2)
        {
            var other = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
            Assert.True((await Start(other, number)).ProcessSettlementConfirmed);
            await registry.CloseForegroundScopeAsync(other.AgentId, other.RunId, default, new(fence.Generation, number + 1));
            Assert.Equal(ForegroundExecutionScope.ClosedCommandError, (await Assert.ThrowsAsync<InvalidOperationException>(() => Start(other, number))).Message);
        }
        Assert.Equal(ForegroundExecutionScope.LateCommandError, (await Assert.ThrowsAsync<InvalidOperationException>(() => Start(scope, 1))).Message);
        Assert.Equal(ForegroundExecutionScope.LateCommandError, Assert.Throws<InvalidOperationException>(() =>
            registry.ValidateForegroundScope(fence, scope.AgentId, scope.RunId, new(fence.Generation, 2))).Message);
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task ScopedCleanupJoinsOnlyOwnedForegroundAndLeavesBackgroundRunning()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var other = new ForegroundExecutionScope(scope.AgentId, Guid.NewGuid());
        var release = Signal();
        var owned = registry.DispatchAsync(registry.State().Fence, Guid.NewGuid(), async (_, token) =>
        { await Task.Delay(Timeout.InfiniteTimeSpan, token); return Success(); }, default, scope);
        var background = registry.DispatchAsync(registry.State().Fence, Guid.NewGuid(), async (_, _) =>
        { await release.Task; return Success(); }, default);
        var unrelated = registry.DispatchAsync(registry.State().Fence, Guid.NewGuid(), async (_, _) =>
        { await release.Task; return Success(); }, default, other);
        try
        {
            Assert.Equal(1, await registry.CloseForegroundScopeAsync(scope.AgentId, scope.RunId, default).WaitAsync(Deadline));
            var receipt = await owned.WaitAsync(Deadline);
            Assert.Equal("cancelled", receipt.Status);
            Assert.True(receipt.ProcessSettlementConfirmed);
            Assert.False(background.IsCompleted);
            Assert.False(unrelated.IsCompleted);
            Assert.Equal(2, registry.State().Occupied);
        }
        finally { release.TrySetResult(); await Task.WhenAll(background, unrelated).WaitAsync(Deadline); }
    }

    [Fact]
    public async Task DisconnectCancelsOwnedWorkButRetainsDuplicateFenceUntilRecovery()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var id = Guid.NewGuid();
        var fence = registry.State().Fence;
        using var caller = new CancellationTokenSource();
        var work = registry.DispatchAsync(fence, id, async (_, token) =>
        { await Task.Delay(Timeout.InfiniteTimeSpan, token); return Success(); }, default, scope, caller.Token);
        caller.Cancel();
        Assert.Equal("cancelled", (await work.WaitAsync(Deadline)).Status);
        Assert.Equal(0, registry.State().Occupied);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DispatchAsync(fence, id,
            (_, _) => Task.FromResult(Success()), default, scope));
        Assert.Equal(1, await registry.CloseForegroundScopeAsync(scope.AgentId, scope.RunId, default));
        var reset = await registry.ResetAsync(fence, default).WaitAsync(Deadline);
        Assert.True(reset.SettlementConfirmed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DispatchAsync(fence, Guid.NewGuid(),
            (_, _) => Task.FromResult(Success()), default, scope));
        Assert.True((await registry.DispatchAsync(reset.Fence, id,
            (_, _) => Task.FromResult(Success()), default, scope)).ProcessSettlementConfirmed);
    }

    [Fact]
    public async Task ForegroundAndBackgroundAllowancesAreBoundedAndIndependent()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid(), 128, 1);
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var release = Signal();
        Task<ExecFileResult> Hold(ForegroundExecutionScope? selected) => registry.DispatchAsync(
            registry.State().Fence, Guid.NewGuid(), async (_, _) => { await release.Task; return Success(); }, default, selected);
        var tasks = new List<Task<ExecFileResult>>();
        try
        {
            tasks.Add(Hold(null));
            for (var i = 0; i < TrackedFileExecutionRegistry.ForegroundCapacity; i++) tasks.Add(Hold(scope));
            Assert.Equal(1 + TrackedFileExecutionRegistry.ForegroundCapacity, registry.State().Occupied);
            Assert.Equal(ForegroundExecutionScope.BusyCommandError, (await Assert.ThrowsAsync<InvalidOperationException>(() => Hold(scope))).Message);
            Assert.Equal(ForegroundExecutionScope.ExhaustedCommandError, (await Assert.ThrowsAsync<InvalidOperationException>(() => Hold(null))).Message);
            Assert.Equal(tasks.Count, registry.State().Retained);
        }
        finally { release.TrySetResult(); await Task.WhenAll(tasks).WaitAsync(Deadline); }
        Assert.Equal(0, registry.State().Occupied);
    }

    [Fact]
    public async Task AllForegroundCleanupDoesNotCancelDetachedBackground()
    {
        await using var registry = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var release = Signal();
        var background = registry.DispatchAsync(registry.State().Fence, Guid.NewGuid(), async (_, _) =>
        { await release.Task; return Success(); }, default);
        var scope = new ForegroundExecutionScope(Guid.NewGuid(), Guid.NewGuid());
        var foreground = registry.DispatchAsync(registry.State().Fence, Guid.NewGuid(), async (_, token) =>
        { await Task.Delay(Timeout.InfiniteTimeSpan, token); return Success(); }, default, scope);
        try
        {
            Assert.Equal(1, await registry.CloseAllForegroundAsync(default).WaitAsync(Deadline));
            Assert.True((await foreground).ProcessSettlementConfirmed);
            Assert.False(background.IsCompleted);
        }
        finally { release.TrySetResult(); await background.WaitAsync(Deadline); }
    }
}
