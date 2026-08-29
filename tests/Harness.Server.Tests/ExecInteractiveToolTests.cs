using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecInteractiveToolTests
{
    [Fact]
    public void DefinitionAdvertisesOneStrictActionBasedToolWithBoundedResources()
    {
        var schema = ExecInteractiveTool.ToolDefinition.InputSchema;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["action"], schema.GetProperty("required")
            .EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(
            ["start", "interact", "close"],
            schema.GetProperty("properties").GetProperty("action").GetProperty("enum")
                .EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(ExecInteractiveTool.MaximumWaitSeconds,
            schema.GetProperty("properties").GetProperty("wait_seconds")
                .GetProperty("maximum").GetInt32());
        Assert.Equal(ExecInteractiveTool.DefaultWaitSeconds,
            schema.GetProperty("properties").GetProperty("wait_seconds")
                .GetProperty("default").GetInt32());
        Assert.Equal(ExecInteractiveTool.MaxSessionOutputBytes,
            schema.GetProperty("properties").GetProperty("offset")
                .GetProperty("maximum").GetInt32());
        Assert.Equal(ExecInteractiveTool.MaxInputBytes,
            schema.GetProperty("properties").GetProperty("input")
                .GetProperty("maxLength").GetInt32());
        Assert.Contains("Use exec for ordinary commands", ExecInteractiveTool.ToolDefinition.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public void StartRequiresOnlyCommandAndAppliesSmallDefaults()
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"start","command":"python3"}""",
            out var arguments,
            out var error));

        Assert.Null(error);
        Assert.Equal("start", arguments!.Action);
        Assert.Equal("python3", arguments.Command);
        Assert.Equal(ExecInteractiveTool.DefaultWaitSeconds, arguments.WaitSeconds);
        Assert.Null(arguments.SessionId);
        Assert.Null(arguments.Offset);
        Assert.Null(arguments.Rows);
        Assert.Null(arguments.Columns);
    }

    [Fact]
    public void InteractSupportsInputCursorWaitAndIndependentResizeDimensions()
    {
        var sessionId = Guid.NewGuid();
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input = "next\n",
            offset = 42,
            wait_seconds = 30,
            rows = 40
        }), out var arguments, out var error));

        Assert.Null(error);
        Assert.Equal(sessionId, arguments!.SessionId);
        Assert.Equal("next\n", arguments.Input);
        Assert.Equal(42, arguments.Offset);
        Assert.Equal(30, arguments.WaitSeconds);
        Assert.Equal(40, arguments.Rows);
        Assert.Null(arguments.Columns);
    }

    [Fact]
    public void CloseHasOneUnambiguousMinimalShape()
    {
        var sessionId = Guid.NewGuid();
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "close",
            session_id = sessionId,
            offset = 0
        }), out var arguments, out var error));
        Assert.Null(error);
        Assert.Equal("close", arguments!.Action);

        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "close",
            session_id = sessionId,
            offset = 0,
            wait_seconds = 1
        }), out _, out error));
        Assert.Contains("does not accept", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not-json")]
    [InlineData("{\"action\":\"unknown\"}")]
    [InlineData("{\"action\":\"start\"}")]
    [InlineData("{\"action\":\"start\",\"command\":\"  \"}")]
    [InlineData("{\"action\":\"start\",\"command\":\"python3\",\"offset\":0}")]
    [InlineData("{\"action\":\"interact\",\"offset\":0}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"00000000-0000-0000-0000-000000000000\",\"offset\":0}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\"}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"offset\":-1}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"offset\":0,\"wait_seconds\":31}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"offset\":0,\"rows\":0}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"offset\":0,\"extra\":true}")]
    [InlineData("{\"action\":\"interact\",\"action\":\"close\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"offset\":0}")]
    public void MalformedAndContradictoryArgumentsFailClosed(string json)
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void InputAndCommandEnforceActualTransportBounds()
    {
        var sessionId = Guid.NewGuid();
        var boundaryInput = new string('x', ExecInteractiveTool.MaxInputBytes);
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            offset = 0,
            input = boundaryInput
        }), out _, out _));
        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            offset = 0,
            input = boundaryInput + "x"
        }), out _, out _));

        var multibyte = new string('€', ExecInteractiveTool.MaxInputBytes / 3 + 1);
        Assert.True(Encoding.UTF8.GetByteCount(multibyte) > ExecInteractiveTool.MaxInputBytes);
        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            offset = 0,
            input = multibyte
        }), out _, out _));

        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "start",
            command = new string('x', ExecTool.MaxCommandLength + 1)
        }), out _, out _));
    }

    [Theory]
    [InlineData("running", null, null, "succeeded", 0, null)]
    [InlineData("succeeded", 0, null, "succeeded", 0, null)]
    [InlineData("terminated", null, null, "succeeded", 0, null)]
    [InlineData("failed", 7, null, "failed", 7, null)]
    [InlineData("timed_out", null, "expired", "timed_out", null, "expired")]
    [InlineData("output_limit_exceeded", null, "too much", "execution_failed", null, "too much")]
    [InlineData("execution_failed", null, null, "execution_failed", null, "Interactive execution failed.")]
    [InlineData("invalid", null, null, "execution_failed", null, "Interactive execution returned an invalid terminal state.")]
    public void InteractiveLifecycleMapsTruthfullyToDurableToolAudit(
        string sessionStatus,
        int? sessionExitCode,
        string? sessionError,
        string expectedStatus,
        int? expectedExitCode,
        string? expectedError)
    {
        var result = RunWorker.InteractiveAuditResult(new InteractiveResult(
            Guid.NewGuid(), sessionStatus, sessionExitCode, "output", 0, 6, 6, false,
            24, 80, DateTime.UtcNow, null, sessionError));

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(expectedError, result.Error);
        Assert.Equal("output", result.Stdout);
        Assert.Empty(result.Stderr);
    }
}
