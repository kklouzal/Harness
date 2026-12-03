using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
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
    private const string RefreshPath = "/api/account/providers/codex/refresh";
    private const string ErasePath = "/api/account/providers/codex/erase";
    private const string LoginPath = AuthenticationPath + "/login";
    private static readonly string[] StatusFields =
        ["accountType", "authenticated", "displayIdentifier", "known", "planType", "runtimeState", "unresolved", "verifiedAt"];

    // The account routes answer with the Account panel's view, which reads the owner's configurations from the database.
    private static async Task WithOwnerAsync(Func<CurrentUser, string, Task> test)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"codex-account-{Guid.NewGuid():N}", "Codex account"));
        try { await test(owner, connectionString); }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    private static JsonElement CodexKind(JsonDocument view) => view.RootElement.GetProperty("kinds").EnumerateArray()
        .Single(kind => kind.GetProperty("kind").GetString() == ProviderTypes.Codex);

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

    // Spec 9.2.3: starting or replacing a sign-in, or erasing the account, needs a recently confirmed password. Following a sign-in up does not.
    [Fact]
    public async Task OnlyStartingASignInOrErasingRequiresFreshAuthentication()
    {
        await using var factory = new CodexAuthFactory(new StubAccountService());
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/provider-plugins/{providerType}/authentication", StringComparison.Ordinal) == true
                || endpoint.RoutePattern.RawText?.StartsWith("/api/account/providers", StringComparison.Ordinal) == true).ToArray();
        Assert.NotEmpty(endpoints);
        var fresh = endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<RequireFreshAuthenticationAttribute>() is not null).ToArray();
        Assert.Equal(
            ["/api/account/providers/{kind}/erase", "/api/provider-plugins/{providerType}/authentication/login"],
            fresh.Select(endpoint => endpoint.RoutePattern.RawText).Order());
        Assert.All(fresh, endpoint => Assert.Contains("POST", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods));
    }

    [PostgreSqlFact]
    public Task Account_UnauthenticatedIsNormalBoundedStatus() => WithOwnerAsync(async (owner, connectionString) =>
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                null, null, null, null, RequiresOpenaiAuth: true))
        };
        await using var factory = new CodexAuthFactory(service, user: owner, connectionString: connectionString);
        using var client = factory.CreateClient();

        using var refresh = await client.PostAsync(RefreshPath, null);
        var view = await refresh.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        Assert.Equal("no-store", refresh.Headers.CacheControl?.ToString());
        using (var panel = JsonDocument.Parse(view))
            Assert.Equal("sign_in_required", CodexKind(panel).GetProperty("status").GetProperty("state").GetString());

        using var response = await client.GetAsync(AuthenticationPath);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(StatusFields, body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.False(body.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.True(body.RootElement.GetProperty("known").GetBoolean());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        foreach (var answer in new[] { view, text })
        {
            Assert.DoesNotContain("token", answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("auth.json", answer, StringComparison.OrdinalIgnoreCase);
        }
    });

    [PostgreSqlFact]
    public Task ProviderAuthenticationContractIsNeutralAndCapabilityRouted() => WithOwnerAsync(async (owner, connectionString) =>
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true,
                RequiresOpenaiAuth: false))
        };
        await using var factory = new CodexAuthFactory(service, user: owner, connectionString: connectionString);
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
    });

    [PostgreSqlFact]
    public Task Account_AuthenticatedReconcilesTheCurrentOwner() => WithOwnerAsync(async (owner, connectionString) =>
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true, RequiresOpenaiAuth: false))
        };
        var reconciler = new StubProviderReconciler();
        await using var factory = new CodexAuthFactory(service, reconciler, user: owner, connectionString: connectionString);
        using var client = factory.CreateClient();

        // A passive read reconciles nothing: it changes no state and starts no Pod.
        using (var passive = await client.GetAsync(AuthenticationPath))
            Assert.Equal(HttpStatusCode.OK, passive.StatusCode);
        Assert.Equal(0, reconciler.CallCount);

        using var response = await client.PostAsync(RefreshPath, null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, reconciler.CallCount);
        Assert.Equal(owner.Id, reconciler.OwnerUserId);
        Assert.NotNull(reconciler.VisibleModels);
    });

    // A failed live check is the panel's to report: nothing raw from the CLI reaches the owner.
    [PostgreSqlFact]
    public Task Account_FailedRefreshKeepsTheLastStateAndSaysSoWithoutDetail() => WithOwnerAsync(async (owner, connectionString) =>
    {
        var service = new StubAccountService
        {
            ReadAccount = _ => throw new CodexAppServerProtocolException("sensitive /var/lib/harness/codex path and raw protocol")
        };
        await using var factory = new CodexAuthFactory(service, user: owner, connectionString: connectionString);
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(RefreshPath, null);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(CodexKind(body).GetProperty("status").GetProperty("refreshFailed").GetBoolean());
        Assert.Equal("unknown", CodexKind(body).GetProperty("status").GetProperty("state").GetString());
        Assert.DoesNotContain("sensitive", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/var/lib", text, StringComparison.Ordinal);
        Assert.DoesNotContain("protocol", text, StringComparison.OrdinalIgnoreCase);
    });

    [PostgreSqlFact]
    public Task Account_BusyWorkerKeepsTheLastVerifiedAccount() => WithOwnerAsync(async (owner, connectionString) =>
    {
        var busy = false;
        var service = new StubAccountService
        {
            ReadAccount = _ => busy
                ? throw new ProviderAuthenticationCapacityException(new InvalidOperationException("private diagnostic detail"))
                : Task.FromResult(new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false))
        };
        await using var factory = new CodexAuthFactory(service, user: owner, connectionString: connectionString);
        using var client = factory.CreateClient();
        using (var first = await client.PostAsync(RefreshPath, null))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        busy = true;

        using var response = await client.PostAsync(RefreshPath, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);
        var status = CodexKind(body).GetProperty("status");
        Assert.Equal("signed_in", status.GetProperty("state").GetString());
        Assert.True(status.GetProperty("refreshFailed").GetBoolean());
        Assert.DoesNotContain("private diagnostic detail", text, StringComparison.Ordinal);
    });

    // AC83. The call takes no account argument, so it can only ever reach the caller's own.
    [PostgreSqlFact]
    public Task Erase_AnswersWithTheEmptiedAccountAndReportsAFenceOrFailureWithoutDetail() => WithOwnerAsync(async (owner, connectionString) =>
    {
        var erased = 0;
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, RequiresOpenaiAuth: false)),
            EraseAccount = _ => { erased++; return Task.FromResult(1L); }
        };
        await using (var factory = new CodexAuthFactory(service, user: owner, connectionString: connectionString))
        using (var client = factory.CreateClient())
        {
            using (var refresh = await client.PostAsync(RefreshPath, null)) Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
            using var response = await client.PostAsync(ErasePath, null);
            var text = await response.Content.ReadAsStringAsync();
            using var body = JsonDocument.Parse(text);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal(1, erased);
            var kind = CodexKind(body);
            Assert.Equal("sign_in_required", kind.GetProperty("status").GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, kind.GetProperty("status").GetProperty("displayIdentifier").ValueKind);
            Assert.Empty(kind.GetProperty("models").EnumerateArray());
            Assert.DoesNotContain("owner@example.test", text, StringComparison.Ordinal);
            using var unknown = await client.PostAsync("/api/account/providers/llama.cpp/erase", null);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        await using (var factory = new CodexAuthFactory(new StubAccountService { EraseAccount = _ => throw new CodexLoginCapacityException() },
            user: owner, connectionString: connectionString))
        using (var client = factory.CreateClient())
        using (var fenced = await client.PostAsync(ErasePath, null))
            Assert.Equal(HttpStatusCode.Conflict, fenced.StatusCode);

        await using (var factory = new CodexAuthFactory(new StubAccountService { EraseAccount = _ => throw new ProviderUnavailableException("sensitive detail") },
            user: owner, connectionString: connectionString))
        using (var client = factory.CreateClient())
        using (var failed = await client.PostAsync(ErasePath, null))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.DoesNotContain("sensitive", await failed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    });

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

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Poll_ConcurrentTerminalReadsPreserveSuccessWhenCatalogFails(bool busy) => WithOwnerAsync(async (owner, connectionString) =>
    {
        var token = TestContext.Current.CancellationToken;
        var catalogStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCatalogFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogReads = 0;
        var nativePolls = 0;
        var service = new StubAccountService
        {
            ReadAccount = _ => Task.FromResult(new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false)),
            PollLogin = (_, _, _) =>
            {
                if (Interlocked.Increment(ref nativePolls) == 2)
                    secondPollStarted.TrySetResult();
                return Task.FromResult(new CodexLoginCompletion(CodexLoginCompletionState.Succeeded, ExpiresAt));
            },
            ListModels = async (_, _, _, cancellationToken) =>
            {
                Interlocked.Increment(ref catalogReads);
                catalogStarted.TrySetResult();
                await allowCatalogFailure.Task.WaitAsync(cancellationToken);
                throw busy
                    ? new ProviderAuthenticationCapacityException(new InvalidOperationException("busy catalog"))
                    : new CodexAppServerProtocolException("bounded fixture catalog failure");
            }
        };
        var reconciler = new StubProviderReconciler();
        await using var factory = new CodexAuthFactory(service, reconciler, user: owner, connectionString: connectionString);
        using var client = factory.CreateClient();
        await StartLoginAsync(client);
        const string pollPath = "/api/provider-plugins/codex/authentication/login/opaque-login-id";
        var first = client.GetAsync(pollPath, token);
        Task<HttpResponseMessage>? second = null;
        try
        {
            await catalogStarted.Task.WaitAsync(token);
            second = client.GetAsync(pollPath, token);
            await secondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.False(second.IsCompleted);
        }
        finally { allowCatalogFailure.TrySetResult(); }

        using var originalResponse = await first;
        using var concurrentResponse = await second!;
        Assert.Equal(HttpStatusCode.OK, originalResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, concurrentResponse.StatusCode);
        Assert.Contains("\"succeeded\"", await originalResponse.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
        Assert.Contains("\"succeeded\"", await concurrentResponse.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
        Assert.Equal(1, catalogReads);
        Assert.Equal(0, reconciler.CallCount);
        using var account = await client.GetAsync("/api/account/providers", token);
        using var body = JsonDocument.Parse(await account.Content.ReadAsStringAsync(token));
        var status = body.RootElement.GetProperty("kinds").EnumerateArray().Single(kind => kind.GetProperty("kind").GetString() == "codex")
            .GetProperty("status");
        Assert.Equal("signed_in", status.GetProperty("state").GetString());
        Assert.True(status.GetProperty("refreshFailed").GetBoolean());
    });

    [Fact]
    public async Task Poll_BusyAccountVerificationCanFinishOnTheNextPoll()
    {
        var reads = 0;
        var service = new StubAccountService
        {
            PollLogin = (_, _, _) => Task.FromResult(new CodexLoginCompletion(CodexLoginCompletionState.Succeeded, ExpiresAt)),
            ReadAccount = _ => Interlocked.Increment(ref reads) == 1
                ? throw new ProviderAuthenticationCapacityException(new InvalidOperationException("busy account observation"))
                : Task.FromResult(new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false))
        };
        await using var factory = new CodexAuthFactory(service);
        using var client = factory.CreateClient();
        await StartLoginAsync(client);
        const string path = "/api/provider-plugins/codex/authentication/login/opaque-login-id";

        using var waiting = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, waiting.StatusCode);
        Assert.Contains("\"pending\"", await waiting.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var finished = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        Assert.Contains("\"succeeded\"", await finished.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(2, reads);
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
        using var start = await unavailableClient.PostAsync(
            "/api/provider-plugins/codex/authentication/login", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);
        var bodies = await start.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sensitive", bodies, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/var/lib", bodies, StringComparison.Ordinal);
        Assert.DoesNotContain("protocol", bodies, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Poll_RequestCancellationIsPropagatedToService()
    {
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new StubAccountService
        {
            PollLogin = async (_, _, cancellationToken) =>
            {
                pollStarted.TrySetResult();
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
        using var cancellation = new CancellationTokenSource();

        // Cancelled once the service is polling: a fixed 100 ms could expire before the request reached it.
        var poll = client.GetAsync(
            "/api/provider-plugins/codex/authentication/login/opaque-login-id?waitSeconds=25",
            cancellation.Token);
        await pollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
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
        TimeProvider? timeProvider = null,
        CurrentUser? user = null,
        string? connectionString = null)
        : HarnessWebApplicationFactory
    {
        internal static CurrentUser User { get; } =
            new(Guid.Parse("19fe4d41-1788-4dbb-b988-f15130c36ac1"), "Codex auth owner");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (connectionString is not null)
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton<IRuntimeSettingsAccessor>(
                    new StaticRuntimeSettingsAccessor(
                        RuntimeSettingsDefaults.DefaultReservedCompletionTokens));
                services.RemoveAll<CurrentIdentity>();
                services.AddSingleton(new CurrentIdentity(user ?? User));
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
            NativeAccountMetadata observation,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            CallCount++;
            OwnerUserId = ownerUserId;
            VisibleModels = observation.Models;
            return Task.CompletedTask;
        }
    }

    private sealed class StubAccountService : ICodexAccountService
    {
        internal Func<CancellationToken, Task<long>> EraseAccount { get; init; } = _ => Task.FromResult(1L);
        public Task<long> EraseAccountAsync(CancellationToken cancellationToken = default) => EraseAccount(cancellationToken);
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
