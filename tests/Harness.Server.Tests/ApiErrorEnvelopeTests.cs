using System.Net;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ApiErrorEnvelopeTests : IClassFixture<ApiErrorFactory>
{
    private readonly HttpClient _client;
    private readonly ApiErrorFactory _factory;

    public ApiErrorEnvelopeTests(ApiErrorFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task UnknownApiRoute_ReturnsEnvelope()
    {
        using var response = await _client.GetAsync("/api/does-not-exist");

        await AssertEnvelopeAsync(response, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task FailedGuidRouteConstraint_ReturnsEnvelope()
    {
        using var response = await _client.DeleteAsync("/api/agents/not-a-guid");

        await AssertEnvelopeAsync(response, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UnsupportedMethod_ReturnsEnvelope()
    {
        using var response = await _client.PostAsync("/api/health/live", content: null);

        await AssertEnvelopeAsync(response, HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task MalformedJson_ReturnsEnvelope()
    {
        using var response = await _client.PostAsync(
            "/api/agents",
            new StringContent("{", Encoding.UTF8, "application/json"));

        await AssertEnvelopeAsync(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MissingJsonBody_ReturnsEnvelope()
    {
        using var response = await _client.PostAsync("/api/agents", content: null);

        await AssertEnvelopeAsync(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UnsupportedMediaType_ReturnsEnvelope()
    {
        using var response = await _client.PostAsync(
            "/api/agents",
            new StringContent("name=agent", Encoding.UTF8, "text/plain"));

        await AssertEnvelopeAsync(response, HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task ExplicitValidation_PreservesSafeEndpointDetail()
    {
        using var response = await _client.PostAsync(
            "/api/agents",
            new StringContent("{\"name\":\"\",\"systemPrompt\":\"safe\"}", Encoding.UTF8, "application/json"));
        using var body = await ReadEnvelopeAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "Name must contain 1 to 100 characters after trimming.",
            body.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("POST", "/api/agents", "{\"name\":\"bad\\u0000name\",\"systemPrompt\":\"\"}")]
    [InlineData("POST", "/api/agents", "{\"name\":\"valid\",\"systemPrompt\":\"bad\\u0000prompt\"}")]
    [InlineData("PUT", "/api/agents/11111111-1111-1111-1111-111111111111", "{\"name\":\"bad\\u0000name\",\"systemPrompt\":\"\"}")]
    [InlineData("POST", "/api/agents/11111111-1111-1111-1111-111111111111/conversations", "{\"title\":\"bad\\u0000title\"}")]
    [InlineData("PUT", "/api/conversations/11111111-1111-1111-1111-111111111111", "{\"title\":\"bad\\u0000title\"}")]
    [InlineData("POST", "/api/conversations/11111111-1111-1111-1111-111111111111/messages", "{\"content\":\"bad\\u0000input\"}")]
    [InlineData("POST", "/api/conversations/11111111-1111-1111-1111-111111111111/turns", "{\"content\":\"bad\\u0000input\"}")]
    [InlineData("POST", "/api/conversations/11111111-1111-1111-1111-111111111111/turns", "{\"content\":\"valid\",\"requestId\":\"bad\\u0000id\"}")]
    [InlineData("POST", "/api/conversations/11111111-1111-1111-1111-111111111111/context-estimate", "{\"candidateMessage\":\"bad\\u0000input\"}")]
    [InlineData("POST", "/api/runs/11111111-1111-1111-1111-111111111111/steer", "{\"content\":\"bad\\u0000input\",\"requestId\":\"valid\"}")]
    [InlineData("POST", "/api/runs/11111111-1111-1111-1111-111111111111/steer", "{\"content\":\"valid\",\"requestId\":\"bad\\u0000id\"}")]
    public async Task UnpersistableRequestTextIsRejectedBeforeDatabaseAccess(string method, string path, string json)
    {
        // Endpoint dependencies require a configured connection string at construction.
        // An unreachable database proves validation runs before any database access.
        await using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting(
            "ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=validation_only;Username=validation_only;Timeout=1"));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        using var response = await client.SendAsync(request);
        using var body = await ReadEnvelopeAsync(response);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task SseFailureBeforeOpening_ReturnsEnvelope()
    {
        await using var factory = new ApiErrorFactory();
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<AssistantDeltaBroadcaster>().Dispose();

        using var response = await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/events");

        await AssertEnvelopeAsync(response, HttpStatusCode.ServiceUnavailable);
        Assert.NotEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task UnexpectedExceptionBeforeResponse_ReturnsSafeEnvelope()
    {
        using var response = await _client.GetAsync("/api/test/error-envelope/throw");
        var text = await response.Content.ReadAsStringAsync();

        await AssertEnvelopeAsync(response, HttpStatusCode.InternalServerError, text);
        Assert.DoesNotContain("sensitive implementation detail", text, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), text, StringComparison.Ordinal);
        Assert.Contains(
            _factory.LogEntries,
            entry => entry.Exception?.ToString().Contains(
                "sensitive implementation detail",
                StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task SuccessfulJsonResponse_IsUnchanged()
    {
        using var response = await _client.GetAsync("/api/health/live");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("live", body.RootElement.GetProperty("status").GetString());
        Assert.False(body.RootElement.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("/api/health/live", HttpStatusCode.OK)]
    [InlineData("/api/does-not-exist", HttpStatusCode.NotFound)]
    [InlineData("/api/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task ApiResponses_DefaultToNoStore(string path, HttpStatusCode expectedStatus)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task ApiResponses_KeepEndpointCachePolicy()
    {
        using var response = await _client.GetAsync("/api/test/error-envelope/cacheable");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cacheControl = response.Headers.CacheControl!;
        Assert.True(cacheControl.Private);
        Assert.Equal(TimeSpan.FromSeconds(60), cacheControl.MaxAge);
        Assert.False(cacheControl.NoStore);
    }

    [Fact]
    public async Task NoContentResponse_IsUnchanged()
    {
        using var response = await _client.DeleteAsync("/api/test/error-envelope/no-content");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ReadinessFailure_PreservesStructuredFieldsAndAddsError()
    {
        using var response = await _client.GetAsync("/api/health/ready");
        using var body = await ReadEnvelopeAsync(response);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("not_ready", body.RootElement.GetProperty("status").GetString());
        Assert.Equal("unavailable", body.RootElement.GetProperty("database").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("error").GetString()));
    }

    private static async Task AssertEnvelopeAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string? text = null)
    {
        using var body = await ReadEnvelopeAsync(response, text);
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Contains("json", response.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.String, body.RootElement.GetProperty("error").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("error").GetString()));
        Assert.Equal(new[] { "error" }, body.RootElement.EnumerateObject().Select(property => property.Name));
    }

    private static async Task<JsonDocument> ReadEnvelopeAsync(HttpResponseMessage response, string? text = null) =>
        JsonDocument.Parse(text ?? await response.Content.ReadAsStringAsync());
}

public sealed class ApiErrorFactory : WebApplicationFactory<Program>
{
    private readonly RecordingLoggerProvider _loggerProvider = new();

    internal IReadOnlyCollection<LogEntry> LogEntries => _loggerProvider.Entries;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureLogging(logging => logging.AddProvider(_loggerProvider));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<ICodexStartupAdmission>();
            services.AddSingleton<ICodexStartupAdmission, TestCodexStartupAdmission>();
            services.RemoveAll<CurrentIdentity>();
            services.AddSingleton(new CurrentIdentity(TestApplicationFactory.User));
        });
        builder.ConfigureTestServices(services =>
            services.AddSingleton<IStartupFilter, ErrorEnvelopeTestStartupFilter>());
    }

    private sealed class ErrorEnvelopeTestStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.UseWhen(
                context => context.Request.Path == "/api/test/error-envelope/throw",
                branch => branch.Run(_ => throw new InvalidOperationException("sensitive implementation detail")));
            app.UseWhen(
                context => context.Request.Path == "/api/test/error-envelope/cacheable",
                branch => branch.Run(context =>
                {
                    context.Response.Headers.CacheControl = "private, max-age=60";
                    return context.Response.WriteAsync("cacheable");
                }));
            app.UseWhen(
                context => context.Request.Path == "/api/test/error-envelope/no-content",
                branch => branch.Run(context =>
                {
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return Task.CompletedTask;
                }));
        };
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        internal ConcurrentBag<LogEntry> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Entries);

        public void Dispose() { }
    }

    private sealed class RecordingLogger(ConcurrentBag<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Add(new LogEntry(logLevel, exception, formatter(state, exception)));
    }
}

internal sealed record LogEntry(LogLevel Level, Exception? Exception, string Message);
