using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConfigurationJsonTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoredObjectIsUsableAfterTheParserDocumentIsDisposed(bool channel)
    {
        const string json = "{\"label\":\"café 中文 😀\",\"count\":2,\"nested\":{\"enabled\":true}}";
        var value = Parse(channel, json);
        Assert.Equal("café 中文 😀", value.GetProperty("label").GetString());
        Assert.Equal(2, value.GetProperty("count").GetInt32());
        Assert.True(value.GetProperty("nested").GetProperty("enabled").GetBoolean());
        Assert.Equal(json, value.GetRawText());
    }

    [Theory]
    [InlineData(false, "[]")]
    [InlineData(false, "null")]
    [InlineData(false, "42")]
    [InlineData(true, "[]")]
    [InlineData(true, "null")]
    [InlineData(true, "\"text\"")]
    public void ValidJsonOfTheWrongKindUsesTheDomainDiagnosticWithoutParserCause(bool channel, string json)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Parse(channel, json));
        Assert.Equal(Diagnostic(channel), error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(false, "{")]
    [InlineData(false, "{\"a\":1,}")]
    [InlineData(false, "{/*comment*/}")]
    [InlineData(true, "{")]
    [InlineData(true, "{\"a\":1,}")]
    [InlineData(true, "{/*comment*/}")]
    public void MalformedJsonKeepsTheOriginalExceptionCategoryAndCause(bool channel, string json)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Parse(channel, json));
        Assert.Equal(Diagnostic(channel), error.Message);
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothDomainsKeepTheirDepthAndSerializedByteLimits(bool channel)
    {
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 17)) + "0" + new string('}', 17);
        var error = Assert.Throws<InvalidOperationException>(() => Parse(channel, deep));
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
        var large = "{\"value\":\"" + new string('é', 32768) + "\"}";
        Assert.True(large.Length < 65_536);
        Assert.True(Encoding.UTF8.GetByteCount(large) > 65_536);
        error = Assert.Throws<InvalidOperationException>(() => Parse(channel, large));
        Assert.Equal(Diagnostic(channel), error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void StoredRepresentationKeepsTheExistingJsonParserPolicy()
    {
        const string json = "{\"a\":1,\"a\":2}";
        // This path reads stored jsonb, not untrusted configuration submission.
        // Do not silently introduce different duplicate-field or value policy.
        Assert.Equal(2, ProviderConfiguration.Parse(json).GetProperty("a").GetInt32());
        Assert.Equal(2, ChannelConfiguration.Parse(json).GetProperty("a").GetInt32());
    }

    [Theory]
    [InlineData("{}", 0)]
    [InlineData("{\"x\":1}", 1)]
    [InlineData("{\"x\":null,\"y\":true}", 2)]
    [InlineData("{\"x\":\"é😀\",\"y\":\"a:b,c\"}", 2)]
    public void FlatJsonbSizingPreservesPrimitiveFieldFormattingAllowance(string json, int fields)
    {
        var required = Encoding.UTF8.GetByteCount(json) + (fields == 0 ? 0 : fields * 2 - 1);
        Assert.True(ConfigurationJson.FitsFlatJsonb(json, fields, required));
        Assert.False(ConfigurationJson.FitsFlatJsonb(json, fields, required - 1));
        Assert.True(ConfigurationJson.FitsFlatJsonb(json, fields, required + 1));
    }

    [Fact]
    public void CommonParserUsesTheCallersBoundAndMessage()
    {
        Assert.Equal(JsonValueKind.Object, ConfigurationJson.ParseObject("{}", 2, "custom diagnostic").ValueKind);
        var error = Assert.Throws<InvalidOperationException>(() => ConfigurationJson.ParseObject("{}", 1, "custom diagnostic"));
        Assert.Equal("custom diagnostic", error.Message);
    }

    private static JsonElement Parse(bool channel, string json) =>
        channel ? ChannelConfiguration.Parse(json) : ProviderConfiguration.Parse(json);

    private static string Diagnostic(bool channel) => channel
        ? "Stored channel configuration is invalid."
        : "Stored provider configuration is invalid.";
}
