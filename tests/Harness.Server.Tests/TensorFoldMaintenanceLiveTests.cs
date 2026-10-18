using Xunit;

namespace Harness.Server.Tests;

// Opt-in tokenization only: the handler rejects every generation or other route.
public sealed class TensorFoldMaintenanceLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task NativeBridgeCountsProductionMaintenanceWindowsWithoutGeneration()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_TENSORFOLD_BASE_URL and HARNESS_TEST_TENSORFOLD_MODEL for count-only maintenance checks.");
        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Count-only maintenance fixture",
            ProviderTypes.TensorFold, baseUrl!, model!, TimeSpan.FromSeconds(5), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);
        using var factory = new CountOnlyFactory();
        // This transport oracle counts only its three real maintenance requests.
        // Profile discovery has separate coverage; retain the explicit Boolean provider contract.
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory,
            ThinkingTestConfiguration.UnavailableMetadata());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        Task<int> Count(IReadOnlyList<HarnessMessage> messages) => adapter.CountPromptTokensAsync(provider,
            messages, HarnessToolChoice.Auto, HarnessToolCatalog.All, new(), deadline.Token);
        var measurement = await MaintenancePromptMeasurement.CreateAsync(
            [HarnessMessage.User("Maintenance fixture retained user query.")], Count, provider.Type);
        var assistant = await measurement.WeightAsync(
            [HarnessMessage.Instruction(""), HarnessMessage.Assistant("A retained assistant fragment.")]);
        var toolPair = await measurement.WeightAsync(
            [HarnessMessage.Instruction(""), HarnessMessage.Assistant(null,
                [new HarnessToolCall("fixture-call", ContextTools.StatusName, "{}")]),
                HarnessMessage.ToolResult("fixture-call", "Completed context-status fixture.")]);
        Assert.Equal(3, factory.Handler.Requests);
        Assert.Equal(200, factory.Handler.LastStatus);
        Assert.True(measurement.BaseWindowTokens > 0);
        Assert.True(assistant > 0);
        Assert.True(toolPair > 0);
        // Production service validates native model identity, positive context
        // maximum and harness_tokenizer_version==1 before returning any count.
        output.WriteLine("native_count_only_passed; requests=3; status={0}; verified_model={1}; tokenizer_version=1; baseline={2}; assistant_weight={3}; tool_pair_weight={4}",
            factory.Handler.LastStatus, provider.Model, measurement.BaseWindowTokens, assistant, toolPair);
    }

    private sealed class CountOnlyFactory : IHttpClientFactory, IDisposable
    {
        internal CountOnlyHandler Handler { get; } = new();
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenAiCompatibleContextService.HttpClientName, name);
            return new HttpClient(Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
        public void Dispose() => Handler.Dispose();
    }

    private sealed class CountOnlyHandler() : DelegatingHandler(new HttpClientHandler())
    {
        internal int Requests { get; private set; }
        internal int LastStatus { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/v1/tokenize", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            Assert.True(request.Content!.Headers.ContentLength > 0);
            Assert.False(request.Headers.TransferEncodingChunked is true);
            Requests++;
            var response = await base.SendAsync(request, token);
            LastStatus = (int)response.StatusCode;
            return response;
        }
    }
}
