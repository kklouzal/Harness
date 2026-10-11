using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The main conversation's transport bounds are sized for a 1,048,576-token
// window, so measured token usage, not transcript bytes, governs compaction.
public sealed class ConversationTransportBoundsTests
{
    private const int LargestSupportedWindow = 1_048_576;
    private const int FormerTransportBound = 1_048_576;

    // Tool output from a long agent run: code, JSON, logs and non-ASCII prose,
    // including characters System.Text.Json escapes by default.
    private const string MixedEvidence =
        "if (count < limit && path != \"<none>\") { Console.WriteLine($\"{path}: {count}\"); } // 'retry' + `fallback`\n" +
        "{\"status\":\"ok\",\"path\":\"src/App.cs\",\"lines\":[12,48],\"note\":\"tab\\tseparated\"}\n" +
        "[INFO] build succeeded in 4.2 s; 0 warnings, 0 errors\n" +
        "Les données restent intactes — naïve café; 上下文压缩应当依据令牌用量。\n";
    private const string CjkEvidence = "上下文压缩应当依据令牌用量而不是字节。";

    [Fact]
    public void TransportBoundsFitTheLargestSupportedWindow()
    {
        // Text binds before tokens only above 8 UTF-8 bytes per token.
        Assert.True(HarnessProviderLimits.MaxConversationContextContentBytes >= 8L * LargestSupportedWindow);
        // Default escaping measured up to 2.0x for CJK text, plus the tool catalogue.
        Assert.True(HarnessProviderLimits.MaxConversationRequestBytes
            >= 2L * HarnessProviderLimits.MaxConversationContextContentBytes + 65_536);
        // The encoded visual allowance is unchanged; visual requests add it to text.
        Assert.Equal(28 * 1024 * 1024, HarnessProviderLimits.MaxVisualInputBytes);
        Assert.Equal(HarnessProviderLimits.MaxConversationRequestBytes + HarnessProviderLimits.MaxVisualInputBytes,
            HarnessProviderLimits.MaxVisualRequestBytes);
        // Native continuation, auxiliary inputs and the Codex image frame keep their bounds.
        Assert.Equal(FormerTransportBound, HarnessProviderLimits.MaxNativeContextContentBytes);
        Assert.Equal(FormerTransportBound, HarnessProviderLimits.MaxAggregateContextContentBytes);
        Assert.Equal(4 * 1024 * 1024, HarnessProviderLimits.MaxProviderRequestBytes);
        Assert.Equal(32 * 1024 * 1024, CodexAppServerClient.MaxImageMessageBytes);
        Assert.Equal(HarnessProviderLimits.MaxNativeContextContentBytes,
            HarnessProviderLimits.ConversationContextContentBytes(nativeContinuation: true));
        Assert.Equal(HarnessProviderLimits.MaxConversationContextContentBytes,
            HarnessProviderLimits.ConversationContextContentBytes(nativeContinuation: false));
    }

