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
    [InlineData(ProviderTypes.LlamaCpp, true)]
    [InlineData(ProviderTypes.LlamaCpp, false)]
    [InlineData(ProviderTypes.Vllm, true)]
    [InlineData(ProviderTypes.Vllm, false)]
    public async Task Completion_UsesConfiguredProviderAdapterAndPreservesCuratorRequest(string providerType, bool allowReplacement)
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
            new LlamaCppProviderAdapter(contextService, statusProbe, transport, embeddings, new LlamaCppRerankTransport(factory)),
            new VllmProviderAdapter(contextService, statusProbe, transport, embeddings, new LlamaCppRerankTransport(factory))]);
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Curator", providerType,
            new Uri("http://curator.invalid/prefix/"), "curator-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: providerType == ProviderTypes.Vllm
                ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);

        var content = await MemoryCuratorWorker.CompleteAsync(
            catalog, provider, "{\"editRequests\":[]}", CancellationToken.None, mode: allowReplacement ? CuratorMode.Revision : CuratorMode.AdditionsOnly);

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
        Assert.Equal((allowReplacement ? MemoryCompletionSchemas.Curator : MemoryCompletionSchemas.AdditiveCurator).Name,
            responseFormat.GetProperty("json_schema").GetProperty("name").GetString());
        Assert.True(responseFormat.GetProperty("json_schema").GetProperty("strict").GetBoolean());
        var schema = responseFormat.GetProperty("json_schema").GetProperty("schema");
        Assert.Equal(JsonValueKind.Object, schema.ValueKind);
        var variants = schema.GetProperty("properties").GetProperty("operations")
            .GetProperty("items").GetProperty("anyOf");
        Assert.Equal(allowReplacement ? 3 : 2, variants.GetArrayLength());
        // Required, distinct action constants make these branches disjoint:
        // the anyOf contract is exactly the former oneOf contract for every input.
        Assert.Equal(allowReplacement ? new[] { "upsert", "append", "delete" } : ["create", "append"], variants.EnumerateArray()
            .Select(branch => branch.GetProperty("properties").GetProperty("action").GetProperty("const").GetString()));
        Assert.All(variants.EnumerateArray(), branch => Assert.Contains("action",
            branch.GetProperty("required").EnumerateArray().Select(item => item.GetString())));
        Assert.Equal(["action", "path", "title", "markdown"], variants[0]
            .GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["action", "path", "markdown"], variants[1]
            .GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        if (allowReplacement)
            Assert.Equal(["action", "path"], variants[2]
                .GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.All(variants.EnumerateArray(), branch =>
        {
            Assert.False(branch.GetProperty("properties").TryGetProperty("existingPageId", out _));
            Assert.False(branch.GetProperty("properties").TryGetProperty("existingUpdatedAt", out _));
        });
        Assert.False(payload.RootElement.GetProperty("chat_template_kwargs")
            .GetProperty("enable_thinking").GetBoolean());
        var messages = payload.RootElement.GetProperty("messages");
        Assert.Equal(MemoryCuratorWorker.SystemPrompt, messages[0].GetProperty("content").GetString());
        Assert.Equal("{\"editRequests\":[]}", messages[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedOutcomeIdentitySchemasOwnOnlyTheirAdmittedRequestIds(bool allowReplacement)
    {
        var baseline = allowReplacement ? MemoryCompletionSchemas.Curator : MemoryCompletionSchemas.AdditiveCurator;
        var original = baseline.Schema.GetRawText();
        var otherBaseline = allowReplacement ? MemoryCompletionSchemas.AdditiveCurator : MemoryCompletionSchemas.Curator;
        var otherOriginal = otherBaseline.Schema.GetRawText();
        var firstIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var secondIds = new[] { Guid.NewGuid() };
        var first = MemoryCompletionSchemas.CuratorForRequests(allowReplacement, firstIds);
        var second = MemoryCompletionSchemas.CuratorForRequests(allowReplacement, secondIds);
        Assert.Equal(firstIds.Select(id => id.ToString("D")), OutcomeIdentity(first.Schema).GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(secondIds.Select(id => id.ToString("D")), OutcomeIdentity(second.Schema).GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.False(OutcomeIdentity(baseline.Schema).TryGetProperty("enum", out _));
        Assert.Equal(original, baseline.Schema.GetRawText());
        Assert.Equal(otherOriginal, otherBaseline.Schema.GetRawText());
        Assert.Equal(original, MemoryCompletionSchemas.CuratorForRequests(allowReplacement, null).Schema.GetRawText());
        Assert.Equal(baseline.Name, first.Name);
        Assert.Equal(MemoryCuratorWorker.BatchSize, first.Schema.GetProperty("properties").GetProperty("outcomes").GetProperty("maxItems").GetInt32());
        // An empty outcomes array is required for the existing load-only turn;
        // the identity enum must not force a premature final disposition.
        Assert.False(first.Schema.GetProperty("properties").GetProperty("outcomes").TryGetProperty("minItems", out _));
        var loadOnly = MemoryCuratorWorker.ParseDecision(JsonSerializer.Serialize(new
        {
            operations = Array.Empty<object>(),
            suppressMemoryIds = Array.Empty<string>(),
            outcomes = Array.Empty<object>(),
            loadPageIds = new[] { Guid.NewGuid().ToString("D") }
        }), allowReplacement: allowReplacement);
        Assert.Empty(loadOnly.Outcomes);
        Assert.Single(loadOnly.LoadPageIds);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 6)]
    [InlineData(true, 0)]
    [InlineData(true, 6)]
    public void ScopedOutcomeIdentitySchemasRejectEmptyOrOversizedAdmission(bool allowReplacement, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryCompletionSchemas.CuratorForRequests(allowReplacement, ids));
    }

    internal static void AssertScopedOutcomeIdentities(JsonElement requestBody, JsonElement source)
    {
        var expected = source.GetProperty("editRequests").EnumerateArray().Select(request => request.GetProperty("id").GetString()).Order(StringComparer.Ordinal);
        var actual = OutcomeIdentities(requestBody.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema"))
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected, actual);
    }

    // The admitted ids, from the one outcome shape or from each anyOf shape (needs_change eligibility splits them).
    internal static IEnumerable<string?> OutcomeIdentities(JsonElement schema)
    {
        var items = schema.GetProperty("properties").GetProperty("outcomes").GetProperty("items");
        var shapes = items.TryGetProperty("anyOf", out var anyOf) ? anyOf.EnumerateArray().ToArray() : [items];
        return shapes.SelectMany(shape => shape.GetProperty("properties").GetProperty("requestId").GetProperty("enum")
            .EnumerateArray().Select(id => id.GetString())).ToArray();
    }

    private static JsonElement OutcomeIdentity(JsonElement schema) =>
        schema.GetProperty("properties").GetProperty("outcomes").GetProperty("items").GetProperty("properties").GetProperty("requestId");

    // Production 2026-11-05..12: 11 requests failed five attempts each on the one generic outcome message and 5 on the
    // generic loadPageIds message; the one correction could not tell which outcome or field to fix.
    [Fact]
    public void OutcomeAndLoadRejectionsNameTheOutcomeFieldAndOverlongReasonsAreBounded()
    {
        var request = Guid.NewGuid().ToString("D");
        string Outcome(object outcome) => JsonSerializer.Serialize(new
        {
            operations = Array.Empty<object>(),
            suppressMemoryIds = Array.Empty<string>(),
            outcomes = new[] { new { requestId = request, status = "not_retained", reason = "Transient chatter.", pagePaths = Array.Empty<string>() }, outcome },
            loadPageIds = Array.Empty<string>()
        });
        var bounded = MemoryCuratorWorker.ParseDecision(Outcome(
            new { requestId = request, status = "not_retained", reason = new string('é', 299) + "😀", pagePaths = Array.Empty<string>() })).Outcomes[1].Reason;
        Assert.Equal(new string('é', 255) + "…", bounded);
        Assert.Equal("Exactly 256: " + new string('x', 243), MemoryCuratorWorker.BoundReason("Exactly 256: " + new string('x', 243)));
        Assert.StartsWith("outcomes[1] reason must be a nonempty specific explanation.",
            Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(Outcome(
                new { requestId = request, status = "applied", reason = " ", pagePaths = Array.Empty<string>() }))).Message);
        Assert.StartsWith("outcomes[1] requestId must be copied exactly from an editRequests id.",
            Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(Outcome(
                new { requestId = request.ToUpperInvariant(), status = "applied", reason = "Applied.", pagePaths = Array.Empty<string>() }))).Message);
        Assert.StartsWith("outcomes[1] must contain exactly requestId, status, reason and pagePaths.",
            Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(Outcome(
                new { requestId = request, status = "applied", reason = "Applied." }))).Message);
        Assert.Equal(256, MemoryCuratorWorker.ParseDecision(Outcome(
            new { requestId = request, status = "applied", reason = new string('é', 256), pagePaths = Array.Empty<string>() })).Outcomes[1].Reason.Length);
        // The same page named twice is one destination.
        Assert.Equal(["notes/page", "notes/other"], MemoryCuratorWorker.ParseDecision(Outcome(
            new { requestId = request, status = "applied", reason = "Applied.", pagePaths = new[] { "notes/page", "notes/other", "notes/page" } })).Outcomes[1].PagePaths);

        var page = Guid.NewGuid().ToString("D");
        string Load(params string[] ids) => JsonSerializer.Serialize(new
        {
            operations = Array.Empty<object>(),
            suppressMemoryIds = Array.Empty<string>(),
            outcomes = Array.Empty<object>(),
            loadPageIds = ids
        });
        // The same page named twice asks for it once.
        Assert.Equal([Guid.Parse(page)], MemoryCuratorWorker.ParseDecision(Load(page, page)).LoadPageIds);
        Assert.Equal("loadPageIds[1] is not a page id; copy each id exactly from pageDirectory[].id. loadPageIds must contain unique canonical page ids.",
            Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(Load(page, "notes/page"))).Message);
    }

    // The rejection names what made the deferral partial (production: 5 requests failed five attempts each on the
    // generic wiki_deferred_batch message), and a misdirected outcome names the pages the batch actually writes.
    [Fact]
    public void PartialDeferralAndMisdirectedOutcomesAreRejectedWithTheirExactCause()
    {
        var lease = Guid.NewGuid();
        MemoryEditQueue.MemoryEditRequest[] batch = [.. Enumerable.Range(0, 2).Select(index => new MemoryEditQueue.MemoryEditRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MemoryEditAction.Remember, $"Durable fact {index}.", 0,
            DateTime.UtcNow, DateTime.UtcNow, lease))];
        var create = new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, "facts/new", "New", "Durable fact 0.", null, null);
        var partial = Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes(batch,
            new MemoryCuratorWorker.ParsedCuratorDecision([create], [])
            {
                Outcomes = [new(batch[0].Id, "applied", "Added.", ["facts/new"]), new(batch[1].Id, "deferred", "Needs context.", [])]
            }, []));
        Assert.Equal($"wiki_deferred_batch (outcomes): Some requests are deferred while others are not ({batch[0].Id:D} is applied). Either give every request a final outcome, or defer all of them. An unfinished ordered batch must defer every request with a reason and no page writes, suppressions or destination paths.",
            partial.Message);
        var misdirected = Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes(batch,
            new MemoryCuratorWorker.ParsedCuratorDecision([create], [])
            {
                Outcomes = [new(batch[0].Id, "applied", "Added.", ["facts/new"]), new(batch[1].Id, "applied", "Added.", ["facts/other"])]
            }, []));
        Assert.StartsWith($"wiki_outcome_target ({batch[1].Id}): pagePaths names facts/other, which is neither a supplied existing page nor written by this batch (this batch writes facts/new).",
            misdirected.Message);
        var unwritten = Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes(batch,
            new MemoryCuratorWorker.ParsedCuratorDecision([create], [])
            {
                Outcomes = [new(batch[0].Id, "applied", "Added.", ["facts/new"]), new(batch[1].Id, "applied", "Added.", ["facts/old"])]
            }, [new("facts/old", Guid.NewGuid(), DateTime.UtcNow)]));
        Assert.StartsWith($"wiki_outcome_target ({batch[1].Id}): applied, but its pagePaths [facts/old] name no page written by this batch (this batch writes facts/new).",
            unwritten.Message);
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
    public void OperationsBindCanonicalPathsToOnlyTheSuppliedImmutablePageSnapshot()
    {
        var version = DateTime.Parse(Timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind);
        var supplied = MemoryCuratorWorker.SelectContextPages(
            [new MemoryWikiStore.WikiPage(Guid.Parse(Id), "notes/page", "Title", "Original body.", version, version)]).ToArray();
        var existing = MemoryCuratorWorker.ParseDecision(Operation("  Notes/Page  "), supplied);
        var updated = Assert.Single(existing.Operations);
        Assert.Equal(Guid.Parse(Id), updated.ExistingPageId);
        Assert.Equal(version, updated.ExistingUpdatedAt);
        Assert.Equal("notes/page", updated.Path);

        var deleted = Assert.Single(MemoryCuratorWorker.ParseDecision(DeleteOperation("notes/page"), supplied).Operations);
        Assert.Equal(CuratorPageAction.Delete, deleted.Action);
        Assert.Equal(updated.ExistingPageId, deleted.ExistingPageId);
        Assert.Equal(updated.ExistingUpdatedAt, deleted.ExistingUpdatedAt);

        var created = Assert.Single(MemoryCuratorWorker.ParseDecision(Operation("new/page"), supplied).Operations);
        Assert.Null(created.ExistingPageId);
        Assert.Null(created.ExistingUpdatedAt);
        Assert.Null(Assert.Single(Parse(Operation("notes/page")).Operations).ExistingPageId);
        var missing = Assert.Throws<WikiEditorialException>(() => Parse(DeleteOperation("notes/page")));
        Assert.Contains(missing.Issues, issue => issue.Code == "wiki_page_context");

        // Binding retains the observed version; a later context/version cannot
        // silently retarget an already parsed operation to a newer snapshot.
        supplied[0] = supplied[0] with { PageUpdatedAt = version.AddTicks(1) };
        Assert.Equal(version, updated.ExistingUpdatedAt);
        Assert.Equal(Guid.Parse(Id), updated.ExistingPageId);
        supplied[0] = supplied[0] with { PageId = Guid.NewGuid(), PageUpdatedAt = version };
        Assert.Equal(Guid.Parse(Id), updated.ExistingPageId);
        Assert.Equal(version, updated.ExistingUpdatedAt);
    }

    [Fact]
    public void OperationsRequireExactShapeAndUniqueNormalizedPaths()
    {
        var suppressed = Parse($"{{\"operations\":[],\"suppressMemoryIds\":[\"{Id}\"]}}");
        Assert.Equal(Guid.Parse(Id), Assert.Single(suppressed.SuppressedMemoryIds));
        // The same memory named twice is withdrawn once.
        Assert.Equal([Guid.Parse(Id)], Parse($"{{\"operations\":[],\"suppressMemoryIds\":[\"{Id}\",\"{Id}\"]}}").SuppressedMemoryIds);
        AssertInvalid("{\"operations\":[],\"suppressMemoryIds\":[\"notes/page\"]}");
        AssertInvalid(Operation("page", ",\"existingPageId\":null"));
        AssertInvalid(Operation("page", $",\"existingPageId\":\"{Id}\",\"existingUpdatedAt\":\"{Timestamp}\""));
        AssertInvalid(Operation("page", ",\"existingUpdatedAt\":null"));
        AssertInvalid(Operation("page", ",\"extra\":true"));
        AssertInvalid("{\"operations\":[{\"action\":\"delete\",\"path\":\"notes/page\",\"existingPageId\":null,\"existingUpdatedAt\":null}],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[{\"action\":\"upsert\",\"path\":\"page\",\"title\":\"Title\"}],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[],\"extra\":true}");
        AssertInvalid("{\"operations\":[],\"operations\":[],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[" + string.Join(',', Enumerable.Range(0, 6)
            .Select(index => OperationObject($"page-{index}"))) + "],\"suppressMemoryIds\":[]}");
        AssertInvalid("{\"operations\":[" + OperationObject("Mixed/Path") + "," +
            OperationObject("mixed/path") + "],\"suppressMemoryIds\":[]}");
        // A verbatim repeat collapses (MemoryCuratorAppendTests); two different bodies for one path still conflict.
        AssertInvalid("{\"operations\":[" + OperationObject("same") + "," +
            OperationObject("same", markdown: "A different body.") + "],\"suppressMemoryIds\":[]}");
    }

    [Fact]
    public void Operations_EnforceBoundsAndJsonDepth()
    {
        AssertInvalid(Operation("page", markdown: new string('é', 524_289)));
        AssertInvalid(Operation(new string('a', MemoryWikiValidation.MaxPathLength + 1)));
        AssertInvalid(Operation("page", title: new string('t', MemoryWikiValidation.MaxTitleLength + 1)));
        Assert.Single(Parse(Operation("unicode-title", title:
            string.Concat(Enumerable.Repeat("😀", MemoryWikiValidation.MaxTitleLength)))).Operations);
        AssertInvalid(Operation("unicode-title", title:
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
    public void ContextSelectionRejectsConflictingSnapshotsBeforeInference()
    {
        var at = DateTime.UtcNow;
        var first = new MemoryWikiStore.WikiPage(Guid.NewGuid(), "facts/editor", "Editor", "Vim.", at, at);
        var recreated = first with { Id = Guid.NewGuid(), Markdown = "Emacs." };
        var relocated = first with { Path = "facts/other-editor" };
        foreach (var conflict in new[] { recreated, relocated })
        {
            var error = Assert.Throws<MemoryCuratorWorker.CuratorContextConflictException>(() =>
                MemoryCuratorWorker.SelectContextPages([first, conflict]));
            Assert.Equal("edit_conflict", MemoryCuratorWorker.FailureCategory(error));
        }
        Assert.Equal(first.Id, Assert.Single(MemoryCuratorWorker.SelectContextPages([first])).PageId);
    }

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

    // A change review's gates judge the decision against every conflict page: loading a further page may displace the
    // others, never those. Before, the loaded page took a conflict page's room and the decision was checked without it.
    [Fact]
    public void ContextExpansion_KeepsTheConflictPagesAndRefusesAPageThatDoesNotFitBesideThem()
    {
        var timestamp = new DateTime(2026, 8, 21, 13, 57, 0, DateTimeKind.Utc);
        const int Third = MemoryCuratorWorker.MaxContextUtf8Bytes / 3;
        var conflict = Page("conflict", new string('c', Third), timestamp);
        var other = Page("other", new string('o', Third), timestamp);
        var context = MemoryCuratorWorker.SelectContextPages([conflict, other]);

        Assert.Equal(["conflict", "loaded"], MemoryCuratorWorker.ExpandContext(context,
            [Page("loaded", new string('l', Third + 1_000), timestamp)], [conflict]).Select(page => page.Path));
        var refused = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ExpandContext(context,
            [Page("loaded", new string('l', 2 * Third), timestamp)], [conflict]));
        Assert.Equal("wiki_context_capacity", Assert.Single(refused.Issues).Code);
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
            contextService, new ProviderStatusProbe(factory), transport, new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))]);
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

    private static void AssertInvalid(string json) => Assert.Throws<ProviderProtocolException>(() => Parse(json));

    private static string Operation(
        string path, string extra = "", string title = "Title", string markdown = "body") =>
        "{\"operations\":[" + OperationObject(path, extra, title, markdown) + "],\"suppressMemoryIds\":[]}";

    private static string OperationObject(
        string path, string extra = "", string title = "Title", string markdown = "body") =>
        JsonSerializer.Serialize(new { action = "upsert", path, title, markdown })[..^1] + extra + "}";

    private static string DeleteOperation(string path) =>
        JsonSerializer.Serialize(new
        {
            operations = new[] { new { action = "delete", path } },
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
