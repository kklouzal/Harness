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
            {
                using var templateRequest = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.False(templateRequest.RootElement.GetProperty("chat_template_kwargs")
                    .GetProperty("enable_thinking").GetBoolean());
                return Json("{\"prompt\":\"rendered\"}");
            }
            if (path.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                if (providerType == ProviderTypes.Vllm)
                {
                    using var tokenizeRequest = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    Assert.False(tokenizeRequest.RootElement.GetProperty("chat_template_kwargs")
                        .GetProperty("enable_thinking").GetBoolean());
                }
                return Json("{\"count\":100,\"tokens\":[1]}");
            }
            observedRequest = request;
            observedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"operations\\\":[],\\\"suppressMemoryIds\\\":[]}\"}}]}")
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
                }
            };
        });
        var contextService = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var statusProbe = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var catalog = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(contextService, statusProbe, transport, embeddings),
            new VllmProviderAdapter(contextService, statusProbe, transport, embeddings)]);
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Curator", providerType,
            new Uri("http://curator.invalid/prefix/"), "curator-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: providerType == ProviderTypes.Vllm
                ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);

        var content = await MemoryCuratorWorker.CompleteAsync(
            catalog, provider, "{\"editRequests\":[]}", CancellationToken.None);

        Assert.Equal("{\"operations\":[],\"suppressMemoryIds\":[]}", content);
        Assert.Equal("/prefix/v1/chat/completions", observedRequest!.RequestUri!.AbsolutePath);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal("curator-model", payload.RootElement.GetProperty("model").GetString());
        Assert.False(payload.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(MemoryCuratorWorker.MaxCompletionTokens,
            payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0, payload.RootElement.GetProperty("temperature").GetDouble());
        Assert.False(payload.RootElement.TryGetProperty("tools", out _));
        var responseFormat = payload.RootElement.GetProperty("response_format");
        Assert.Equal("json_schema", responseFormat.GetProperty("type").GetString());
        Assert.Equal(MemoryCompletionSchemas.Curator.Name,
            responseFormat.GetProperty("json_schema").GetProperty("name").GetString());
        Assert.True(responseFormat.GetProperty("json_schema").GetProperty("strict").GetBoolean());
        var schema = responseFormat.GetProperty("json_schema").GetProperty("schema");
        Assert.Equal(JsonValueKind.Object, schema.ValueKind);
        var variants = schema.GetProperty("properties").GetProperty("operations")
            .GetProperty("items").GetProperty("anyOf");
        Assert.Equal(2, variants.GetArrayLength());
        // Required, distinct action constants make these branches disjoint:
        // the anyOf contract is exactly the former oneOf contract for every input.
        Assert.Equal(new[] { "upsert", "delete" }, variants.EnumerateArray()
            .Select(branch => branch.GetProperty("properties").GetProperty("action").GetProperty("const").GetString()));
        Assert.All(variants.EnumerateArray(), branch => Assert.Contains("action",
            branch.GetProperty("required").EnumerateArray().Select(item => item.GetString())));
        Assert.Equal(["string", "null"], variants[0].GetProperty("properties")
            .GetProperty("existingPageId").GetProperty("type")
            .EnumerateArray().Select(value => value.GetString()));
        Assert.False(payload.RootElement.GetProperty("chat_template_kwargs")
            .GetProperty("enable_thinking").GetBoolean());
        var messages = payload.RootElement.GetProperty("messages");
        Assert.Equal(MemoryCuratorWorker.SystemPrompt, messages[0].GetProperty("content").GetString());
        Assert.Equal("{\"editRequests\":[]}", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public void CompletionContractEnforcesTerminalContentAndByteBounds()
    {
        Assert.Equal("{}", MemoryCuratorWorker.ReadCompletionContent(
            new HarnessTextCompletion("{}", HarnessFinishReason.Completed, null)));
        // Each rejection names its rule (they are logged) without quoting output.
        Assert.Equal("Memory provider exhausted its completion-token reserve before finishing the decision.",
            Assert.Throws<ProviderProtocolException>(() =>
                MemoryCuratorWorker.ReadCompletionContent(
                    new HarnessTextCompletion("{\"edits\":[", HarnessFinishReason.OutputLimit, null))).Message);
        Assert.Equal("Memory provider returned empty completion content.",
            Assert.Throws<ProviderProtocolException>(() =>
                MemoryCuratorWorker.ReadCompletionContent(
                    new HarnessTextCompletion(" ", HarnessFinishReason.Completed, null))).Message);
        Assert.Equal("Memory provider completion did not finish normally.",
            Assert.Throws<ProviderProtocolException>(() =>
                MemoryCuratorWorker.ReadCompletionContent(
                    new HarnessTextCompletion("{}", HarnessFinishReason.ToolCalls, null))).Message);
        Assert.Equal($"Memory provider completion exceeded its {MemoryCuratorWorker.MaxResponseBytes}-byte bound.",
            Assert.Throws<ProviderProtocolException>(() =>
                MemoryCuratorWorker.ReadCompletionContent(new HarnessTextCompletion(
                    new string('a', MemoryCuratorWorker.MaxResponseBytes + 1),
                    HarnessFinishReason.Completed, null))).Message);
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryCuratorWorker.ParseDecision("not JSON"));
    }

    [Fact]
    public void Operations_RequireExactShapeIdentityContractAndUniqueNormalizedPaths()
    {
        var existing = Parse(Operation("notes/page", $"\"{Id}\"", $"\"{Timestamp}\""));
        Assert.Equal(Guid.Parse(Id), Assert.Single(existing.Operations).ExistingPageId);
        Assert.True(Parse(Operation("new/page", "null", "null")).Operations.Single().ExistingPageId is null);
        var deleted = Parse(DeleteOperation("notes/page", Id, Timestamp));
        Assert.Equal(CuratorPageAction.Delete, Assert.Single(deleted.Operations).Action);
        AssertInvalid(DeleteOperation("notes/page", "null", "null"));

        var suppressed = Parse($"{{\"operations\":[],\"suppressMemoryIds\":[\"{Id}\"]}}");
        Assert.Equal(Guid.Parse(Id), Assert.Single(suppressed.SuppressedMemoryIds));
        AssertInvalid($"{{\"operations\":[],\"suppressMemoryIds\":[\"{Id}\",\"{Id}\"]}}");

        AssertInvalid(Operation("page", "null", $"\"{Timestamp}\""));
        AssertInvalid(Operation("page", $"\"{Id}\"", "null"));
        AssertInvalid(Operation("page", $"\"{Id.ToUpperInvariant()}\"", $"\"{Timestamp}\""));
        AssertInvalid(Operation("page", $"\" {Id}\"", $"\"{Timestamp}\""));
        AssertInvalid(Operation("page", $"\"{Id}\"", "\"2026-08-21T13:57:00Z\""));
        AssertInvalid(Operation("page", "null", "null", ",\"extra\":true"));
        AssertInvalid("{\"operations\":[],\"extra\":true}");
        AssertInvalid("{\"operations\":[],\"operations\":[],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[" + string.Join(',', Enumerable.Range(0, 6)
            .Select(index => OperationObject($"page-{index}", "null", "null"))) + "],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[" + OperationObject("Mixed/Path", "null", "null") + "," +
            OperationObject("mixed/path", "null", "null") + "],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[" + OperationObject("same", "null", "null") + "," +
            OperationObject("same", "null", "null") + "],\"suppressMemoryIds\":[]}");
    }

    [Fact]
    public void Operations_EnforceBoundsAndJsonDepth()
    {
        AssertInvalid(Operation("page", "null", "null", markdown: new string('é', 524_289)));
        AssertInvalid(Operation(new string('a', MemoryWikiValidation.MaxPathLength + 1), "null", "null"));
        AssertInvalid(Operation("page", "null", "null", title: new string('t', MemoryWikiValidation.MaxTitleLength + 1)));
        Assert.Single(Parse(Operation("unicode-title", "null", "null", title:
            string.Concat(Enumerable.Repeat("😀", MemoryWikiValidation.MaxTitleLength)))).Operations);
        AssertInvalid(Operation("unicode-title", "null", "null", title:
            string.Concat(Enumerable.Repeat("😀", MemoryWikiValidation.MaxTitleLength + 1))));
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(
            "{\"operations\":[],\"suppressMemoryIds\":[]}" + new string(' ', 1_048_577)));
        var deep = "{\"operations\":[],\"suppressMemoryIds\":[],\"x\":" + string.Concat(Enumerable.Repeat("[", 20)) + "0" +
            string.Concat(Enumerable.Repeat("]", 20)) + "}";
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(deep));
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
    public void ContextQueries_AreIntentAwareBoundedAndFairAcrossRequests()
    {
        var longRevision = new string('x', MemoryTools.MaxQueryLength - 1) + "😀tail";

        var exactBoundary = MemoryCuratorWorker.BuildReconciliationQuery(
            [Request(MemoryEditAction.Revise, longRevision)]);
        var mixed = MemoryCuratorWorker.BuildReconciliationQuery([
            Request(MemoryEditAction.Remember, "new durable fact"),
            Request(MemoryEditAction.Revise, longRevision),
            Request(MemoryEditAction.Forget, "obsolete fact")
        ]);

        Assert.Equal(new string('x', MemoryTools.MaxQueryLength - 1), exactBoundary);
        Assert.NotNull(mixed);
        Assert.DoesNotContain("new durable fact", mixed, StringComparison.Ordinal);
        Assert.Contains("obsolete fact", mixed, StringComparison.Ordinal);
        Assert.True(mixed.EnumerateRunes().Count() <= MemoryTools.MaxQueryLength);
        Assert.Null(MemoryCuratorWorker.BuildReconciliationQuery(
            [Request(MemoryEditAction.Remember, "only remember")]));
        var pageQuery = MemoryCuratorWorker.BuildPageQuery([
            Request(MemoryEditAction.Remember, "new durable fact"),
            Request(MemoryEditAction.Forget, "obsolete fact")
        ]);
        Assert.Contains("new", pageQuery, StringComparison.Ordinal);
        Assert.Contains("durable", pageQuery, StringComparison.Ordinal);
        Assert.Contains("fact", pageQuery, StringComparison.Ordinal);
        var manyRequests = Enumerable.Range(0, MemoryCuratorWorker.BatchSize - 1)
            .Select(index => Request(MemoryEditAction.Remember,
                $"common filler alpha{index} beta{index} gamma{index} delta{index}"))
            .Append(Request(MemoryEditAction.Remember, "zebra final target"))
            .ToArray();
        Assert.Contains("zebra", MemoryCuratorWorker.BuildPageQuery(manyRequests),
            StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => MemoryCuratorWorker.BuildPageQuery([]));
    }

    [Fact]
    public void ExistingMemorySelection_NeverTruncatesContentAndUsesBoundedUtf8Json()
    {
        var tooLarge = new string('x', MemoryCuratorWorker.MaxMemoryContextUtf8Bytes);
        var complete = new MemoryCuratorWorker.ContextMemoryPayload(Guid.NewGuid().ToString("D"), "complete");
        var later = new MemoryCuratorWorker.ContextMemoryPayload(Guid.NewGuid().ToString("D"), "later");

        var selected = MemoryCuratorWorker.SelectContextMemories([
            new(Guid.NewGuid().ToString("D"), tooLarge),
            complete,
            later
        ]);

        Assert.Equal([complete, later], selected);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(selected).Length
            <= MemoryCuratorWorker.MaxMemoryContextUtf8Bytes);
    }

    [Fact]
    public void ExistingMemoryMerge_InterleavesSourcesAndDeduplicatesIds()
    {
        var duplicateId = Guid.NewGuid().ToString("D");
        var explicitMemories = Enumerable.Range(0, MemoryCuratorWorker.MaxContextMemories)
            .Select(index => new MemoryCuratorWorker.ContextMemoryPayload(
                index == 1 ? duplicateId : Guid.NewGuid().ToString("D"), $"explicit-{index}"))
            .ToArray();
        var conversationMemories = Enumerable.Range(0, MemoryCuratorWorker.MaxContextMemories)
            .Select(index => new MemoryCuratorWorker.ContextMemoryPayload(
                index == 0 ? duplicateId : Guid.NewGuid().ToString("D"), $"conversation-{index}"))
            .ToArray();

        var selected = MemoryCuratorWorker.SelectContextMemories(
            MemoryCuratorWorker.MergeContextMemories(explicitMemories, conversationMemories));

        Assert.Equal(MemoryCuratorWorker.MaxContextMemories, selected.Count);
        Assert.Equal(selected.Count, selected.Select(memory => memory.Id).Distinct().Count());
        Assert.Contains(selected, memory => memory.Content.StartsWith("explicit-", StringComparison.Ordinal));
        Assert.Contains(selected, memory => memory.Content.StartsWith("conversation-", StringComparison.Ordinal));
    }

    // Stage decides whether a provider failure is environmental (keeps the
    // terminal attempt budget) or request-attributable/compute-consuming.
    [Theory]
    [InlineData("metadata", "refused", "provider_unavailable", false)]
    [InlineData("metadata", "timeout", "provider_unavailable", false)]
    [InlineData("metadata", "503", "provider_unavailable", false)]
    [InlineData("metadata", "400", "provider_unavailable", false)]
    [InlineData("measurement", "refused", "provider_unavailable", false)]
    [InlineData("measurement", "timeout", "provider_unavailable", false)]
    [InlineData("measurement", "400", "context_unavailable", false)]
    [InlineData("measurement", "503", "context_unavailable", false)]
    [InlineData("generation", "refused", "provider_unavailable", true)]
    [InlineData("generation", "429", "provider_unavailable", true)]
    [InlineData("generation", "503", "provider_unavailable", true)]
    [InlineData("generation", "500", "provider_failure", true)]
    [InlineData("generation", "502", "provider_failure", true)]
    [InlineData("generation", "timeout", "provider_timeout", true)]
    public async Task CompletionFailureStageSelectsTheRetryClass(
        string stage, string failure, string expectedCategory, bool generationSent)
    {
        var generations = 0;
        HttpResponseMessage Respond(string current, Func<HttpResponseMessage> success)
        {
            if (current != stage) return success();
            return failure switch
            {
                "refused" => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (fixture)."),
                "timeout" => throw new TaskCanceledException("Fixture provider request timed out."),
                _ => new HttpResponseMessage((HttpStatusCode)int.Parse(failure, System.Globalization.CultureInfo.InvariantCulture))
            };
        }
        var factory = new RecordingHttpClientFactory(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                return Task.FromResult(Respond("metadata", () => Json("{\"data\":[{\"id\":\"curator-model\",\"max_model_len\":32768}]}")));
            if (path.EndsWith("/tokenize", StringComparison.Ordinal))
                return Task.FromResult(Respond("measurement", () => Json("{\"count\":100}")));
            generations++;
            return Task.FromResult(Respond("generation", () => throw new InvalidOperationException("Fixture expects a failure.")));
        });
        var contextService = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var transport = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var catalog = new ProviderAdapterCatalog([new VllmProviderAdapter(
            contextService, new ProviderStatusProbe(factory), transport, new OpenAiEmbeddingTransport(factory))]);
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Curator", ProviderTypes.Vllm,
            new Uri("http://curator.invalid/"), "curator-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.QualifiedVllm());

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => MemoryCuratorWorker.CompleteAsync(
            catalog, provider, "{\"editRequests\":[]}", CancellationToken.None));

        Assert.Equal(expectedCategory, MemoryCuratorWorker.FailureCategory(exception));
        Assert.Equal(generationSent ? 1 : 0, generations);
        Assert.False(exception is CuratorProviderUnavailableException && generationSent);
    }

    [Fact]
    public void FailureCategoryKeepsCuratorOwnedAndCancellationClassesBudgeted()
    {
        Assert.Equal(MemoryCuratorWorker.ProviderUnavailableCategory, MemoryCuratorWorker.FailureCategory(
            new CuratorProviderUnavailableException("Configured memory curator provider was unavailable.")));
        Assert.Equal("provider_unavailable", MemoryCuratorWorker.FailureCategory(new ProviderUnavailableException(
            "vLLM completion is unavailable.", new HttpRequestException(HttpRequestError.NameResolutionError, "dns"))));
        Assert.Equal("provider_failure", MemoryCuratorWorker.FailureCategory(new ProviderUnavailableException(
            "vLLM completion is unavailable.", new HttpRequestException(HttpRequestError.ResponseEnded, "ended"))));
        Assert.Equal("provider_timeout", MemoryCuratorWorker.FailureCategory(new OperationCanceledException()));
        Assert.Equal("context_unavailable", MemoryCuratorWorker.FailureCategory(new ProviderContextUnavailableException(
            "Corrective curation history cannot fit safely; retry requires fresh bounded input.")));
        Assert.Equal("context_unavailable", MemoryCuratorWorker.FailureCategory(
            new ProviderPromptMeasurementTooLargeException("vLLM prompt-measurement request exceeded the provider request limit.")));
        Assert.Equal("context_capacity", MemoryCuratorWorker.FailureCategory(new CuratorAdmissionException("too large")));
        Assert.Equal("invalid_provider_response", MemoryCuratorWorker.FailureCategory(new ProviderProtocolException("bad")));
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

    private static MemoryCuratorWorker.ParsedCuratorDecision Parse(string json) =>
        MemoryCuratorWorker.ParseDecision(json);

    private static MemoryWikiStore.WikiPage Page(string path, string markdown, DateTime updatedAt) =>
        new(Guid.NewGuid(), path, "Title", markdown, updatedAt.AddDays(-1), updatedAt);

    private static MemoryEditQueue.MemoryEditRequest Request(MemoryEditAction action, string content) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), action, content, 0,
            DateTime.UtcNow, DateTime.UtcNow, Guid.NewGuid());

    private static void AssertInvalid(string json) => Assert.ThrowsAny<Exception>(() => Parse(json));

    private static string Operation(
        string path, string existingPageId, string existingUpdatedAt,
        string extra = "", string title = "Title", string markdown = "body") =>
        "{\"operations\":[" + OperationObject(path, existingPageId, existingUpdatedAt, extra, title, markdown) + "],\"suppressMemoryIds\":[]}";

    private static string OperationObject(
        string path, string existingPageId, string existingUpdatedAt,
        string extra = "", string title = "Title", string markdown = "body") =>
        JsonSerializer.Serialize(new { action = "upsert", path, title, markdown })[..^1] +
        $",\"existingPageId\":{existingPageId},\"existingUpdatedAt\":{existingUpdatedAt}{extra}}}";

    private static string DeleteOperation(string path, string existingPageId, string existingUpdatedAt) =>
        JsonSerializer.Serialize(new
        {
            operations = new[]
            {
                new
                {
                    action = "delete",
                    path,
                    existingPageId,
                    existingUpdatedAt
                }
            },
            suppressMemoryIds = Array.Empty<string>()
        });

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
