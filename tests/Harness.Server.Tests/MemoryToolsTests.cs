using Microsoft.Extensions.Configuration;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryToolsTests
{
    [Theory]
    [InlineData("{\"query\":\"\\uD800\"}")]
    [InlineData("{\"id\":\"\\uDFFF\"}")]
    [InlineData("{\"action\":\"remember\",\"content\":\"\\uD800\"}")]
    [InlineData("{\"action\":\"\\uD800\",\"content\":\"fact\"}")]
    [InlineData("{\"\\uD800\":1}")]
    public void InvalidUnicodeIsAnArgumentFailureNotAnException(string json)
    {
        Assert.False(MemoryTools.TryParseSearchArguments(json, out _, out var searchError));
        Assert.False(MemoryTools.TryParseGetArguments(json, out _, out var getError));
        Assert.False(MemoryTools.TryParseEditArguments(json, out _, out var editError));
        Assert.False(MemoryTools.TryParseListArguments(json, out _, out var listError));
        Assert.All(new[] { searchError, getError, editError, listError },
            error => Assert.Contains("Unicode", error!, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"query\":\"before\\u0000after\"}")]
    [InlineData("{\"action\":\"remember\",\"content\":\"before\\u0000after\"}")]
    [InlineData("{\"action\":\"revise\",\"content\":\"before\\u0000after\"}")]
    [InlineData("{\"id\":\"memory:before\\u0000after\"}")]
    [InlineData("{\"\\u0000\":1}")]
    public void DecodedNulIsRejectedBeforePersistenceOrProviderWork(string json)
    {
        Assert.False(MemoryTools.TryParseSearchArguments(json, out _, out var searchError));
        Assert.False(MemoryTools.TryParseGetArguments(json, out _, out var getError));
        Assert.False(MemoryTools.TryParseEditArguments(json, out _, out var editError));
        Assert.False(MemoryTools.TryParseListArguments(json, out _, out var listError));
        Assert.All(new[] { searchError, getError, editError, listError }, error =>
        {
            Assert.Contains("without NUL", error!, StringComparison.Ordinal);
            Assert.True(TextBounds.IsPersistable(error));
        });
    }

    [Fact]
    public void LiteralEscapesAndValidSupplementaryTextRemainUnchanged()
    {
        const string text = "literal \\u0000 and 😀世界";
        Assert.True(MemoryTools.TryParseSearchArguments(
            JsonSerializer.Serialize(new { query = text }), out var search, out _));
        Assert.Equal(text, search!.Query);
        Assert.True(MemoryTools.TryParseEditArguments(
            JsonSerializer.Serialize(new { action = "remember", content = text }), out var edit, out _));
        Assert.Equal(text, edit!.Content);
    }

    [Theory]
    [InlineData("{}", true, 4)]
    [InlineData("{\"limit\":12}", true, 12)]
    [InlineData("{\"limit\":0}", false, 0)]
    [InlineData("{\"limit\":13}", false, 0)]
    [InlineData("{\"limit\":1.5}", false, 0)]
    [InlineData("{\"limit\":null}", false, 0)]
    [InlineData("{\"limit\":1,\"limit\":2}", false, 0)]
    [InlineData("{\"query\":\"marker\"}", false, 0)]
    [InlineData("[]", false, 0)]
    public void ListArgumentsAreStrictAndBounded(string json, bool valid, int limit)
    {
        Assert.Equal(valid, MemoryTools.TryParseListArguments(json, out var arguments, out var error));
        if (valid)
        {
            Assert.Null(error);
            Assert.Equal(limit, arguments!.Limit);
        }
        else
        {
            Assert.Null(arguments);
            Assert.NotNull(error);
        }
    }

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
        Assert.Equal(TimeSpan.FromSeconds(900), EmbeddingSettings.FromConfiguration(
            Configuration("http://provider.invalid", "embed", "3", "900")).RequestTimeout);
        var longTimeout = Assert.Throws<InvalidOperationException>(() => EmbeddingSettings.FromConfiguration(
            Configuration("http://provider.invalid", "embed", "3", "86401")));
        Assert.Contains("1 to 86400", longTimeout.Message, StringComparison.Ordinal);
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

        var exactUnicodeLimit = string.Concat(
            Enumerable.Repeat("😀", MemoryTools.MaxQueryLength));
        Assert.True(MemoryTools.TryParseSearchArguments(
            JsonSerializer.Serialize(new { query = exactUnicodeLimit }), out _, out _));
        Assert.False(MemoryTools.TryParseSearchArguments(
            JsonSerializer.Serialize(new { query = exactUnicodeLimit + "😀" }), out _, out _));
    }

    [Fact]
    public void Snippet_TruncatesAtUnicodeScalarBoundary()
    {
        var content = new string('x', MemoryTools.MaxSnippetLength - 1) + "😀tail";

        var snippet = MemoryTools.Snippet(content);

        Assert.EndsWith("😀", snippet, StringComparison.Ordinal);
        Assert.Equal(MemoryTools.MaxSnippetLength, snippet.EnumerateRunes().Count());
        Assert.Equal(snippet, MemoryTools.Snippet(snippet));
    }

    [Fact]
    public void GetArguments_RequireCanonicalMemoryUuidAndRetainLegacyReadCompatibility()
    {
        var id = Guid.NewGuid();
        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"memory:{id:D}\"}}", out var arguments, out _));
        Assert.Equal("memory", arguments!.Source);
        Assert.Equal(id, arguments!.Id);

        // Old durable tool results can remain in conversation history after rollout.
        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"wiki:{id:D}\"}}", out arguments, out _));
        Assert.Equal("wiki", arguments!.Source);

        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"candidate:{id:D}\"}}", out arguments, out _));
        Assert.Equal("candidate", arguments!.Source);

        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"message:{id:D}\"}}", out arguments, out _));
        Assert.Equal("message", arguments!.Source);

        Assert.Null(arguments!.Note);
        Assert.False(MemoryTools.TryParseGetArguments(
            "{\"id\":\"not-a-uuid\"}", out _, out var invalidError));
        Assert.Contains("memory:<uuid>", invalidError, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"memory:", invalidError, StringComparison.Ordinal);
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"other:{id:D}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"memory:{id:N}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"memory:{id:D}\",\"agentId\":\"{Guid.NewGuid():D}\"}}", out _, out _));
        Assert.False(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"memory:{id:D}\",\"id\":\"memory:{Guid.NewGuid():D}\"}}", out _, out _));
        Assert.True(MemoryTools.TryParseGetArguments(
            $"{{\"id\":\"MEMORY:{id.ToString("D").ToUpperInvariant()}\"}}", out arguments, out _));
        Assert.Equal("memory", arguments!.Source);
    }

    // Production memory_get calls were rejected four times for a bare UUID, which has
    // exactly one meaning: every memory tool result uses the neutral memory namespace.
    [Theory]
    [InlineData("{0:D}")]
    [InlineData(" {0:D} ")]
    [InlineData("memory: {0:D}")]
    [InlineData("memory:{0:D} ")]
    public void GetArguments_AcceptUnambiguousIdFormsAndReportTheCanonicalForm(string format)
    {
        var id = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { id = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, id) });
        Assert.True(MemoryTools.TryParseGetArguments(json, out var arguments, out var error), error);
        Assert.Equal("memory", arguments!.Source);
        Assert.Equal(id, arguments.Id);
        Assert.Equal($"Interpreted id as memory:{id:D}; pass ids in that form.", arguments.Note);
    }

    [Fact]
    public void EditArguments_AreStrictTrimmedTypedAndBounded()
    {
        Assert.True(MemoryTools.TryParseEditArguments(
            "{\"action\":\"remember\",\"content\":\" stable preference \"}",
            out var arguments, out _));
        Assert.Equal(MemoryEditAction.Remember, arguments!.Action);
        Assert.Equal("stable preference", arguments!.Content);

        Assert.True(MemoryTools.TryParseEditArguments(
            "{\"action\":\"revise\",\"content\":\"new truth\"}", out arguments, out _));
        Assert.Equal(MemoryEditAction.Revise, arguments!.Action);
        Assert.True(MemoryTools.TryParseEditArguments(
            "{\"action\":\"forget\",\"content\":\"obsolete truth\"}", out arguments, out _));
        Assert.Equal(MemoryEditAction.Forget, arguments!.Action);

        Assert.False(MemoryTools.TryParseEditArguments(
            "{\"action\":\"remember\",\"content\":\" \"}", out _, out _));
        Assert.False(MemoryTools.TryParseEditArguments(
            JsonSerializer.Serialize(new
            {
                action = "remember",
                content = new string('x', MemoryTools.MaxContentLength + 1)
            }),
            out _, out _));
        Assert.False(MemoryTools.TryParseEditArguments(
            "{\"action\":\"create\",\"content\":\"ok\"}", out _, out _));
        Assert.False(MemoryTools.TryParseEditArguments(
            "{\"action\":\"remember\",\"content\":\"ok\",\"agentId\":\"x\"}", out _, out _));
        Assert.False(MemoryTools.TryParseEditArguments(
            "{\"action\":\"remember\",\"action\":\"forget\",\"content\":\"ok\"}", out _, out _));
        Assert.False(MemoryTools.TryParseEditArguments(
            "{\"action\":\"remember\",\"content\":\"first\",\"content\":\"second\"}", out _, out _));
    }

    [Theory]
    [InlineData("revise")]
    [InlineData("forget")]
    public void CorrectionTargetBelongsInContentAndUnsupportedIdExplainsRecovery(string action)
    {
        const string id = "memory:84a0190d-6951-46a3-bfdc-4f7b0d238909";
        Assert.False(MemoryTools.TryParseEditArguments(
            JsonSerializer.Serialize(new { action, id, content = "Obsolete workspace mapping." }),
            out var rejected, out var error));
        Assert.Null(rejected);
        Assert.Contains("inside 'content'", error!, StringComparison.Ordinal);
        Assert.Contains("asynchronous", error!, StringComparison.Ordinal);

        var content = $"{id}: Obsolete workspace mapping; the verified workspace is /workspace, not HOME.";
        Assert.True(MemoryTools.TryParseEditArguments(
            JsonSerializer.Serialize(new { action, content }), out var accepted, out error));
        Assert.Null(error);
        Assert.Equal(content, accepted!.Content);
        Assert.Equal(action == "revise" ? MemoryEditAction.Revise : MemoryEditAction.Forget, accepted.Action);
    }

    [Fact]
    public void ProviderDefinitionsExposeOnlyUnifiedMemorySurface()
    {
        var definitions = new[]
        {
            MemoryTools.SearchToolDefinition,
            MemoryTools.GetToolDefinition,
            MemoryTools.EditToolDefinition,
            MemoryTools.ListToolDefinition
        };

        Assert.Equal(new[] { "memory_search", "memory_get", "memory_edit", "memory_list" },
            definitions.Select(definition => definition.Name));
        Assert.All(definitions, definition =>
        {
            var parameters = definition.InputSchema;
            Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
            Assert.DoesNotContain(parameters.GetProperty("properties").EnumerateObject(),
                property => property.Name is "agentId" or "ownerUserId");
            var agentContract = (definition.Description + parameters.GetRawText()).ToLowerInvariant();
            Assert.DoesNotContain("wiki", agentContract, StringComparison.Ordinal);
            Assert.DoesNotContain("vector", agentContract, StringComparison.Ordinal);
            Assert.DoesNotContain("embedding", agentContract, StringComparison.Ordinal);
            Assert.DoesNotContain("candidate", agentContract, StringComparison.Ordinal);
            Assert.DoesNotContain("queue", agentContract, StringComparison.Ordinal);
        });
        Assert.Contains("Searchable immediately", MemoryTools.EditToolDefinition.Description, StringComparison.Ordinal);
        Assert.Contains("Revise/forget asynchronously", MemoryTools.EditToolDefinition.Description, StringComparison.Ordinal);
        Assert.Contains("curation state", MemoryTools.ListToolDefinition.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddingResponse_ReportsExpectedAndActualDimensions()
    {
        using var document = JsonDocument.Parse("""
            {"data":[{"index":0,"embedding":[0.1,0.2,0.3]}]}
            """);

        var exception = Assert.Throws<EmbeddingDimensionMismatchException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 4, 1));

        Assert.Equal(
            "Embedding provider returned an embedding with 3 dimensions; expected 4.",
            exception.Message);
        Assert.IsAssignableFrom<ProviderProtocolException>(exception);
        var failure = MemoryIndexFailurePolicy.Classify(exception);
        Assert.Equal(("configuration", "dimension_mismatch", false), (failure.Kind, failure.Code, failure.Retryable));
        Assert.Contains("returned 3-dimensional embeddings but is configured for 4", failure.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"data\":{}}")]
    [InlineData("{\"data\":[{\"index\":1,\"embedding\":[0.1]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":{}}]}")]
    public void EmbeddingResponse_RejectsInvalidShape(string json)
    {
        using var document = JsonDocument.Parse(json);

        var exception = Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 1, 1));

        Assert.Equal("Embedding provider returned an invalid embedding response.", exception.Message);
    }

    [Theory]
    [InlineData("[0,0,0]")]
    [InlineData("[1e-30,0,0]")]
    [InlineData("[1e30,0,0]")]
    public void EmbeddingResponseRejectsCosineUnusableFiniteVectors(string vector)
    {
        using var document = JsonDocument.Parse("{\"data\":[{\"index\":0,\"embedding\":" + vector + "}]}");
        Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(document.RootElement, 3, 1));
    }

    [Fact]
    public void EmbeddingBatchResponseRestoresInputOrderAndRejectsDuplicateIndexes()
    {
        using var document = JsonDocument.Parse("""
            {"data":[
              {"index":1,"embedding":[0.3,0.4]},
              {"index":0,"embedding":[0.1,0.2]}
            ]}
            """);
        var values = OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(
            document.RootElement, 2, 2);

        Assert.Equal([0.1f, 0.2f], values[0]);
        Assert.Equal([0.3f, 0.4f], values[1]);

        using var duplicate = JsonDocument.Parse("""
            {"data":[
              {"index":0,"embedding":[0.1,0.2]},
              {"index":0,"embedding":[0.3,0.4]}
            ]}
            """);
        Assert.Throws<ProviderProtocolException>(() =>
            OpenAiEmbeddingTransport.ParseEmbeddingBatchResponse(
                duplicate.RootElement, 2, 2));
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
