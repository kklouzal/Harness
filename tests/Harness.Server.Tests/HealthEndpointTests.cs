using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class HealthEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly TestApplicationFactory _factory;

    public HealthEndpointTests(TestApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Live_DoesNotDependOnDatabase()
    {
        using var response = await _client.GetAsync("/api/health/live");
        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("live", body?.Status);
    }

    [Fact]
    public async Task Ready_IsServiceUnavailableWithoutDatabaseConfiguration()
    {
        using var response = await _client.GetAsync("/api/health/ready");
        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("not_ready", body?.Status);
        Assert.Equal("unavailable", body?.Database);
        Assert.False(string.IsNullOrWhiteSpace(body?.Error));
    }

    [Fact]
    public void OpenAiCompatibleContextClientHasNoIndependentDeadline()
    {
        using var providerClient = _factory.Services
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(OpenAiCompatibleContextService.HttpClientName);

        Assert.Equal(Timeout.InfiniteTimeSpan, providerClient.Timeout);
    }

    private sealed record HealthResponse(string Status, string? Database = null, string? Error = null);
}

public sealed class TestApplicationFactory : WebApplicationFactory<Program>
{
    internal static readonly CurrentUser User = new(
        Guid.Parse("8e005ba6-530f-4f00-813b-093095a61fa8"),
        "Test User");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<ICodexStartupAdmission>();
            services.AddSingleton<ICodexStartupAdmission, TestCodexStartupAdmission>();
            services.RemoveAll<CurrentIdentity>();
            services.AddSingleton(new CurrentIdentity(User));
        });
    }
}
