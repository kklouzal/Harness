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
        Assert.Equal(new[] { "terminal", "started" }, parameters.GetProperty("properties").GetProperty("wait_until")
            .GetProperty("enum").EnumerateArray().Select(value => value.GetString()!).ToArray());
    }

    [Fact]
    public void StartedWaitIsExplicitAndRejectsInvalidOrDuplicateTargets()
    {
        var id = Guid.NewGuid();
        Assert.True(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{id}\",\"wait_until\":\"started\",\"wait_seconds\":30}}", out var arguments, out _));
        Assert.True(arguments!.WaitForStart);
        Assert.True(ExecStatusTool.TryParseArguments($"{{\"job_id\":\"{id}\"}}", out arguments, out _));
        Assert.False(arguments!.WaitForStart);
        foreach (var target in new[] { "\"ready\"", "true", "null" })
            Assert.False(ExecStatusTool.TryParseArguments($"{{\"job_id\":\"{id}\",\"wait_until\":{target}}}", out _, out _));
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{id}\",\"wait_until\":\"started\",\"wait_until\":\"terminal\"}}", out _, out _));
        Assert.False(ExecStatusTool.TryParseJobIdArguments(
            $"{{\"job_id\":\"{id}\",\"wait_until\":\"started\"}}", out _, out _, "cancel"));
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
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":31}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":1.5}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":\"1\"}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"tail_bytes\":-1}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"tail_bytes\":{ExecJobStore.TailBytes + 1}}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments("not-json", out _, out error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("\"max_output_tokens\":0", 0)]
    [InlineData("\"max_output_tokens\":500", 2_000)]
    [InlineData("\"max_output_tokens\":8192", ExecJobStore.TailBytes)]
    [InlineData("\"max_output_tokens\":500,\"tail_bytes\":1000", 1_000)]
    [InlineData("\"tail_bytes\":4000,\"max_output_tokens\":500", 2_000)]
    [InlineData("\"max_output_tokens\":8193", null)]
    [InlineData("\"max_output_tokens\":\"5\"", null)]
    [InlineData("\"max_output_tokens\":5,\"max_output_tokens\":5", null)]
    public void TheTailsCanBeLimitedInTokens(string option, int? expected)
    {
        var accepted = ExecStatusTool.TryParseArguments($"{{\"job_id\":\"{Guid.NewGuid()}\",{option}}}", out var arguments, out var error);
        Assert.Equal(expected, accepted ? arguments!.TailBytes : null);
        if (!accepted) Assert.Contains("'max_output_tokens' from 0 to 8192", error, StringComparison.Ordinal);
    }
}
