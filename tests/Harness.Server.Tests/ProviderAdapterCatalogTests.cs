using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderAdapterCatalogTests
{
    [Fact]
    public void Resolve_ReturnsStaticLlamaCppAdapter()
    {
        var contextService = new LlamaCppContextService(
            new StubHttpClientFactory(),
            new LlamaCppSettings(
                new Uri("http://legacy.invalid/"),
                "legacy-model",
                TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var adapter = new LlamaCppProviderAdapter(
            contextService,
            new ProviderStatusProbe(new StubHttpClientFactory()));
        var catalog = new ProviderAdapterCatalog(adapter);

        Assert.Same(adapter, catalog.Resolve(ProviderTypes.LlamaCpp));
        Assert.Equal(ProviderTypes.LlamaCpp, adapter.ProviderType);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("")]
    [InlineData("LLAMA.CPP")]
    public void Resolve_FailsClosedForUnknownProviderType(string providerType)
    {
        var contextService = new LlamaCppContextService(
            new StubHttpClientFactory(),
            new LlamaCppSettings(
                new Uri("http://legacy.invalid/"),
                "legacy-model",
                TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var catalog = new ProviderAdapterCatalog(new LlamaCppProviderAdapter(
            contextService,
            new ProviderStatusProbe(new StubHttpClientFactory())));

        Assert.Throws<UnsupportedProviderTypeException>(() => catalog.Resolve(providerType));
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("Provider calls are not expected in catalog resolution tests.");
    }
}
