using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeSettingsEndpointTests
{
    [Fact]
    public async Task GetPutRoundTripUsesRevisionAndLiveContextValidation()
    {
        var store = new MemoryRuntimeSettingsStore();
        await using var factory = new SettingsFactory(store);
        using var client = factory.CreateClient();

        Assert.Equal(new RuntimeSettings(4096, 0), await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));

        using var update = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 1024,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(new RuntimeSettings(1024, 1), await update.Content.ReadFromJsonAsync<RuntimeSettings>());
        Assert.Equal(new RuntimeSettings(1024, 1), await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));

        using var stale = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 2048,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var impossible = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 5000,
            expectedRevision = 1
        });
        Assert.Equal(HttpStatusCode.BadRequest, impossible.StatusCode);
        Assert.Equal(new RuntimeSettings(1024, 1), await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));
    }

    [Fact]
    public async Task PutRejectsStaticBoundsBeforeProviderLookup()
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new MemoryRuntimeSettingsStore(), handler);
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 0,
            expectedRevision = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
    }

    private sealed class SettingsFactory(
        MemoryRuntimeSettingsStore store,
        MetadataHandler? handler = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["LlamaCpp:BaseUrl"] = "http://provider.invalid/prefix/",
                    ["LlamaCpp:Model"] = "test-model",
                    ["LlamaCpp:RequestTimeoutSeconds"] = "120"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IRuntimeSettingsStore>();
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton<IRuntimeSettingsStore>(store);
                services.AddSingleton<IRuntimeSettingsAccessor>(store);
                services.AddHttpClient("llama.cpp").ConfigurePrimaryHttpMessageHandler(() => handler ?? new MetadataHandler());
            });
        }
    }

    private sealed class MemoryRuntimeSettingsStore : IRuntimeSettingsStore
    {
        private RuntimeSettings _value = new(4096, 0);

        public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(_value);

        public Task<RuntimeSettings?> UpdateAsync(
            int reservedCompletionTokens,
            long expectedRevision,
            CancellationToken cancellationToken = default)
        {
            if (_value.Revision != expectedRevision) return Task.FromResult<RuntimeSettings?>(null);
            _value = new RuntimeSettings(reservedCompletionTokens, expectedRevision + 1);
            return Task.FromResult<RuntimeSettings?>(_value);
        }
    }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        internal int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/prefix/props" => "{\"default_generation_settings\":{\"n_ctx\":5000}}",
                "/prefix/v1/models" => "{\"data\":[{\"id\":\"test-model\",\"meta\":{\"n_ctx_train\":5000}}]}",
                _ => "{}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
