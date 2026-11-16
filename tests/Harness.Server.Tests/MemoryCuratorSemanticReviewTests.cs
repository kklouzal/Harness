using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryCuratorSemanticReviewTests
{
    private const string Approval = """{"assessment":{"approved":true,"issues":[]}}""";

    [Fact]
    public void ParsesAnApprovalAndAnImmutableBoundedRejection()
    {
        var approved = MemoryCuratorSemanticReview.Parse(Approval, 1);
        Assert.True(approved.Approved);
        Assert.Empty(approved.Issues);
        var rejected = MemoryCuratorSemanticReview.Parse("""
            {"assessment":{"approved":false,"issues":[
                {"operationIndex":1,"code":"missing_qualification"},
                {"operationIndex":0,"code":"outcome_not_supported"}]}}
            """, 2);
        Assert.False(rejected.Approved);
        Assert.Equal([new MemoryCuratorSemanticReview.Issue(1, "missing_qualification"),
            new MemoryCuratorSemanticReview.Issue(0, "outcome_not_supported")], rejected.Issues);
        Assert.Throws<NotSupportedException>(() => ((IList<MemoryCuratorSemanticReview.Issue>)rejected.Issues)
            .Add(new(0, "unsupported_claim")));
        Assert.Contains("actual retained pages and new material", MemoryCuratorSemanticReview.FeedbackFor("outcome_not_supported"));
        Assert.Throws<ArgumentException>(() => MemoryCuratorSemanticReview.FeedbackFor("model_authored_instruction"));
    }

    [Theory]
    [InlineData("[]", "the root must hold exactly assessment")]
    [InlineData("{}", "the root must hold exactly assessment")]
    [InlineData("{\"assessment\":{\"approved\":true,\"issues\":[]},\"extra\":0}", "the root must hold exactly assessment")]
    [InlineData("{\"assessment\":{\"approved\":true,\"issues\":[]},\"assessment\":{\"approved\":true,\"issues\":[]}}", "the root must hold exactly assessment")]
    [InlineData("{\"assessment\":{\"approved\":true,\"approved\":false,\"issues\":[]}}", "assessment must hold exactly a boolean approved and an issues array")]
    [InlineData("{\"assessment\":{\"approved\":true,\"issues\":[],\"reason\":\"secret-marker\"}}", "assessment must hold exactly a boolean approved and an issues array")]
    [InlineData("{\"assessment\":{\"approved\":\"true\",\"issues\":[]}}", "assessment must hold exactly a boolean approved and an issues array")]
    [InlineData("{\"assessment\":{\"approved\":true,\"issues\":null}}", "assessment must hold exactly a boolean approved and an issues array")]
    [InlineData("{\"assessment\":{\"approved\":false,\"issues\":[]}}", "a rejection has no issues")]
    [InlineData("{\"assessment\":{\"approved\":true,\"issues\":[{\"operationIndex\":0,\"code\":\"unsupported_claim\"}]}}", "an approval has issues")]
    [InlineData("```json\n{\"assessment\":{\"approved\":true,\"issues\":[]}}\n```", "the answer is not valid bounded JSON")]
    public void RejectsMalformedShapesWithoutPromotingCritiqueToAProposerProtocolFailure(string json, string rule)
    {
        var error = Assert.Throws<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.Parse(json, 2));
        Assert.IsNotAssignableFrom<ProviderProtocolException>(error);
        // The diagnostic names the broken rule (docs/memory.md), in Core text only.
        Assert.Equal("Memory semantic reviewer violated its bounded assessment contract: " + rule + ".", error.Message);
        Assert.DoesNotContain("secret-marker", error.ToString());
    }

    [Theory]
    [InlineData("{\"operationIndex\":-1,\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":2,\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":1.5,\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":2147483648,\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":\"0\",\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":null,\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":0,\"operationIndex\":1,\"code\":\"unsupported_claim\"}")]
    [InlineData("{\"operationIndex\":0,\"code\":\"unknown\"}")]
    [InlineData("{\"operationIndex\":0,\"code\":42}")]
    [InlineData("{\"operationIndex\":0,\"code\":\"unsupported_claim\",\"code\":\"missing_qualification\"}")]
    [InlineData("{\"operationIndex\":0,\"code\":\"unsupported_claim\",\"reason\":\"secret-marker\"}")]
    public void RejectsInvalidIssueIdentitiesNumbersAndCodes(string issue)
    {
        var error = Assert.Throws<CuratorReviewProtocolException>(() =>
            MemoryCuratorSemanticReview.Parse("{\"assessment\":{\"approved\":false,\"issues\":[" + issue + "]}}", 2));
        Assert.DoesNotContain("secret-marker", error.ToString());
        Assert.EndsWith(": an issue needs exactly an operationIndex from 0 to 1 and a listed code.", error.Message);
    }

    [Fact]
    public void EnforcesResponseAndIssueBoundsAndUsesOneCodeAuthority()
    {
        var schema = MemoryCuratorSemanticReview.Schema(5).Schema;
        var branches = schema.GetProperty("properties").GetProperty("assessment").GetProperty("anyOf");
        Assert.True(branches[0].GetProperty("properties").GetProperty("approved").GetProperty("const").GetBoolean());
        Assert.Equal(0, branches[0].GetProperty("properties").GetProperty("issues").GetProperty("maxItems").GetInt32());
        var issueSchema = branches[1].GetProperty("properties").GetProperty("issues").GetProperty("items");
        Assert.Equal([0, 1, 2, 3, 4], issueSchema.GetProperty("properties").GetProperty("operationIndex")
            .GetProperty("enum").EnumerateArray().Select(value => value.GetInt32()));
        var codes = issueSchema.GetProperty("properties").GetProperty("code").GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()!).ToArray();
        // The tuned six, withdrawn_knowledge_restored and withdrawal_written_as_fact (round 38); the change review's codes are
        // its own schema's (design 8).
        Assert.Equal(8, codes.Length);
        Assert.Contains("withdrawn_knowledge_restored", codes);
        Assert.Contains("withdrawal_written_as_fact", codes);
        Assert.DoesNotContain("authority_exceeded", codes);
        foreach (var code in codes)
        {
            Assert.NotEmpty(MemoryCuratorSemanticReview.FeedbackFor(code));
            var parsed = MemoryCuratorSemanticReview.Parse(JsonSerializer.Serialize(new
            { assessment = new { approved = false, issues = new[] { new { operationIndex = 4, code } } } }), 5);
            Assert.Equal(code, Assert.Single(parsed.Issues).Code);
        }
        var tooMany = JsonSerializer.Serialize(new
        { assessment = new { approved = false, issues = Enumerable.Range(0, 6).Select(_ => new { operationIndex = 0, code = "unsupported_claim" }) } });
        Assert.EndsWith(": more issues than the operation limit.",
            Assert.Throws<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.Parse(tooMany, 1)).Message);
        Assert.EndsWith(": the answer has NUL or invalid Unicode or exceeds its byte bound.",
            Assert.Throws<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.Parse(
                Approval + new string(' ', MemoryCuratorSemanticReview.MaximumContentBytes), 1)).Message);
        Assert.Throws<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.Parse(
            "{\"assessment\":{\"approved\":false,\"issues\":[{\"operationIndex\":0,\"code\":\"unsupported_claim\\u0000\"}]}}", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryCuratorSemanticReview.Schema(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryCuratorSemanticReview.Schema(6));
    }

    [Fact]
    public async Task ActualAdapterCountsAndGeneratesWithIdenticalThinkingSchemaAndBackgroundPolicy()
    {
        var factory = Factory(Approval);
        var provider = Provider();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var result = await MemoryCuratorSemanticReview.AssessAsync(new([adapter]), provider, "{\"immutable_source\":true}", 2,
            HarnessPromptCaching.PreferReuse, TestContext.Current.CancellationToken);
        Assert.True(result.Approved);
        using var count = JsonDocument.Parse(Assert.Single(factory.Requests, request => request.Path.EndsWith("/tokenize", StringComparison.Ordinal)).Body!);
        using var generation = JsonDocument.Parse(Assert.Single(factory.Requests, request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)).Body!);
        foreach (var payload in new[] { count.RootElement, generation.RootElement })
        {
            Assert.True(payload.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            Assert.Equal(ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 8192), payload.GetProperty("thinking_budget").GetInt32());
            Assert.Equal("memory_curator_semantic_review", payload.GetProperty("response_format").GetProperty("json_schema").GetProperty("name").GetString());
            Assert.Equal(MemoryCuratorSemanticReview.Prompt, payload.GetProperty("messages")[0].GetProperty("content").GetString());
            Assert.Equal("{\"immutable_source\":true}", payload.GetProperty("messages")[1].GetProperty("content").GetString());
        }
        Assert.Equal(count.RootElement.GetProperty("response_format").GetRawText(), generation.RootElement.GetProperty("response_format").GetRawText());
        Assert.Equal("background", generation.RootElement.GetProperty("priority").GetString());
        Assert.Equal(MemoryCuratorSemanticReview.AnswerTokens + 2048, generation.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task ByteAndContextAdmissionFailuresDoNotGenerateAnApproval()
    {
        var oversizedFactory = Factory(Approval);
        var oversizedAdapter = TensorFoldProviderAdapterTests.CreateAdapter(oversizedFactory, ThinkingTestConfiguration.UnavailableMetadata());
        await Assert.ThrowsAsync<ProviderContextUnavailableException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([oversizedAdapter]), Provider(), new string('x', MemoryCuratorSemanticReview.MaximumInputBytes), 1,
            HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken));
        Assert.Empty(oversizedFactory.Requests);

        var contextFactory = Factory(Approval, promptTokens: 6000);
        var contextAdapter = TensorFoldProviderAdapterTests.CreateAdapter(contextFactory, ThinkingTestConfiguration.UnavailableMetadata());
        await Assert.ThrowsAsync<ProviderContextUnavailableException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([contextAdapter]), Provider(), "{}", 1, HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(contextFactory.Requests, request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("length", "{\"assessment\":{\"approved\":true,\"issues\":[]}}")]
    [InlineData("stop", "")]
    [InlineData("stop", "{\"assessment\":{\"approved\":false,\"issues\":[]}}")]
    [InlineData("stop", "not-json")]
    public async Task InvalidOrUnfinishedReviewerResponsesFailDistinctlyWithoutAProposerRepair(string finishReason, string content)
    {
        var factory = Factory(content, finishReason: finishReason);
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var error = await Assert.ThrowsAsync<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([adapter]), Provider(), "{}", 1, HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken));
        Assert.IsNotAssignableFrom<ProviderProtocolException>(error);
        Assert.Single(factory.Requests, request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReviewerTransportFailureAndCallerCancellationRetainTheirFailureDomains()
    {
        var factory = Factory(Approval, generationFailure: new HttpRequestException("Review transport failed."));
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([adapter]), Provider(), "{}", 1, HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken));
        Assert.IsType<HttpRequestException>(error.InnerException);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([adapter]), Provider(), "{}", 1, HarnessPromptCaching.NoReuse, cancelled.Token));
    }

    [Theory]
    [InlineData("invalid_metadata")]
    [InlineData("metadata_protocol")]
    [InlineData("negative_count")]
    [InlineData("count_protocol")]
    public async Task ReviewerMetadataAndCountingProtocolFailuresCannotEscapeAsProposerFailures(string failure)
    {
        var adapter = new FaultingReviewAdapter();
        switch (failure)
        {
            case "invalid_metadata":
                adapter.Metadata = new(new(ProviderContextState.Available, 0), new(ProviderCompatibilityState.Compatible, null));
                break;
            case "metadata_protocol":
                adapter.MetadataError = new ProviderProtocolException("Reviewer metadata protocol failed.");
                break;
            case "negative_count":
                adapter.PromptCount = -1;
                break;
            case "count_protocol":
                adapter.CountError = new ProviderProtocolException("Reviewer counting protocol failed.");
                break;
        }
        var provider = Provider() with { Type = adapter.Descriptor.Type };
        var error = await Assert.ThrowsAsync<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([adapter]), provider, "{}", 1, HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken));
        Assert.IsType<ProviderProtocolException>(error.InnerException);
        Assert.IsNotAssignableFrom<ProviderProtocolException>(error);
        Assert.Equal(1, adapter.MetadataCalls);
        Assert.Equal(failure is "negative_count" or "count_protocol" ? 1 : 0, adapter.CountCalls);
        Assert.Equal(0, adapter.GenerationCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewerMetadataAndCountingUnavailabilityRetainsItsOriginalDomain(bool counting)
    {
        var original = new ProviderUnavailableException("Reviewer fixture unavailable.");
        var adapter = new FaultingReviewAdapter
        {
            MetadataError = counting ? null : original,
            CountError = counting ? original : null
        };
        var provider = Provider() with { Type = adapter.Descriptor.Type };
        var observed = await Assert.ThrowsAsync<ProviderUnavailableException>(() => MemoryCuratorSemanticReview.AssessAsync(
            new([adapter]), provider, "{}", 1, HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken));
        Assert.Same(original, observed);
        Assert.Equal(counting ? 1 : 0, adapter.CountCalls);
        Assert.Equal(0, adapter.GenerationCalls);
    }

    // Deliberately violate the capability boundary independently of transport
    // normalization. The real TensorFold HTTP adapter has separate coverage above.
    private sealed class FaultingReviewAdapter : IProviderPlugin, IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability, IProviderStructuredOutputCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new("review-protocol-fixture", "Reviewer boundary fixture",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.StructuredOutput, []);
        internal ProviderMetadata Metadata { get; set; } = new(new(ProviderContextState.Available, 8192), new(ProviderCompatibilityState.Compatible, null));
        internal int PromptCount { get; set; } = 100;
        internal Exception? MetadataError { get; set; }
        internal Exception? CountError { get; set; }
        internal int MetadataCalls { get; private set; }
        internal int CountCalls { get; private set; }
        internal int GenerationCalls { get; private set; }

        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MetadataCalls++;
            if (MetadataError is not null) throw MetadataError;
            return Task.FromResult(Metadata);
        }

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only exact plain-prompt review counting is expected.");

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Reviewer count must retain its exact options.");

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CountCalls++;
            if (CountError is not null) throw CountError;
            return Task.FromResult(PromptCount);
        }

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken) => UnexpectedGeneration();

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken) => UnexpectedGeneration();

        private Task<HarnessTextCompletion> UnexpectedGeneration()
        {
            GenerationCalls++;
            throw new InvalidOperationException("Invalid reviewer preparation must not reach generation.");
        }
    }

    private static ProviderConfig Provider() => TensorFoldContextServiceTests.Provider()
        with
    { ConfigurationJson = ThinkingTestConfiguration.Boolean };

    private static TensorFoldTestHttpClientFactory Factory(string content, int promptTokens = 100,
        string finishReason = "stop", Exception? generationFailure = null) => new((request, token) =>
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/prefix/v1/models" => TensorFoldTestHttpClientFactory.Json("{\"data\":[{\"id\":\"selected-model\"}]}"),
            "/prefix/health" => TensorFoldTestHttpClientFactory.Json("{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":8192}"),
            "/prefix/v1/tokenize" => TensorFoldTestHttpClientFactory.TokenCount(promptTokens),
            "/prefix/v1/chat/completions" => generationFailure is not null ? throw generationFailure
                : TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { index = 0, finish_reason = finishReason, message = new { role = "assistant", content } } },
                    usage = new { prompt_tokens = 100, completion_tokens = 12, total_tokens = 112 }
                })),
            _ => throw new InvalidOperationException("Unexpected semantic review protocol request.")
        });
    });
}
