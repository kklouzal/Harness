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
        var contextService = new OpenAiCompatibleContextService(
            factory,
            new LlamaCppSettings(new Uri("http://fallback.invalid/"), "fallback", TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var statusProbe = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory);
        var catalog = new ProviderAdapterCatalog(
            new LlamaCppProviderAdapter(contextService, statusProbe, transport),
            new VllmProviderAdapter(contextService, statusProbe, transport));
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
    public void CompletionEnvelope_AcceptsRealisticLlamaCppMetadataAndNoToolCalls()
    {
        using var valid = JsonDocument.Parse("""
            {
              "id":"chatcmpl-a1b2c3",
              "object":"chat.completion",
              "created":1787322060,
              "model":"qwen3-30b-a3b-instruct-2507",
              "choices":[{
                "index":0,
                "message":{"role":"assistant","content":"{}","tool_calls":[]},
                "logprobs":null,
                "finish_reason":"stop"
              }],
              "usage":{"prompt_tokens":187,"completion_tokens":3,"total_tokens":190},
              "timings":{"prompt_ms":14.2,"predicted_ms":8.7}
            }
            """);
        Assert.Equal("{}", MemoryCuratorWorker.ReadCompletionContent(valid.RootElement));

        using var nullToolCalls = JsonDocument.Parse(
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"tool_calls\":null}}]}");
        Assert.Equal("{}", MemoryCuratorWorker.ReadCompletionContent(nullToolCalls.RootElement));

        using var absentToolCalls = JsonDocument.Parse(
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}");
        Assert.Equal("{}", MemoryCuratorWorker.ReadCompletionContent(absentToolCalls.RootElement));
    }

    [Theory]
    [MemberData(nameof(InvalidCompletionEnvelopes))]
    public void CompletionEnvelope_RejectsMalformedOrAmbiguousResponses(string json)
    {
        using var invalid = JsonDocument.Parse(json);
        Assert.Throws<InvalidOperationException>(() =>
            MemoryCuratorWorker.ReadCompletionContent(invalid.RootElement));
    }

    public static TheoryData<string> InvalidCompletionEnvelopes()
    {
        const string validChoice = "{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}";
        return new TheoryData<string>
        {
            "{}",
            "{\"choices\":[]}",
            "{\"choices\":[" + validChoice + "," + validChoice + "]}",
            "{\"choices\":[{\"index\":1,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"length\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"user\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\" \"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":null}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"tool_calls\":[{\"id\":\"call-1\"}]}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"tool_calls\":{}}}]}",
            "{\"choices\":[" + validChoice + "],\"choices\":[]}",
            "{\"choices\":[{\"index\":0,\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"role\":\"assistant\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"content\":\"{}\"}}]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"tool_calls\":null,\"tool_calls\":[]}}]}",
            "{\"choices\":[" + validChoice + "],\"usage\":{\"prompt_tokens\":1,\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}"
        };
    }

    [Fact]
    public void CompletionEnvelope_EnforcesContentBound()
    {
        var json = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    index = 0,
                    finish_reason = "stop",
                    message = new { role = "assistant", content = new string('a', MemoryCuratorWorker.MaxResponseBytes + 1) }
                }
            }
        });
        using var invalid = JsonDocument.Parse(json);
        Assert.Throws<InvalidOperationException>(() =>
            MemoryCuratorWorker.ReadCompletionContent(invalid.RootElement));
    }

    [Fact]
    public void CompletionEnvelope_AllowsUnrelatedPropertiesWithoutInterpretingThem()
    {
        using var valid = JsonDocument.Parse(
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"refusal\":null},\"logprobs\":null}],\"usage\":{},\"metadata\":{}}");
        Assert.Equal("{}", MemoryCuratorWorker.ReadCompletionContent(valid.RootElement));

        foreach (var json in new[]
        {
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}],\"choices\":[]}",
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\",\"tool_calls\":null,\"tool_calls\":[]}}]}"
        })
        {
            using var invalid = JsonDocument.Parse(json);
            Assert.Throws<InvalidOperationException>(() =>
                MemoryCuratorWorker.ReadCompletionContent(invalid.RootElement));
        }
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
        Assert.Throws<InvalidOperationException>(() => MemoryCuratorWorker.ParseOperations(
            "{\"operations\":[]}" + new string(' ', 1_048_577)));
        var deep = "{\"operations\":[],\"x\":" + string.Concat(Enumerable.Repeat("[", 20)) + "0" +
            string.Concat(Enumerable.Repeat("]", 20)) + "}";
        Assert.ThrowsAny<JsonException>(() => MemoryCuratorWorker.ParseOperations(deep));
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
