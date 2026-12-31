using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

// Regressions for the 2026-10-10 production tool-failure audit of exec and exec_interactive:
// rejected or failed calls must say exactly which field/value or execution mode to use next.
public sealed class ExecToolsUsabilityTests : IDisposable
{
    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "harness-exec-usability", Guid.NewGuid().ToString("N"));

    public ExecToolsUsabilityTests() => Directory.CreateDirectory(_workspace);

    [Theory]
    [InlineData("{\"command\":\"ls\",\"timeout\":5}")]
    [InlineData("{\"command\":\"ls\",\"timeout_timeout_seconds\":5}")]
    [InlineData("{\"action\":\"start\",\"command\":\"ls\"}")]
    public void ExecUnsupportedPropertyListsTheSupportedProperties(string json)
    {
        Assert.False(ExecTool.TryParseArguments(json, out _, out var error));
        Assert.Contains("unsupported property", error, StringComparison.Ordinal);
        Assert.Contains("command, background, yield, parallel, steer_on_complete, timeout_seconds", error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ExecInvalidJsonNamesTheParserPositionAndEscapingRule()
    {
        Assert.False(ExecTool.TryParseArguments("{\"command\":\"printf 'a\nb'\"}", out _, out var error));
        Assert.Contains("LineNumber", error, StringComparison.Ordinal);
        Assert.Contains("newlines", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForegroundTimeoutSaysHowToGiveTheCommandMoreTime()
    {
        var result = await ExecTool.ExecuteAsync("sleep 30", _workspace, TimeSpan.FromMilliseconds(100));

        Assert.Equal("timed_out", result.Status);
        Assert.StartsWith("Foreground command exceeded the configured 1 second timeout", result.Error,
            StringComparison.Ordinal);
        Assert.Contains("timeout_seconds", result.Error, StringComparison.Ordinal);
        Assert.Contains("background: true", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeftoverForegroundProcessesExplainBackgroundJobsAndCleanup()
    {
        var result = await ExecTool.ExecuteAsync("sleep 30 &", _workspace, TimeSpan.FromSeconds(10));

        Assert.Equal("execution_failed", result.Status);
        Assert.Contains("background: true", result.Error, StringComparison.Ordinal);
        Assert.Contains("kill", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandOutputStaysLiteralInTheModelFacingResult()
    {
        var result = await ExecTool.ExecuteAsync(
            "printf '%s' '<b>a && b</b> \"q\" é'", _workspace, TimeSpan.FromSeconds(10));

        var content = ExecTool.ProviderContent(result);

        Assert.Contains("<b>a && b</b> \\\"q\\\" é", content, StringComparison.Ordinal);
        using var parsed = System.Text.Json.JsonDocument.Parse(content);
        Assert.Equal("<b>a && b</b> \"q\" é", parsed.RootElement.GetProperty("stdout").GetString());
    }

    [Theory]
    [InlineData("{\"action\":\"send\",\"input\":\"ls\"}")]
    [InlineData("{\"action\":\"read\"}")]
    public void InteractiveInvalidActionExplainsWhatEachActionDoes(string json)
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(json, out _, out var error));
        Assert.Contains("'interact'", error, StringComparison.Ordinal);
        Assert.Contains("poll", error, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractiveUnsupportedPropertyListsTheSupportedProperties()
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(
            "{\"action\":\"interact\",\"session\":\"11111111-1111-4111-8111-111111111111\"}", out _, out var error));
        Assert.Contains("session_id", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownInteractiveSessionNamesTheRunScopeAndTheAvailableSessions()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            var info = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("-u");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import sys; sys.stdin.buffer.read(5); print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
            return info;
        });
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var unknown = new ExecInteractiveTool.Arguments(
            "interact", null, Guid.NewGuid(), null, null, false, 0, null, null);

        var none = await manager.ExecuteAsync(agent, run, _workspace, unknown, null,
            TestContext.Current.CancellationToken);
        Assert.Equal("execution_failed", none.Status);
        Assert.Contains("action 'start'", none.Error, StringComparison.Ordinal);

        var started = await manager.ExecuteAsync(agent, run, _workspace,
            new ExecInteractiveTool.Arguments("start", "helper", null, null, null, false, 0, null, null),
            1, TestContext.Current.CancellationToken, scopes.State().Fence);
        Assert.Equal("running", started.Status);
        var wrong = await manager.ExecuteAsync(agent, run, _workspace, unknown, null,
            TestContext.Current.CancellationToken);
        Assert.Equal("execution_failed", wrong.Status);
        Assert.Contains(started.SessionId!.Value.ToString(), wrong.Error, StringComparison.Ordinal);
        Assert.Equal(1, await manager.CloseRunAsync(agent, run));
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