    [Fact]
    public async Task MultiMebibyteTranscriptAtFortyPercentTokensIsAdmittedWithoutAnyPressure()
    {
        // About 1.6 MiB of text at 4 bytes per token is about 40% of the window.
        var messages = HarnessTranscript.CreateConversation("Follow the durable requirements.",
            (ActiveConversationCompaction?)null, History(MixedEvidence, 1_600_000), [], "Continue the task.");
        var text = HarnessTranscript.MeasureUtf8(messages);
        Assert.InRange(text, FormerTransportBound + 1, HarnessProviderLimits.MaxConversationContextContentBytes);
        var metrics = new WindowMetrics(LargestSupportedWindow, bytesPerToken: 4);
        var measurements = new List<ContextRequestMeasurement>();

        var prepared = await RunWorker.PreparePromptAsync(Provider(), messages, HarnessToolChoice.Auto,
            metrics, new StaticRuntimeSettingsAccessor(16), null, null, TestContext.Current.CancellationToken,
            maintainContext: (_, measurement) =>
            {
                measurements.Add(measurement);
                return Task.FromResult<RunWorker.PreparedPrompt?>(null);
            });

        // The byte safety net is measured against the conversation text bound, so
        // it is far below its own trigger; the exact token measurement governs.
        var bytes = Assert.Single(measurements, measurement => measurement.UsageUnit == "utf8_bytes");
        Assert.False(bytes.IsExact);
        Assert.Equal(HarnessProviderLimits.MaxConversationContextContentBytes, bytes.MaximumUsage);
        Assert.False(UnderAutomaticPressure(bytes));
        var tokens = Assert.Single(measurements, measurement => measurement.UsageUnit == "tokens");
        Assert.True(tokens.IsExact);
        Assert.Equal(LargestSupportedWindow, tokens.MaximumUsage);
        Assert.Equal(metrics.Count(messages), tokens.PromptUsage);
        Assert.InRange(tokens.PromptUsage, LargestSupportedWindow * 35L / 100, LargestSupportedWindow * 45L / 100);
        Assert.False(UnderAutomaticPressure(tokens));
        Assert.Equal(LargestSupportedWindow - metrics.Count(prepared.Messages) - 16, prepared.MaxCompletionTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NearBoundTranscriptSerializesChatAndCountRequestsWithinTheRequestBound(bool cjk)
    {
        var target = HarnessProviderLimits.MaxConversationContextContentBytes - 256 * 1024;
        var messages = HarnessTranscript.CreateConversation("Follow the durable requirements.",
            (ActiveConversationCompaction?)null, History(cjk ? CjkEvidence : MixedEvidence, target), [], "Continue the task.");
        var text = HarnessTranscript.MeasureUtf8(messages);
        Assert.InRange(text, target - 128 * 1024, HarnessProviderLimits.MaxConversationContextContentBytes);
        var cancellationToken = TestContext.Current.CancellationToken;

        // Streaming chat generation.
        var chat = OpenAiCompatibleRequestBuilder.SerializeChatRequest("selected-model", messages, true, 32_768);
        Assert.InRange(chat.Length, text, HarnessProviderLimits.MaxConversationRequestBytes);
        using (var document = JsonDocument.Parse(chat))
        {
            var projected = document.RootElement.GetProperty("messages");
            Assert.Equal(messages.Count, projected.GetArrayLength());
            Assert.Equal(messages[^2].Content, projected[messages.Count - 2].GetProperty("content").GetString());
        }

        // TensorFold exact counting sends the same chat projection to /v1/tokenize.
        var tensorFold = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal("/prefix/v1/tokenize", request.RequestUri!.AbsolutePath);
            return Task.FromResult(TensorFoldTestHttpClientFactory.TokenCount(123));
        });
        Assert.Equal(123, await TensorFoldContextServiceTests.CreateService(tensorFold, ThinkingTestConfiguration.UnavailableMetadata()).CountPromptTokensAsync(
            TensorFoldContextServiceTests.Provider() with { ConfigurationJson = ThinkingTestConfiguration.Boolean },
            messages, HarnessToolChoice.Auto, HarnessToolCatalog.All, cancellationToken));
        AssertWithinRequestBound(Assert.Single(tensorFold.Requests).Body!, text);

        // vLLM exact counting.
        var vllm = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal("/prefix/tokenize", request.RequestUri!.AbsolutePath);
            return Task.FromResult(TensorFoldTestHttpClientFactory.Json("{\"count\":456}"));
        });
        Assert.Equal(456, await new OpenAiCompatibleContextService(vllm, ThinkingTestConfiguration.UnavailableMetadata()).CountVllmPromptTokensAsync(
            CompatibleProvider(ProviderTypes.Vllm), messages, "auto", cancellationToken, HarnessToolCatalog.All));
        AssertWithinRequestBound(Assert.Single(vllm.Requests).Body!, text);

        // llama.cpp exact counting renders the template, then tokenizes the prompt.
        var rendered = string.Concat(messages.Select(message => message.Content));
        var llama = new TensorFoldTestHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("apply-template", StringComparison.Ordinal)
                ? TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new { prompt = rendered }))
                : TensorFoldTestHttpClientFactory.Json("{\"tokens\":[1,2,3]}")));
        Assert.Equal(3, await new OpenAiCompatibleContextService(llama, ThinkingTestConfiguration.UnavailableMetadata()).CountPromptTokensAsync(
            CompatibleProvider(ProviderTypes.LlamaCpp), messages, "auto", cancellationToken, HarnessToolCatalog.All));
        Assert.Equal(2, llama.Requests.Count);
        Assert.All(llama.Requests, request => AssertWithinRequestBound(request.Body!, text));
    }

    private static void AssertWithinRequestBound(string body, int text) =>
        Assert.InRange(Encoding.UTF8.GetByteCount(body), text, HarnessProviderLimits.MaxConversationRequestBytes);

    private static bool UnderAutomaticPressure(ContextRequestMeasurement measurement) =>
        measurement.PromptUsage >= ConversationCompactionPlanner.TriggerTokens(
            checked((int)measurement.MaximumUsage), new CompactionPolicySettings().TriggerPercentage)
        || !ConversationCompactionMaintenance.HasResponseHeadroom(measurement.PromptUsage,
            measurement.MaximumUsage, measurement.ReservedResponseTokens ?? 0);

    // Alternating user requests and roughly 64 KB assistant evidence messages.
    private static List<HarnessDurableMessage> History(string evidence, int bytes)
    {
        var unit = Encoding.UTF8.GetByteCount(evidence);
        var repeat = 65_536 / unit;
        var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var history = new List<HarnessDurableMessage>();
        for (var index = 0; history.Sum(message => Encoding.UTF8.GetByteCount(message.Content)) + repeat * unit < bytes; index++)
        {
            history.Add(new(Guid.NewGuid(), null, null, "user", $"Request {index}: inspect the next file.",
                start.AddSeconds(2 * index)));
            history.Add(new(Guid.NewGuid(), null, null, "assistant",
                $"EVIDENCE_{index:D4}\n" + string.Concat(Enumerable.Repeat(evidence, repeat)), start.AddSeconds(2 * index + 1)));
        }
        return history;
    }

    private static ProviderConfig Provider() => new(Guid.NewGuid(), Guid.NewGuid(), "test", ProviderTypes.TensorFold,
        new Uri("http://provider.invalid/"), "selected-model", TimeSpan.FromSeconds(30), true, 0);

    private static ProviderConfig CompatibleProvider(string type) => new(Guid.NewGuid(), Guid.NewGuid(), "test", type,
        new Uri("http://provider.invalid/prefix/"), "selected-model", TimeSpan.FromSeconds(30), true, 0,
        ConfigurationJson: ThinkingTestConfiguration.Boolean);

    private sealed class WindowMetrics(int maximum, int bytesPerToken) : IProviderPromptMetricsCapability
    {
        internal int Count(IReadOnlyList<HarnessMessage> messages) =>
            1 + HarnessTranscript.MeasureUtf8(messages) / bytesPerToken;
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, maximum),
                new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token)
        {
            HarnessTranscript.Validate(messages);
            return Task.FromResult(Count(messages));
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) => CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, token);
    }
}
