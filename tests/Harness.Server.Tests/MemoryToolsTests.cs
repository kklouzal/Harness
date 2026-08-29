using Microsoft.Extensions.Configuration;
using System.Text.Json;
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
        Assert.True(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"ok\",\"limit\":11}", out arguments, out _));
        Assert.Equal(11, arguments!.Limit);
        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"first\",\"query\":\"second\"}", out _, out _));
        Assert.False(MemoryTools.TryParseSearchArguments(
            "{\"query\":\"ok\",\"limit\":1,\"limit\":2}", out _, out _));
    }

    [Fact]
    public void GetArguments_RequireTypedCanonicalUuidAndNoExtras()
    {
        var id = Guid.NewGuid();
        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"message:{id:D}\"}}", out var arguments, out _));
        Assert.Equal("message", arguments!.Source);
        Assert.Equal(id, arguments!.Id);

        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"wiki:{id:D}\"}}", out arguments, out _));
        Assert.Equal("wiki", arguments!.Source);

        Assert.False(MemoryTools.TryParseGetArguments(
            "{\"id\":\"not-a-uuid\"}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"{id:D}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"message:{id:D}\",\"agentId\":\"{Guid.NewGuid():D}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"message:{id:D}\",\"id\":\"wiki:{Guid.NewGuid():D}\"}}", out _, out _));
        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"MESSAGE:{id.ToString("D").ToUpperInvariant()}\"}}", out arguments, out _));
        Assert.Equal("message", arguments!.Source);
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"message: {id:D}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"message:{id:D} \"}}", out _, out _));
    }

    [Fact]
    public void WriteArguments_AreStrictTrimmedAndBounded()
    {
        Assert.True(MemoryTools.TryParseWriteArguments(
            "{\"content\":\" stable preference \"}", out var arguments, out _));
        Assert.Equal("stable preference", arguments!.Content);

        Assert.False(MemoryTools.TryParseWriteArguments("{\"content\":\" \"}", out _, out _));
        Assert.False(MemoryTools.TryParseWriteArguments(
            JsonSerializer.Serialize(new { content = new string('x', MemoryTools.MaxContentLength + 1) }),
            out _, out _));
        Assert.False(MemoryTools.TryParseWriteArguments(
            "{\"content\":\"ok\",\"agentId\":\"x\"}", out _, out _));
        Assert.False(MemoryTools.TryParseWriteArguments(
            "{\"content\":\"first\",\"content\":\"second\"}", out _, out _));
    }

    [Fact]
    public void StatusArguments_RequireOneCanonicalCandidateUuid()
    {
        var id = Guid.NewGuid();
        Assert.True(MemoryTools.TryParseStatusArguments(
            $"{{\"candidate_id\":\"{id:D}\"}}", out var arguments, out _));
        Assert.Equal(id, arguments!.CandidateId);
        Assert.False(MemoryTools.TryParseStatusArguments("{}", out _, out _));
        Assert.False(MemoryTools.TryParseStatusArguments(
            $"{{\"candidate_id\":\"{id:D}\",\"extra\":true}}", out _, out _));
    }

    [Fact]
    public void ProviderDefinitionsExposeOnlyUnifiedMemorySurface()
    {
        var definitions = new[]
        {
            MemoryTools.SearchToolDefinition,
            MemoryTools.GetToolDefinition,
            MemoryTools.WriteToolDefinition,
            MemoryTools.StatusToolDefinition
        };

        Assert.Equal(new[] { "memory_search", "memory_get", "memory_write", "memory_status" },
            definitions.Select(definition => definition.Name));
        Assert.All(definitions, definition =>
        {
            var parameters = definition.InputSchema;
            Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
            Assert.DoesNotContain(parameters.GetProperty("properties").EnumerateObject(),
                property => property.Name is "agentId" or "ownerUserId");
        });
    }

    [Fact]
    public void EmbeddingResponse_ReportsExpectedAndActualDimensions()
    {
        using var document = JsonDocument.Parse("""
            {"data":[{"index":0,"embedding":[0.1,0.2,0.3]}]}
            """);

        var exception = Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingResponse(document.RootElement, 4));

        Assert.Equal(
            "Embedding provider returned an embedding with 3 dimensions; expected 4.",
            exception.Message);
    }

    [Theory]
    [InlineData("{\"data\":{}}")]
    [InlineData("{\"data\":[{\"index\":1,\"embedding\":[0.1]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":{}}]}")]
    public void EmbeddingResponse_RejectsInvalidShape(string json)
    {
        using var document = JsonDocument.Parse(json);

        var exception = Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingResponse(document.RootElement, 1));

        Assert.Equal("Embedding provider returned an invalid embedding response.", exception.Message);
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
