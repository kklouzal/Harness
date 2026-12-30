using Xunit;
using FakePods = Harness.Server.Tests.OwnerRuntimeCoordinatorPostgreSqlTests.FakePods;

namespace Harness.Server.Tests;

/// <summary>What `harness doctor` asks the server: whether an account's Pod can start, without touching one that runs.</summary>
public sealed class ExecutionCheckCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("harness-execution-check-").FullName;
    private readonly FakePods _pods = new();
    private readonly Guid _probe = Guid.NewGuid();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ExecutionCheckCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "users"));
        File.WriteAllText(Path.Combine(_root, OwnerRuntimeSettings.BackingMarkerName), "");
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    private OwnerRuntimeSettings Settings => new("harness-execution", "node", "e", "n", "/h/w", "/h/n", "/h/c", "/h/t", _root, _root,
        Path.Combine(_root, "control"), 4, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

    private Task<string> CheckAsync() =>
        ExecutionCheckCommand.RunAsync(Settings, new OwnerRuntimeFiles(Settings), _pods, TimeProvider.System, _probe, Token);

    [Fact]
    public async Task ARunningAccountsPodAnswersItAndIsLeftAlone()
    {
        var owner = Guid.NewGuid();
        await _pods.CreatePodAsync(owner, Guid.NewGuid(), Token);
        Assert.Equal("an account's execution container is running", await CheckAsync());
        Assert.Equal((1, 0), (_pods.Creates, _pods.Deletes.Count));
        Assert.False(Directory.Exists(Settings.ServerOwnerRoot(_probe)));
    }

    [Fact]
    public async Task WithNoneRunningARealOneStartsForTheProbeAndIsRemoved()
    {
        Assert.Equal("an account's execution container starts", await CheckAsync());
        Assert.Equal((1, 1), (_pods.Creates, _pods.Deletes.Count));
        Assert.Empty(_pods.Pods);
        // It needs the namespace's network policy, as every account's does, and its control files go with it.
        Assert.Equal(_probe, Assert.Single(_pods.Policies).Owner);
        Assert.Empty(new OwnerRuntimeFiles(Settings).ControlLeafGenerations(_probe));
    }

    [Fact]
    public async Task AStartTheServersSweepInterruptedIsTriedOnceMore()
    {
        _pods.AllRunningOnCreate = false;
        var check = CheckAsync();
        await _pods.Created.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        _pods.AllRunningOnCreate = true;
        var files = new OwnerRuntimeFiles(Settings);
        files.RemoveStaleControlLeaves(_probe, new HashSet<Guid>());
        Assert.Equal("an account's execution container starts", await check);
        Assert.Equal((2, 2), (_pods.Creates, _pods.Deletes.Count));
    }

    [Fact]
    public async Task WhyNoneStartsIsSaidAndNothingStays()
    {
        _pods.AllRunningOnCreate = false;
        Assert.Contains("does not start", (await Assert.ThrowsAsync<InvalidOperationException>(CheckAsync)).Message, StringComparison.Ordinal);
        _pods.ExitOneComponentOnCreate = true;
        Assert.Contains("exits when it starts", (await Assert.ThrowsAsync<InvalidOperationException>(CheckAsync)).Message, StringComparison.Ordinal);
        Assert.Empty(_pods.Pods);
        _pods.FailPolicy = true;
        Assert.Equal("Cilium refused it.", (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(CheckAsync)).Message);
        Assert.Equal(2, _pods.Creates);
        File.Delete(Path.Combine(_root, OwnerRuntimeSettings.BackingMarkerName));
        Assert.Contains("storage is not available", (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(CheckAsync)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData()]
    [InlineData("not-an-id")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task TheCallerNamesTheProbesAccount(params string[] arguments) =>
        Assert.Equal(64, await ExecutionCheckCommand.RunAsync([ExecutionCheckCommand.Check, .. arguments]));
}
