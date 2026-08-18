using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryToolsTests
{
    [Fact]
    public void Settings_NormalizeAndValidateRequiredValues()
    {
        var settings = EmbeddingSettings.FromConfiguration(Configuration(
            "http://provider.invalid/prefix", "embed", "768", "30"));

        Assert.Equal("http://provider.invalid/prefix/", settings.BaseUrl.AbsoluteUri);
        Assert.Equal("embed", settings.Model);
        Assert.Equal(768, settings.Dimensions);
        Assert.Equal(TimeSpan.FromSeconds(30), settings.RequestTimeout);

        Assert.Throws<InvalidOperationException>(() => EmbeddingSettings.FromConfiguration(
            Configuration("http://provider.invalid", "embed", "0", "30")));
        Assert.Throws<InvalidOperationException>(() => EmbeddingSettings.FromConfiguration(
            Configuration("http://provider.invalid", "embed", "3", "0")));
    }

    [Fact]
    public void SearchArguments_AreStrictAndBounded()
    {
        Assert.True(MemoryTools.TryParseSearchArguments(
            "{\"query\":\" previous preference \",\"limit\":3}", out var arguments, out _));
        Assert.Equal("previous preference", arguments!.Query);
        Assert.Equal(3, arguments.Limit);

        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"ok\",\"other\":true}", out _, out _));
        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\" \"}", out _, out _));
        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"ok\",\"limit\":11}", out _, out _));
        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"first\",\"query\":\"second\"}", out _, out _));
        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"ok\",\"limit\":1,\"limit\":2}", out _, out _));
    }

    [Fact]
    public void GetArguments_RequireCanonicalUuidAndNoExtras()
    {
        var id = Guid.NewGuid();
        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"{id:D}\"}}", out var arguments, out _));
        Assert.Equal(id, arguments!.Id);

        Assert.False(MemoryTools.TryParseGetArguments(
            "{\"id\":\"not-a-uuid\"}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"{id:D}\",\"agentId\":\"{Guid.NewGuid():D}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"{id:D}\",\"id\":\"{Guid.NewGuid():D}\"}}", out _, out _));
    }

    private static IConfiguration Configuration(string url, string model, string dimensions, string timeout) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Embeddings:BaseUrl"] = url,
            ["Embeddings:Model"] = model,
            ["Embeddings:Dimensions"] = dimensions,
            ["Embeddings:RequestTimeoutSeconds"] = timeout
        }).Build();
}
