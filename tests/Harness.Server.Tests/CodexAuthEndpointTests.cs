using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexAuthEndpointTests
{
    private static readonly DateTimeOffset ExpiresAt =
        DateTimeOffset.UtcNow.AddHours(1);

    private const string AuthenticationPath = "/api/provider-plugins/codex/authentication";
    private const string RefreshPath = AuthenticationPath + "/refresh";
    private const string LoginPath = AuthenticationPath + "/login";
    private static readonly string[] StatusFields =
        ["accountType", "authenticated", "displayIdentifier", "known", "planType", "runtimeState", "unresolved", "verifiedAt"];

    // Every follow-up names a sign-in this owner and session started (spec 9.2.3), so the test starts one.
    private static async Task StartLoginAsync(HttpClient client)
    {
        using var started = await client.PostAsync(LoginPath, null);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
    }

    // AC84: a page polling this never starts the owner's Pod and never claims signed out for an account nothing has checked.
    [Fact]
    public async Task Account_PassiveReadStartsNothingAndSaysUnknownNotSignedOut()
    {
        await using var factory = new CodexAuthFactory(new StubAccountService
        {
            ReadAccount = _ => throw new InvalidOperationException("A passive read reached the worker.")
        });
        using var client = factory.CreateClient();
        for (var index = 0; index < 3; index++)
        {
            using var response = await client.GetAsync(AuthenticationPath);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(body.RootElement.GetProperty("known").GetBoolean());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("verifiedAt").ValueKind);
            Assert.Equal(OwnerRuntimeStates.Stopped, body.RootElement.GetProperty("runtimeState").GetString());
        }
        Assert.Equal(0, ((TestOwnerRuntimes)factory.Services.GetRequiredService<IOwnerRuntimes>()).AcquireAttempts);
    }

    // Spec 9.2.3: starting or replacing a sign-in needs a recently confirmed password. Following one up does not.
    [Fact]
    public async Task OnlyStartingASignInRequiresFreshAuthentication()
    {
        await using var factory = new CodexAuthFactory(new StubAccountService());
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/provider-plugins/{providerType}/authentication", StringComparison.Ordinal) == true).ToArray();
        Assert.NotEmpty(endpoints);
        var fresh = endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<RequireFreshAuthenticationAttribute>() is not null).ToArray();
        var start = Assert.Single(fresh);
        Assert.Equal("/api/provider-plugins/{providerType}/authentication/login", start.RoutePattern.RawText);
        Assert.Contains("POST", start.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
    }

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

        using var response = await client.PostAsync(RefreshPath, null);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(StatusFields, body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.False(body.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.True(body.RootElement.GetProperty("known").GetBoolean());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("auth.json", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProviderAuthenticationContractIsNeutralAndCapabilityRouted()
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true,
                RequiresOpenaiAuth: false))
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();

        using var refresh = await client.PostAsync(RefreshPath, null);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        using var response = await client.GetAsync(AuthenticationPath);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var unsupported = await client.GetAsync(
            "/api/provider-plugins/not-installed/authentication");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(StatusFields, body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal("owner@example.test",
            body.RootElement.GetProperty("displayIdentifier").GetString());
        Assert.False(body.RootElement.TryGetProperty("email", out _));
        Assert.False(body.RootElement.TryGetProperty("requiresOpenaiAuth", out _));
        Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Account_AuthenticatedReconcilesTheCurrentOwner()
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true, RequiresOpenaiAuth: false))
        };
        var reconciler = new StubProviderReconciler();
        await using var factory = new CodexAuthFactory(service, reconciler);
        using var client = factory.CreateClient();

        // A passive read reconciles nothing: it changes no state and starts no Pod.
        using (var passive = await client.GetAsync(AuthenticationPath))
            Assert.Equal(HttpStatusCode.OK, passive.StatusCode);
        Assert.Equal(0, reconciler.CallCount);

        using var response = await client.PostAsync(RefreshPath, null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, reconciler.CallCount);
        Assert.Equal(CodexAuthFactory.User.Id, reconciler.OwnerUserId);
        Assert.NotNull(reconciler.VisibleModels);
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

        using var response = await client.PostAsync(
            "/api/provider-plugins/codex/authentication/login", null);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(
            ["expiresAt", "flowKind", "loginId", "maxWaitSeconds", "pollIntervalSeconds", "userCode", "verificationUrl"],
            body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal("opaque-login-id", body.RootElement.GetProperty("loginId").GetString());
        Assert.Equal("https", new Uri(body.RootElement.GetProperty("verificationUrl").GetString()!).Scheme);
        Assert.Equal(ProviderAuthenticationEndpoints.MaxPollWaitSeconds,
            body.RootElement.GetProperty("maxWaitSeconds").GetInt32());
        Assert.Equal(ProviderAuthenticationEndpoints.SuggestedPollIntervalSeconds,
            body.RootElement.GetProperty("pollIntervalSeconds").GetInt32());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_ValidatesExpiryAgainstTheInjectedClock()
    {
        var now = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var service = new StubAccountService
        {
            StartLogin = _ => Task.FromResult(new CodexDeviceCodeLogin(
                "opaque-login-id", "https://auth.example.test/device", "ABCD-EFGH",
                now.AddMinutes(1)))
        };
        await using var factory = new CodexAuthFactory(
            service, timeProvider: new StaticTimeProvider(now));
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(
            "/api/provider-plugins/codex/authentication/login", null);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("Pending", HttpStatusCode.OK, "pending")]
    [InlineData("Succeeded", HttpStatusCode.OK, "succeeded")]
    [InlineData("Failed", HttpStatusCode.OK, "failed")]
    [InlineData("Expired", HttpStatusCode.Gone, "expired")]
    [InlineData("Cancelled", HttpStatusCode.Gone, "cancelled")]
    [InlineData("Unavailable", HttpStatusCode.ServiceUnavailable, null)]
    public async Task Poll_MapsCompletionStatesWithoutProtocolDetails(
        string stateName,
        HttpStatusCode expectedStatus,
        string? expectedState)
    {
        var state = Enum.Parse<CodexLoginCompletionState>(stateName);
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(state == CodexLoginCompletionState.Succeeded
                ? new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false)
                : new CodexAccountStatus(null, null, null, null, true)),
            ListModels = (_, _, _, _) => Task.FromResult(new CodexAppServerProtocol.ModelListResponse([], null)),
            PollLogin = (_, _, _) => Task.FromResult(new CodexLoginCompletion(state, ExpiresAt))
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();
        await StartLoginAsync(client);

        using var response = await client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/opaque-login-id?waitSeconds=25");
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
    public async Task Poll_SucceededRechecksAuthenticationAndReconcilesBeforeReturningSuccess()
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true, false)),
            PollLogin = (_, _, _) => Task.FromResult(new CodexLoginCompletion(
                CodexLoginCompletionState.Succeeded, ExpiresAt))
        };
        var reconciler = new StubProviderReconciler();
        await using var factory = new CodexAuthFactory(service, reconciler);
        using var client = factory.CreateClient();
        await StartLoginAsync(client);

        using var response = await client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/opaque-login-id");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, reconciler.CallCount);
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

        using var unknown = await client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/not-a-session");
        using var whitespace = await client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/%C2%A0");
        using var oversized = await client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/" + new string('a', 300));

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
            $"/api/provider-plugins/codex/authentication/login/opaque-login-id?waitSeconds={waitSeconds}");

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
        using (var response = await client.PostAsync(
                   "/api/provider-plugins/codex/authentication/login", null))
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
        using var read = await unavailableClient.PostAsync(RefreshPath, null);
        using var start = await unavailableClient.PostAsync(
            "/api/provider-plugins/codex/authentication/login", null);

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
        await StartLoginAsync(client);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/opaque-login-id?waitSeconds=25",
            cancellation.Token));
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("Cancelled", HttpStatusCode.OK, "cancelled")]
    [InlineData("Succeeded", HttpStatusCode.OK, "succeeded")]
    [InlineData("Failed", HttpStatusCode.OK, "failed")]
    [InlineData("Expired", HttpStatusCode.Gone, "expired")]
    [InlineData("Unavailable", HttpStatusCode.ServiceUnavailable, null)]
    public async Task Cancel_ReturnsOnlyTerminalSanitizedState(
        string stateName, HttpStatusCode expectedStatus, string? expectedState)
    {
        var state = Enum.Parse<CodexLoginCompletionState>(stateName);
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true, false)),
            CancelLogin = (loginId, _) =>
            {
                Assert.Equal("opaque-login-id", loginId);
                return Task.FromResult(new CodexLoginCompletion(state, ExpiresAt));
            }
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();
        await StartLoginAsync(client);
        using var response = await client.DeleteAsync(
            "/api/provider-plugins/codex/authentication/login/opaque-login-id");
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);
        Assert.Equal(expectedStatus, response.StatusCode);
        if (expectedState is not null)
            Assert.Equal(expectedState, body.RootElement.GetProperty("status").GetString());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("credential", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancel_UnknownUnsupportedAndWhitespaceSessionsAreNotFound()
    {
        await using var factory = new CodexAuthFactory(new StubAccountService
        {
            CancelLogin = (_, _) => throw new CodexLoginNotFoundException()
        });
        using var client = factory.CreateClient();
        foreach (var path in new[]
        {
            "/api/provider-plugins/codex/authentication/login/unknown",
            "/api/provider-plugins/codex/authentication/login/%C2%A0",
            "/api/provider-plugins/not-installed/authentication/login/unknown"
        })
        {
            using var response = await client.DeleteAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        }
    }

    [Fact]
    public async Task Cancel_ProtocolFailureDoesNotDiscloseNativeDetails()
    {
        await using var factory = new CodexAuthFactory(new StubAccountService
        {
            CancelLogin = (_, _) => throw new CodexAppServerProtocolException(
                "sensitive raw protocol /var/lib/harness/codex")
        });
        using var client = factory.CreateClient();
        await StartLoginAsync(client);
        using var response = await client.DeleteAsync(
            "/api/provider-plugins/codex/authentication/login/opaque-login-id");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("sensitive", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private sealed class CodexAuthFactory(
        ICodexAccountService accountService,
        ICodexProviderReconciler? providerReconciler = null,
        TimeProvider? timeProvider = null)
        : HarnessWebApplicationFactory
    {
        internal static CurrentUser User { get; } =
            new(Guid.Parse("19fe4d41-1788-4dbb-b988-f15130c36ac1"), "Codex auth owner");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton<IRuntimeSettingsAccessor>(
                    new StaticRuntimeSettingsAccessor(
                        RuntimeSettingsDefaults.DefaultReservedCompletionTokens));
                services.RemoveAll<CurrentIdentity>();
                services.AddSingleton(new CurrentIdentity(User));
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(native: new InProcessNativeWorker(accountService)));
                services.RemoveAll<INativeProviderMetadata>();
                services.AddSingleton<INativeProviderMetadata>(new InMemoryNativeMetadata());
                services.RemoveAll<ICodexProviderReconciler>();
                services.AddSingleton(providerReconciler ?? new StubProviderReconciler());
                if (timeProvider is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(timeProvider);
                }
            });
        }
    }

    private sealed class StaticTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubProviderReconciler : ICodexProviderReconciler
    {
        internal int CallCount { get; private set; }
        internal Guid? OwnerUserId { get; private set; }
        internal IReadOnlyList<ProviderModel>? VisibleModels { get; private set; }
        internal Exception? Failure { get; init; }

        public Task ReconcileAsync(
            Guid ownerUserId,
            IReadOnlyList<ProviderModel> visibleModels,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            CallCount++;
            OwnerUserId = ownerUserId;
            VisibleModels = visibleModels;
            return Task.CompletedTask;
        }
    }

    private sealed class StubAccountService : ICodexAccountService
    {
        internal Func<CancellationToken, Task<CodexAccountStatus>> ReadAccount { get; init; } =
            _ => Task.FromResult(new CodexAccountStatus(null, null, null, null, true));
        internal Func<string?, uint?, bool?, CancellationToken, Task<CodexAppServerProtocol.ModelListResponse>> ListModels { get; init; } =
            (_, _, _, _) => Task.FromResult(new CodexAppServerProtocol.ModelListResponse([], null));
        internal Func<CancellationToken, Task<CodexDeviceCodeLogin>> StartLogin { get; init; } =
            _ => Task.FromResult(new CodexDeviceCodeLogin(
                "opaque-login-id", "https://auth.example.test/device", "ABCD-EFGH", ExpiresAt));
        internal Func<string, TimeSpan, CancellationToken, Task<CodexLoginCompletion>> PollLogin { get; init; } =
            (_, _, _) => Task.FromResult(new CodexLoginCompletion(CodexLoginCompletionState.Pending, ExpiresAt));
        internal Func<string, CancellationToken, Task<CodexLoginCompletion>> CancelLogin { get; init; } =
            (_, _) => Task.FromResult(new CodexLoginCompletion(CodexLoginCompletionState.Cancelled, ExpiresAt));
        internal TimeSpan? ObservedWait { get; private set; }

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default) =>
            ReadAccount(cancellationToken);

        public Task<CodexLoginCompletion> CancelLoginAsync(
            string loginId, CancellationToken cancellationToken = default) =>
            CancelLogin(loginId, cancellationToken);

        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default) =>
            ListModels(cursor, limit, includeHidden, cancellationToken);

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
