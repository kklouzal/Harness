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

    [Theory]
    [InlineData("2026-08-29T12:00:00Z", "2026-08-29T12:00:00Z")]
    [InlineData("2026-08-29T12:00:00.1234567Z", "2026-08-29T12:00:00.1234567Z")]
    [InlineData("2026-08-29T12:00:00+05:30", "2026-08-29T06:30:00Z")]
    [InlineData("2026-08-29T12:00:00.1234567-07:00", "2026-08-29T19:00:00.1234567Z")]
    [InlineData("2026-08-29T12:00:00-00:00", "2026-08-29T12:00:00Z")]
    [InlineData("2026-08-29T12:00:00+0530", "2026-08-29T06:30:00Z")]
    [InlineData("2026-08-29T12:00:00+5:30", "2026-08-29T06:30:00Z")]
    [InlineData("2026-08-29T12:00:00.1234567-0730", "2026-08-29T19:30:00.1234567Z")]
    public void ExplicitZonesPreserveTheRequestedInstant(string since, string expectedUtc)
    {
        Assert.True(ExecHistoryTool.TryParseArguments(
            System.Text.Json.JsonSerializer.Serialize(new { since }), out var arguments, out var error), error);
        var expected = DateTimeOffset.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected.UtcTicks, arguments!.Since!.Value.UtcTicks);
    }

    [Theory]
    [InlineData("2026-08-29T12:00:00")]
    [InlineData("2026-08-29T12:00:00.1234567")]
    [InlineData("2026-08-29T12:00:00+05")]
    [InlineData("2026-08-29T12:00:00+25:00")]
    [InlineData("2026-08-29T12:00:00Zjunk")]
    public void MissingOrMalformedZoneIsRejected(string since)
    {
        Assert.False(ExecHistoryTool.TryParseArguments(
            System.Text.Json.JsonSerializer.Serialize(new { since }), out _, out var error));
        Assert.Equal("exec_history since must be an RFC 3339 date-time string.", error);
    }
}
