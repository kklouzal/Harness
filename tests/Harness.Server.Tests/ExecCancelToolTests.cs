using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecCancelToolTests
{
    [Fact]
    public void DefinitionIsStrictAndRequiresOnlyJobId()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ExecCancelTool.Definition));
        var function = document.RootElement.GetProperty("function");
        Assert.Equal("exec_cancel", function.GetProperty("name").GetString());
        var parameters = function.GetProperty("parameters");
        Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "job_id" }, parameters.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()!).ToArray());
        Assert.Equal("uuid", parameters.GetProperty("properties").GetProperty("job_id")
            .GetProperty("format").GetString());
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
        Assert.False(ExecCancelTool.TryParseArguments("{\"job_id\":1}", out _, out error));
        Assert.False(ExecCancelTool.TryParseArguments("not-json", out _, out error));
    }
}
