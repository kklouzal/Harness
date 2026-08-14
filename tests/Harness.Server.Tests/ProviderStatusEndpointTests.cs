using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderStatusEndpointTests
{
    [Fact]
    public async Task Status_UsesExactHealthGet_AndReturnsCompactReachableShape()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/provider/status");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["model", "provider", "status"], body.RootElement.EnumerateObject().Select(x => x.Name).Order());
        Assert.Equal("llama.cpp", body.RootElement.GetProperty("provider").GetString());
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("reachable", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("http://provider.invalid/prefix/health", handler.Uri?.AbsoluteUri);
        Assert.DoesNotContain("provider.invalid", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Status_ReturnsUnavailableForNonSuccess(HttpStatusCode providerStatus)
    {
        await AssertUnavailableAsync(new StubHandler(_ => new HttpResponseMessage(providerStatus)));
    }

    [Fact]
    public async Task Status_ReturnsUnavailableForNetworkFailure()
    {
        await AssertUnavailableAsync(new StubHandler(_ => throw new HttpRequestException("sensitive provider detail")));
    }

    [Fact]
    public async Task Status_ReturnsUnavailableForBoundedTimeout()
    {
        var started = DateTime.UtcNow;
        await AssertUnavailableAsync(new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Readiness_RemainsDatabaseOnly()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Null(handler.Method);
    }

    private static async Task AssertUnavailableAsync(StubHandler handler)
    {
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/provider/status");
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unavailable", body.RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain("provider.invalid", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
    }

    private sealed class ProviderFactory(StubHandler handler) : WebApplicationFactory<Program>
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
                services.AddHttpClient("llama.cpp").ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;

        internal StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        internal StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) =>
            _response = response;

        internal HttpMethod? Method { get; private set; }
        internal Uri? Uri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            return _response(request, cancellationToken);
        }
    }
}
