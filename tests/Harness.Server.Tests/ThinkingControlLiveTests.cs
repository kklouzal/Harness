using Xunit;

namespace Harness.Server.Tests;

public sealed class ThinkingControlLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConfiguredEndpointDiscoversControlWithoutGeneration()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_THINKING_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_THINKING_MODEL");
        var type = Environment.GetEnvironmentVariable("HARNESS_TEST_THINKING_PROVIDER_TYPE");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model)
            || type is not (ProviderTypes.Vllm or ProviderTypes.LlamaCpp or ProviderTypes.TensorFold))
            Assert.Skip("Set HARNESS_TEST_THINKING_BASE_URL, MODEL, and PROVIDER_TYPE for a tokenization-only discovery test.");
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Discovery test", type!,
            new Uri(endpoint!), model!, TimeSpan.FromSeconds(10), true, 0);
        var discovery = new ThinkingControlDiscovery(new Factory());
        var result = await discovery.ResolveAsync(provider, TestContext.Current.CancellationToken);
        // TensorFold's launcher advertises a control. llama.cpp advertises effort levels, and an off control only
        // when "none" is one of them. vLLM advertises nothing.
        if (type == ProviderTypes.TensorFold) Assert.NotNull(result.Keyword);
        if (type == ProviderTypes.Vllm) Assert.Null(result.Keyword);
        if (result.Keyword is not null) Assert.Equal("native-metadata", result.Source);
        output.WriteLine("selections={0}", string.Join(',',
            await discovery.ResolveReasoningEffortsAsync(provider, TestContext.Current.CancellationToken)));
        output.WriteLine("keyword={0}; top_level={1}; on={2}; off={3}; source={4}",
            result.Keyword ?? "none", result.IsTopLevel, result.OnValue?.ToString() ?? "unset", result.OffValue?.ToString() ?? "unset", result.Source);
    }

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new NoGenerationHandler());
    }
    private sealed class NoGenerationHandler : DelegatingHandler
    {
        internal NoGenerationHandler() : base(new HttpClientHandler()) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(request.RequestUri!.AbsolutePath.EndsWith("/tokenizer_info", StringComparison.Ordinal)
                || request.RequestUri.AbsolutePath.EndsWith("/props", StringComparison.Ordinal)
                || request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal)
                || request.RequestUri.AbsolutePath.EndsWith("/v1/chat/completions/input_tokens", StringComparison.Ordinal)
                || request.RequestUri.AbsolutePath.EndsWith("/apply-template", StringComparison.Ordinal));
            return base.SendAsync(request, cancellationToken);
        }
    }
}
