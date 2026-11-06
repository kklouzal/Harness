using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecCancelToolTests
{
    [Fact]
    public void DefinitionIsStrictAndRequiresOnlyJobId()
    {
        var definition = ExecCancelTool.ToolDefinition;
        Assert.Equal("exec_cancel", definition.Name);
        var parameters = definition.InputSchema;
        Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "job_id" }, parameters.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()!).ToArray());
        Assert.Equal("uuid", parameters.GetProperty("properties").GetProperty("job_id")
            .GetProperty("format").GetString());
        Assert.False(parameters.GetProperty("properties").TryGetProperty("wait_seconds", out _));
    }

    [Fact]
    public void ArgumentsAcceptOneCanonicalJobIdShapeAndRejectEverythingElse()
    {
        var expected = Guid.NewGuid();
        Assert.True(ExecCancelTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\"}}", out var actual, out var error));
        Assert.Equal(expected, actual);
        Assert.Null(error);

        Assert.False(ExecCancelTool.TryParseArguments("{}", out _, out error));
        Assert.Contains("cancel", error, StringComparison.OrdinalIgnoreCase);
        Assert.False(ExecCancelTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"extra\":true}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecCancelTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"wait_seconds\":1}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecCancelTool.TryParseArguments("{\"job_id\":1}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecCancelTool.TryParseArguments("not-json", out _, out error));
        Assert.NotNull(error);
    }
}
