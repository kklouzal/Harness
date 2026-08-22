using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WorkspaceSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-workspaces", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ConfigurationRequiresSafeAbsoluteNonRootDirectory()
    {
        Assert.Contains("missing or empty", Assert.Throws<InvalidOperationException>(() =>
            WorkspaceSettings.FromConfiguration(new ConfigurationBuilder().Build())).Message);
        Assert.Contains("absolute path", Assert.Throws<InvalidOperationException>(() =>
            Settings("relative/path")).Message);
        Assert.Contains("filesystem root", Assert.Throws<InvalidOperationException>(() =>
            Settings(Path.GetPathRoot(Path.GetFullPath(_root))!)).Message);
    }

    [Fact]
    public void AgentWorkspaceIsStableAndUuidDerived()
    {
        var settings = Settings(_root);
        var agentId = Guid.NewGuid();
        var first = settings.EnsureAgentWorkspace(agentId);
        var second = settings.EnsureAgentWorkspace(agentId);

        Assert.Equal(first, second);
        Assert.Equal(agentId.ToString("D"), Path.GetFileName(first));
        Assert.True(Directory.Exists(first));
    }

    [Fact]
    public void SymlinkedWorkspaceRootAndAgentDirectoryAreAccepted()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "harness-workspace-links", Guid.NewGuid().ToString("N"));
        var realRoot = Path.Combine(testRoot, "real-root");
        var linkedRoot = Path.Combine(testRoot, "linked-root");
        Directory.CreateDirectory(realRoot);
        Directory.CreateSymbolicLink(linkedRoot, realRoot);

        try
        {
            var settings = Settings(linkedRoot);
            var ordinaryAgent = Guid.NewGuid();
            Assert.True(Directory.Exists(settings.EnsureAgentWorkspace(ordinaryAgent)));

            var linkedAgent = Guid.NewGuid();
            var agentTarget = Path.Combine(testRoot, "agent-target");
            Directory.CreateDirectory(agentTarget);
            Directory.CreateSymbolicLink(Path.Combine(realRoot, linkedAgent.ToString("D")), agentTarget);

            Assert.Equal(
                Path.Combine(linkedRoot, linkedAgent.ToString("D")),
                settings.EnsureAgentWorkspace(linkedAgent));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    private static WorkspaceSettings Settings(string root) => WorkspaceSettings.FromConfiguration(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspaces:RootPath"] = root
        }).Build());

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

public sealed class ExecToolTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "harness-exec", Guid.NewGuid().ToString("N"));

    public ExecToolTests() => Directory.CreateDirectory(_workspace);

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"command\":\"   \"}")]
    [InlineData("{\"command\":1}")]
    [InlineData("{\"command\":\"pwd\",\"extra\":true}")]
    [InlineData("{\"command\":\"pwd\",\"command\":\"ls\"}")]
    [InlineData("not-json")]
    public void ArgumentsRejectMalformedOrNonStrictObjects(string json)
    {
        Assert.False(ExecTool.TryParseArguments(json, out var command, out var error));
        Assert.Null(command);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ArgumentsAcceptOneNonblankCommandOnly()
    {
        Assert.True(ExecTool.TryParseArguments("{\"command\":\"printf hello\"}", out var command, out var error));
        Assert.Equal("printf hello", command);
        Assert.Null(error);
    }

    [Fact]
    public void ArgumentsAcceptContractBoundaryAndRejectAnythingLonger()
    {
        var boundary = new string('x', ExecTool.MaxCommandLength);
        var excessive = boundary + "x";

        Assert.True(ExecTool.TryParseArguments(
            JsonSerializer.Serialize(new { command = boundary }), out var command, out var error));
        Assert.Equal(boundary, command);
        Assert.Null(error);

        Assert.False(ExecTool.TryParseArguments(
            JsonSerializer.Serialize(new { command = excessive }), out command, out error));
        Assert.Null(command);
        Assert.Contains(ExecTool.MaxCommandLength.ToString(), error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteUsesWorkspaceAndPreservesFilesAcrossCalls()
    {
        var first = await ExecTool.ExecuteAsync("printf persistent > state.txt; pwd", _workspace);
        var second = await ExecTool.ExecuteAsync("cat state.txt", _workspace);

        Assert.Equal("succeeded", first.Status);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(_workspace, first.Stdout.Trim());
        Assert.Equal("succeeded", second.Status);
        Assert.Equal("persistent", second.Stdout);
    }

    [Fact]
    public async Task ExecuteDistinguishesNonzeroTimeoutAndBoundsBothOutputs()
    {
        var nonzero = await ExecTool.ExecuteAsync("printf problem >&2; exit 7", _workspace);
        Assert.Equal("failed", nonzero.Status);
        Assert.Equal(7, nonzero.ExitCode);
        Assert.Equal("problem", nonzero.Stderr);

        var timedOut = await ExecTool.ExecuteAsync(
            "sleep 30 & wait",
            _workspace,
            TimeSpan.FromMilliseconds(100));
        Assert.Equal("timed_out", timedOut.Status);
        Assert.Null(timedOut.ExitCode);

        var bounded = await ExecTool.ExecuteAsync(
            "head -c 70000 /dev/zero | tr '\\0' x; head -c 70000 /dev/zero | tr '\\0' y >&2",
            _workspace);
        Assert.Equal("succeeded", bounded.Status);
        Assert.Contains("[output truncated]", bounded.Stdout, StringComparison.Ordinal);
        Assert.Contains("[output truncated]", bounded.Stderr, StringComparison.Ordinal);
        Assert.True(bounded.Stdout.Length < 70_000);
        Assert.True(bounded.Stderr.Length < 70_000);
    }

    [Fact]
    public async Task ExecuteTimesOutBackgroundChildThatKeepsInheritedPipes()
    {
        var marker = Path.Combine(_workspace, "pipe-leak-marker");
        var result = await ExecTool.ExecuteAsync(
            "(sleep 1; printf leaked > pipe-leak-marker) &",
            _workspace,
            TimeSpan.FromMilliseconds(100));

        Assert.Equal("timed_out", result.Status);
        Assert.Null(result.ExitCode);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ExecuteExternalCancellationKillsProcessGroupAndBackgroundChild()
    {
        var marker = Path.Combine(_workspace, "cancelled-leak-marker");
        using var cancellation = new CancellationTokenSource();
        var execution = ExecTool.ExecuteAsync(
            "(sleep 1; printf leaked > cancelled-leak-marker) & wait",
            _workspace,
            TimeSpan.FromSeconds(5),
            cancellation.Token);

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ExecuteFailsAndKillsRedirectedBackgroundChildAfterShellExit()
    {
        var marker = Path.Combine(_workspace, "redirected-leak-marker");
        var result = await ExecTool.ExecuteAsync(
            "(sleep 1; printf leaked > redirected-leak-marker) >/dev/null 2>&1 &",
            _workspace,
            TimeSpan.FromSeconds(5));

        Assert.Equal("execution_failed", result.Status);
        Assert.Null(result.ExitCode);
        Assert.Contains("background process", result.Error, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        Assert.False(File.Exists(marker));
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
