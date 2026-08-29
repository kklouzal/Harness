using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryCuratorWorkerTests
{
    private const string Id = "12345678-1234-4abc-8def-1234567890ab";
    private const string Timestamp = "2026-08-21T13:57:00.0000000Z";

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public async Task Completion_UsesConfiguredProviderAdapterAndPreservesCuratorRequest(string providerType)
    {
        HttpRequestMessage? observedRequest = null;
        string? observedBody = null;
        var factory = new RecordingHttpClientFactory(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/props", StringComparison.Ordinal))
                return Json("{\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
            if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                return Json("{\"data\":[{\"id\":\"curator-model\",\"n_ctx\":32768,\"max_model_len\":32768}],\"models\":[{\"name\":\"curator-model\",\"capabilities\":[\"completion\"]}]}");
            if (path.EndsWith("/apply-template", StringComparison.Ordinal))
                return Json("{\"prompt\":\"rendered\"}");
            if (path.EndsWith("/tokenize", StringComparison.Ordinal))
                return Json("{\"count\":100,\"tokens\":[1]}");
            observedRequest = request;
            observedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"operations\\\":[]}\"}}]}")
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
                }
            };
        });
        var contextService = new OpenAiCompatibleContextService(factory);
        var statusProbe = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory);
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var catalog = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(contextService, statusProbe, transport, embeddings),
            new VllmProviderAdapter(contextService, statusProbe, transport, embeddings)]);
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Curator", providerType,
            new Uri("http://curator.invalid/prefix/"), "curator-model",
            TimeSpan.FromSeconds(30), true, 0);

        var content = await MemoryCuratorWorker.CompleteAsync(
            catalog, provider, "{\"candidates\":[]}", CancellationToken.None);

        Assert.Equal("{\"operations\":[]}", content);
        Assert.Equal("/prefix/v1/chat/completions", observedRequest!.RequestUri!.AbsolutePath);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal("curator-model", payload.RootElement.GetProperty("model").GetString());
        Assert.False(payload.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(4096, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0, payload.RootElement.GetProperty("temperature").GetDouble());
        Assert.False(payload.RootElement.TryGetProperty("tools", out _));
        var messages = payload.RootElement.GetProperty("messages");
        Assert.Equal(MemoryCuratorWorker.SystemPrompt, messages[0].GetProperty("content").GetString());
        Assert.Equal("{\"candidates\":[]}", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public void CompletionContractEnforcesTerminalContentAndByteBounds()
    {
        Assert.Equal("{}", MemoryCuratorWorker.ReadCompletionContent(
            new HarnessTextCompletion("{}", HarnessFinishReason.Completed, null)));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryCuratorWorker.ReadCompletionContent(
                new HarnessTextCompletion("{}", HarnessFinishReason.OutputLimit, null)));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryCuratorWorker.ReadCompletionContent(
                new HarnessTextCompletion(" ", HarnessFinishReason.Completed, null)));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryCuratorWorker.ReadCompletionContent(new HarnessTextCompletion(
                new string('a', MemoryCuratorWorker.MaxResponseBytes + 1),
                HarnessFinishReason.Completed, null)));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryCuratorWorker.ParseOperations("not JSON"));
    }

    [Fact]
    public void Operations_RequireExactShapeIdentityContractAndUniqueNormalizedPaths()
    {
        var existing = Parse(Operation("notes/page", $"\"{Id}\"", $"\"{Timestamp}\""));
        Assert.Equal(Guid.Parse(Id), Assert.Single(existing).ExistingPageId);
        Assert.True(Parse(Operation("new/page", "null", "null")).Single().ExistingPageId is null);

        AssertInvalid(Operation("page", "null", $"\"{Timestamp}\""));
        AssertInvalid(Operation("page", $"\"{Id}\"", "null"));
        AssertInvalid(Operation("page", $"\"{Id.ToUpperInvariant()}\"", $"\"{Timestamp}\""));
        AssertInvalid(Operation("page", $"\" {Id}\"", $"\"{Timestamp}\""));
        AssertInvalid(Operation("page", $"\"{Id}\"", "\"2026-08-21T13:57:00Z\""));
        AssertInvalid(Operation("page", "null", "null", ",\"extra\":true"));
        AssertInvalid("{\"operations\":[],\"extra\":true}");
        AssertInvalid("{\"operations\":[],\"operations\":[]}");
        AssertInvalid("{\"operations\":[" + string.Join(',', Enumerable.Range(0, 6)
            .Select(index => OperationObject($"page-{index}", "null", "null"))) + "]}");
        AssertInvalid("{\"operations\":[" + OperationObject("Mixed/Path", "null", "null") + "," +
            OperationObject("mixed/path", "null", "null") + "]}");
        AssertInvalid("{\"operations\":[" + OperationObject("same", "null", "null") + "," +
            OperationObject("same", "null", "null") + "]}");
    }

    [Fact]
    public void Operations_EnforceBoundsAndJsonDepth()
    {
        AssertInvalid(Operation("page", "null", "null", markdown: new string('é', 524_289)));
        AssertInvalid(Operation(new string('a', MemoryWikiValidation.MaxPathLength + 1), "null", "null"));
        AssertInvalid(Operation("page", "null", "null", title: new string('t', MemoryWikiValidation.MaxTitleLength + 1)));
        Assert.Single(Parse(Operation("unicode-title", "null", "null", title:
            string.Concat(Enumerable.Repeat("😀", MemoryWikiValidation.MaxTitleLength)))));
        AssertInvalid(Operation("unicode-title", "null", "null", title:
            string.Concat(Enumerable.Repeat("😀", MemoryWikiValidation.MaxTitleLength + 1))));
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseOperations(
            "{\"operations\":[]}" + new string(' ', 1_048_577)));
        var deep = "{\"operations\":[],\"x\":" + string.Concat(Enumerable.Repeat("[", 20)) + "0" +
            string.Concat(Enumerable.Repeat("]", 20)) + "}";
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseOperations(deep));
    }

    [Theory]
    [InlineData(Id, true)]
    [InlineData("1234567812344abc8def1234567890ab", false)]
    [InlineData("12345678-1234-4ABC-8DEF-1234567890AB", false)]
    [InlineData(" 12345678-1234-4abc-8def-1234567890ab", false)]
    [InlineData("12345678-1234-4abc-8def-1234567890ab ", false)]
    public void CanonicalGuidParser_IsStrict(string value, bool expected) =>
        Assert.Equal(expected, MemoryCuratorWorker.TryParseCanonicalGuid(value, out _));

    [Fact]
    public void ContextSelection_NeverTruncatesMarkdownAndUsesBoundedUtf8Json()
    {
        var timestamp = new DateTime(2026, 8, 21, 13, 57, 0, DateTimeKind.Utc);
        var overFormerLimit = new string('é', 4_001);
        var tooLarge = new string('x', MemoryCuratorWorker.MaxContextUtf8Bytes);
        var pages = new[]
        {
            Page("recent/complete", overFormerLimit, timestamp.AddMinutes(2)),
            Page("recent/omitted", tooLarge, timestamp.AddMinutes(1)),
            Page("older/complete", "older body", timestamp)
        };

        var selected = MemoryCuratorWorker.SelectContextPages(pages);

        Assert.Equal(new[] { "recent/complete", "older/complete" },
            selected.Select(page => page.Path));
        Assert.Equal(overFormerLimit, selected[0].Payload.Markdown);
        Assert.DoesNotContain(selected, page => page.Path == "recent/omitted");
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(
            selected.Select(page => page.Payload)).Length <= MemoryCuratorWorker.MaxContextUtf8Bytes);
    }

    [Fact]
    public async Task DatabaseReadiness_PropagatesInitializationFailure()
    {
        var readiness = new DatabaseInitializationReadiness();
        var failure = new InvalidOperationException("database failed");
        readiness.MarkFailed(failure);
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            readiness.WaitAsync(CancellationToken.None));
        Assert.Same(failure, observed);
    }

    private static IReadOnlyList<MemoryWriteQueue.CuratorUpsert> Parse(string json) =>
        MemoryCuratorWorker.ParseOperations(json);

    private static MemoryWikiStore.WikiPage Page(string path, string markdown, DateTime updatedAt) =>
        new(Guid.NewGuid(), path, "Title", markdown, updatedAt.AddDays(-1), updatedAt);

    private static void AssertInvalid(string json) => Assert.ThrowsAny<Exception>(() => Parse(json));

    private static string Operation(
        string path, string existingPageId, string existingUpdatedAt,
        string extra = "", string title = "Title", string markdown = "body") =>
        "{\"operations\":[" + OperationObject(path, existingPageId, existingUpdatedAt, extra, title, markdown) + "]}";

    private static string OperationObject(
        string path, string existingPageId, string existingUpdatedAt,
        string extra = "", string title = "Title", string markdown = "body") =>
        JsonSerializer.Serialize(new { path, title, markdown })[..^1] +
        $",\"existingPageId\":{existingPageId},\"existingUpdatedAt\":{existingUpdatedAt}{extra}}}";

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
        }
    };

    private sealed class RecordingHttpClientFactory(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new DelegateHandler(responder));
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(request);
    }
}
