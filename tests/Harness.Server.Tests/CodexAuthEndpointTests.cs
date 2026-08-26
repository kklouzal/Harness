using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexAuthEndpointTests
{
    private static readonly DateTimeOffset ExpiresAt =
        new(2026, 8, 26, 1, 2, 3, TimeSpan.Zero);

    [Fact]
    public async Task Account_UnauthenticatedIsNormalBoundedStatus()
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                null, null, null, null, RequiresOpenaiAuth: true))
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/codex/account");
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            ["accountType", "authenticated", "email", "planType", "requiresOpenaiAuth", "usesCodexManagedCredentials"],
            body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.False(body.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.True(body.RootElement.GetProperty("requiresOpenaiAuth").GetBoolean());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("auth.json", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_ReturnsOnlyOpaqueBrowserContractAndBoundedPollingMetadata()
    {
        var service = new StubAccountService
        {
            StartLogin = _ => Task.FromResult(new CodexDeviceCodeLogin(
                "opaque-login-id", "https://auth.example.test/device", "ABCD-EFGH", ExpiresAt))
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/api/codex/device-login", null);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(
            ["expiresAt", "loginId", "maxWaitSeconds", "pollIntervalSeconds", "userCode", "verificationUrl"],
            body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal("opaque-login-id", body.RootElement.GetProperty("loginId").GetString());
        Assert.Equal("https", new Uri(body.RootElement.GetProperty("verificationUrl").GetString()!).Scheme);
        Assert.Equal(CodexAuthEndpoints.MaxPollWaitSeconds,
            body.RootElement.GetProperty("maxWaitSeconds").GetInt32());
        Assert.Equal(CodexAuthEndpoints.SuggestedPollIntervalSeconds,
            body.RootElement.GetProperty("pollIntervalSeconds").GetInt32());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Pending", HttpStatusCode.OK, "pending")]
    [InlineData("Succeeded", HttpStatusCode.OK, "succeeded")]
    [InlineData("Failed", HttpStatusCode.OK, "failed")]
    [InlineData("Expired", HttpStatusCode.Gone, null)]
    [InlineData("Unavailable", HttpStatusCode.ServiceUnavailable, null)]
    public async Task Poll_MapsCompletionStatesWithoutProtocolDetails(
        string stateName,
        HttpStatusCode expectedStatus,
        string? expectedState)
    {
        var state = Enum.Parse<CodexLoginCompletionState>(stateName);
        var service = new StubAccountService
        {
            PollLogin = (_, _, _) => Task.FromResult(new CodexLoginCompletion(state, ExpiresAt))
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/codex/device-login/opaque-login-id?waitSeconds=25");
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(25), service.ObservedWait);
        if (expectedState is not null)
            Assert.Equal(expectedState, body.RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain("stderr", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/var/lib", text, StringComparison.Ordinal);
        Assert.DoesNotContain("raw protocol", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Poll_UnknownAndOversizedIdsAreBoundedNotFoundResponses()
    {
        var service = new StubAccountService
        {
            PollLogin = (loginId, _, _) => string.IsNullOrWhiteSpace(loginId)
                ? throw new ArgumentException("Login IDs must not be whitespace.", nameof(loginId))
                : throw new CodexLoginNotFoundException()
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();

        using var unknown = await client.GetAsync("/api/codex/device-login/not-a-session");
        using var whitespace = await client.GetAsync("/api/codex/device-login/%C2%A0");
        using var oversized = await client.GetAsync(
            "/api/codex/device-login/" + new string('a', 300));

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, whitespace.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, oversized.StatusCode);
        Assert.DoesNotContain("not-a-session", await unknown.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("26")]
    [InlineData("not-an-integer")]
    public async Task Poll_RejectsMalformedOrOutOfRangeWait(string waitSeconds)
    {
        await using var factory = new CodexAuthFactory(new StubAccountService());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/codex/device-login/opaque-login-id?waitSeconds={waitSeconds}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CapacityAndProtocolFailuresUseSanitizedResponses()
    {
        var capacity = new StubAccountService
        {
            StartLogin = _ => throw new CodexLoginCapacityException()
        };
        await using (var factory = new CodexAuthFactory(capacity))
        using (var client = factory.CreateClient())
        using (var response = await client.PostAsync("/api/codex/device-login", null))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        var unavailable = new StubAccountService
        {
            ReadAccount = _ => throw new CodexAppServerProtocolException(
                "sensitive /var/lib/harness/codex path and raw protocol"),
            StartLogin = _ => throw new TimeoutException("sensitive timeout detail")
        };
        await using var unavailableFactory = new CodexAuthFactory(unavailable);
        using var unavailableClient = unavailableFactory.CreateClient();
        using var read = await unavailableClient.GetAsync("/api/codex/account");
        using var start = await unavailableClient.PostAsync("/api/codex/device-login", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);
        var bodies = await read.Content.ReadAsStringAsync() + await start.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sensitive", bodies, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/var/lib", bodies, StringComparison.Ordinal);
        Assert.DoesNotContain("protocol", bodies, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Poll_RequestCancellationIsPropagatedToService()
    {
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new StubAccountService
        {
            PollLogin = async (_, _, cancellationToken) =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationObserved.TrySetResult();
                    throw;
                }
                throw new InvalidOperationException("The cancellation test unexpectedly continued.");
            }
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(
            "/api/codex/device-login/opaque-login-id?waitSeconds=25", cancellation.Token));
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class CodexAuthFactory(ICodexAccountService accountService)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ICodexStartupAdmission>();
                services.AddSingleton<ICodexStartupAdmission, TestCodexStartupAdmission>();
                services.RemoveAll<ICodexAccountService>();
                services.AddSingleton(accountService);
            });
        }
    }

    private sealed class StubAccountService : ICodexAccountService
    {
        internal Func<CancellationToken, Task<CodexAccountStatus>> ReadAccount { get; init; } =
            _ => Task.FromResult(new CodexAccountStatus(null, null, null, null, true));
        internal Func<CancellationToken, Task<CodexDeviceCodeLogin>> StartLogin { get; init; } =
            _ => Task.FromResult(new CodexDeviceCodeLogin(
                "opaque-login-id", "https://auth.example.test/device", "ABCD-EFGH", ExpiresAt));
        internal Func<string, TimeSpan, CancellationToken, Task<CodexLoginCompletion>> PollLogin { get; init; } =
            (_, _, _) => Task.FromResult(new CodexLoginCompletion(CodexLoginCompletionState.Pending, ExpiresAt));
        internal TimeSpan? ObservedWait { get; private set; }

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default) =>
            ReadAccount(cancellationToken);

        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(CancellationToken cancellationToken = default) =>
            StartLogin(cancellationToken);

        public Task<CodexLoginCompletion> PollLoginCompletionAsync(
            string loginId,
            TimeSpan wait,
            CancellationToken cancellationToken = default)
        {
            ObservedWait = wait;
            return PollLogin(loginId, wait, cancellationToken);
        }
    }
}
