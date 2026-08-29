using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecHistoryToolTests
{
    [Fact]
    public void DefinitionIsStrictAndArgumentsAreBounded()
    {
        var schema = ExecHistoryTool.ToolDefinition.InputSchema;
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.True(ExecHistoryTool.TryParseArguments("{}", out var defaults, out _));
        Assert.Equal(ExecHistoryTool.DefaultLimit, defaults!.Limit);

        Assert.True(ExecHistoryTool.TryParseArguments(
            "{\"limit\":7,\"since\":\"2026-08-29T12:00:00Z\",\"status\":\"failed\",\"contains\":\"probe\",\"nonzero_exit\":true}",
            out var filtered, out _));
        Assert.Equal(7, filtered!.Limit);
        Assert.Equal("failed", filtered.Status);
        Assert.Equal("probe", filtered.Contains);
        Assert.True(filtered.NonzeroExit);

        Assert.False(ExecHistoryTool.TryParseArguments("{\"limit\":101}", out _, out _));
        Assert.False(ExecHistoryTool.TryParseArguments("{\"status\":\"unknown\"}", out _, out _));
        Assert.False(ExecHistoryTool.TryParseArguments("{\"contains\":\"\"}", out _, out _));
        Assert.False(ExecHistoryTool.TryParseArguments("{\"since\":\"08/29/2026\"}", out _, out _));
        Assert.False(ExecHistoryTool.TryParseArguments("{\"extra\":true}", out _, out _));
        Assert.False(ExecHistoryTool.TryParseArguments("{\"limit\":1,\"limit\":2}", out _, out _));
    }
}
