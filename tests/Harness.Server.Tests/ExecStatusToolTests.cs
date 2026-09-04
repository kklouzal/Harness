using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecStatusToolTests
{
    [Fact]
    public void DefinitionIsStrictAndOffersOnlyBoundedOptionalWait()
    {
        var parameters = ExecStatusTool.ToolDefinition.InputSchema;
        Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "job_id" }, parameters.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()!).ToArray());
        Assert.Equal("uuid", parameters.GetProperty("properties").GetProperty("job_id")
            .GetProperty("format").GetString());
        var wait = parameters.GetProperty("properties").GetProperty("wait_seconds");
        Assert.Equal("integer", wait.GetProperty("type").GetString());
        Assert.Equal(0, wait.GetProperty("minimum").GetInt32());
        Assert.Equal(ExecStatusTool.MaxWaitSeconds, wait.GetProperty("maximum").GetInt32());
        var tail = parameters.GetProperty("properties").GetProperty("tail_bytes");
        Assert.Equal(0, tail.GetProperty("minimum").GetInt32());
        Assert.Equal(ExecJobStore.TailBytes, tail.GetProperty("maximum").GetInt32());
    }

    [Fact]
    public void ArgumentsAcceptUuidWithOptionalBoundedWaitAndRejectOtherShapes()
    {
        var expected = Guid.NewGuid();
        Assert.True(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\"}}", out var arguments, out var error));
        Assert.Equal(expected, arguments!.JobId);
        Assert.Equal(0, arguments.WaitSeconds);
        Assert.Equal(ExecJobStore.TailBytes, arguments.TailBytes);
        Assert.Null(error);

        Assert.True(ExecStatusTool.TryParseArguments(
            $"{{\"wait_seconds\":30,\"tail_bytes\":0,\"job_id\":\"{expected:D}\"}}",
            out arguments, out error));
        Assert.Equal(expected, arguments!.JobId);
        Assert.Equal(30, arguments.WaitSeconds);
        Assert.Equal(0, arguments.TailBytes);
        Assert.Null(error);

        Assert.False(ExecStatusTool.TryParseArguments("{}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"extra\":true}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments("{\"job_id\":1}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":-1}}", out _, out error));
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":31}}", out _, out error));
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":1.5}}", out _, out error));
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":\"1\"}}", out _, out error));
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"tail_bytes\":-1}}", out _, out error));
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"tail_bytes\":{ExecJobStore.TailBytes + 1}}}", out _, out error));
        Assert.False(ExecStatusTool.TryParseArguments("not-json", out _, out error));
        Assert.NotNull(error);
    }
}
