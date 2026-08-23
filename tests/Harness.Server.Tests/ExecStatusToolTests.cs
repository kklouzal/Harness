using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecStatusToolTests
{
    [Fact]
    public void DefinitionIsStrictAndRequiresOnlyJobId()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ExecStatusTool.Definition));
        var parameters = document.RootElement.GetProperty("function").GetProperty("parameters");
        Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "job_id" }, parameters.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()!).ToArray());
        Assert.Equal("uuid", parameters.GetProperty("properties").GetProperty("job_id")
            .GetProperty("format").GetString());
    }

    [Fact]
    public void ArgumentsAcceptOneUuidAndRejectOtherShapes()
    {
        var expected = Guid.NewGuid();
        Assert.True(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\"}}", out var actual, out var error));
        Assert.Equal(expected, actual);
        Assert.Null(error);

        Assert.False(ExecStatusTool.TryParseArguments("{}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments(
            $"{{\"job_id\":\"{expected:D}\",\"extra\":true}}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments("{\"job_id\":1}", out _, out error));
        Assert.NotNull(error);
        Assert.False(ExecStatusTool.TryParseArguments("not-json", out _, out error));
        Assert.NotNull(error);
    }
}
