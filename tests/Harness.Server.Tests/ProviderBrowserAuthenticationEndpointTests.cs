using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderBrowserAuthenticationEndpointTests
{
    private const string LoginPath = "/api/provider-plugins/claude-code/authentication/login/opaque-session";
    private const string SubmitPath = LoginPath + "/code";
    private static readonly DateTimeOffset Now = new(2026, 10, 11, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ExpiresAt = Now.AddMinutes(15);

    [Fact]
    public async Task Start_AdvertisesBrowserFlowWithoutInventingADeviceCode()
    {
        await using var factory = new AuthenticationFactory(new BrowserPlugin());
        using var client = factory.CreateClient();
        using var response = await client.PostAsync(
            "/api/provider-plugins/claude-code/authentication/login", null);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("browserAuthorizationCode", body.RootElement.GetProperty("flowKind").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("userCode").ValueKind);
        Assert.Equal("opaque-session", body.RootElement.GetProperty("loginId").GetString());
        Assert.Equal("https://auth.example.test/authorize", body.RootElement.GetProperty("verificationUrl").GetString());
        Assert.Equal(ExpiresAt, body.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(
            ["expiresAt", "flowKind", "loginId", "maxWaitSeconds", "pollIntervalSeconds", "userCode", "verificationUrl"],
            body.RootElement.EnumerateObject().Select(property => property.Name).Order());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"synthetic-code\"")]
    [InlineData("{\"authorizationCode\":null}")]
    [InlineData("{\"authorizationCode\":123}")]
    [InlineData("{\"authorizationCode\":true}")]
    [InlineData("{\"authorizationCode\":\"\"}")]
    [InlineData("{\"authorizationCode\":\" synthetic-code\"}")]
    [InlineData("{\"authorizationCode\":\"synthetic-code \"}")]
    [InlineData("{\"authorizationCode\":\"\\u00a0synthetic-code\"}")]
    [InlineData("{\"authorizationCode\":\"synthetic\\ncode\"}")]
    [InlineData("{\"authorizationCode\":\"synthetic\\tcode\"}")]
    [InlineData("{\"authorizationCode\":\"synthetic\\u0000code\"}")]
    [InlineData("{\"AuthorizationCode\":\"synthetic-code\"}")]
    [InlineData("{\"authorizationCode\":\"synthetic-code\",\"extra\":true}")]
    [InlineData("{\"authorizationCode\":\"first\",\"authorizationCode\":\"second\"}")]
    [InlineData("{\"authorizationCode\":\"synthetic-code\"")]
    [InlineData("{\"authorizationCode\":\"synthetic-code\"} false")]
    [InlineData("{\"authorizationCode\":\"\\ud800\"}")]
    [InlineData("{\"authorizationCode\":\"\\udfff\"}")]
    [InlineData("{\"authorizationCode\":[[[[[[[[[\"synthetic-code\"]]]]]]]]]}")]
    public async Task Submit_InvalidBodiesNeverReachTheNativeOwner(string json)
    {
        var plugin = new BrowserPlugin();
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(SubmitPath, content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, plugin.SubmitCalls);
        Assert.Equal(0, plugin.StatusCalls);
        Assert.Equal(0, factory.Reconciler.CallCount);
        await AssertSecretFreeErrorAsync(response);
    }

    [Fact]
    public async Task Submit_LengthLimitUsesUtf16AndPreservesTheExactCode()
    {
        var code = string.Concat(Enumerable.Repeat("\U0001f600", 2_048));
        Assert.Equal(4_096, code.Length);
        var plugin = new BrowserPlugin();
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();

        // Literal supplementary characters keep this code-length boundary
        // independent of the separately bounded UTF-8 JSON request body.
        using var acceptedContent = new StringContent(
            "{\"authorizationCode\":\"" + code + "\"}", Encoding.UTF8, "application/json");
        using var rejectedContent = new StringContent(
            "{\"authorizationCode\":\"" + code + "x\"}", Encoding.UTF8, "application/json");
        using var accepted = await client.PostAsync(SubmitPath, acceptedContent);
        using var rejected = await client.PostAsync(SubmitPath, rejectedContent);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(1, plugin.SubmitCalls);
        Assert.Equal("opaque-session", plugin.LastLoginId);
        Assert.Equal(code, plugin.LastCode);
    }

    [Fact]
    public async Task Submit_BodyByteLimitIncludesWhitespaceAndIsInclusive()
    {
        const string json = "{\"authorizationCode\":\"synthetic-code\"}";
        var bounded = json.PadRight(ProviderAuthenticationEndpoints.MaxAuthorizationCodeBodyBytes);
        var plugin = new BrowserPlugin();
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();

        using var accepted = await client.PostAsync(SubmitPath, new StringContent(bounded, Encoding.UTF8, "application/json"));
        using var rejected = await client.PostAsync(SubmitPath, new StringContent(bounded + " ", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(1, plugin.SubmitCalls);
        await AssertSecretFreeErrorAsync(rejected);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(257, true)]
    public async Task Submit_UnknownLengthFragmentedBodiesEnforceTheCumulativeLimit(
        int fragmentSize, bool oversized)
    {
        const string json = "{\"authorizationCode\":\"synthetic-code\"}";
        var length = ProviderAuthenticationEndpoints.MaxAuthorizationCodeBodyBytes + (oversized ? 1 : 0);
        var plugin = new BrowserPlugin();
        await using var factory = new AuthenticationFactory(plugin);
        using var fixtureClient = factory.CreateClient();
        using var requestBody = new FragmentedReadStream(Encoding.UTF8.GetBytes(json.PadRight(length)), fragmentSize);
        // HttpClient's TestServer handler buffers HttpContent and assigns a
        // length. Set the server request stream directly so this oracle reaches
        // the unknown-length body path and every read is actually fragmented.
        var response = await factory.Server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Path = SubmitPath;
            context.Request.Body = requestBody;
            context.Request.ContentType = "application/json";
            context.Request.Headers.TransferEncoding = "chunked";
            context.Request.ContentLength = null;
            // The headers HarnessWebApplicationFactory's clients send, as this request skips them.
            context.Request.Headers[ApiProxyKeyGate.HeaderName] = HarnessWebApplicationFactory.ProxyKey;
            context.Request.Headers[OwnerOriginGate.ForwardedProtoHeader] = "https";
            context.Request.Headers[AccountAuthentication.SessionContextHeaderName] = TestAuthenticationHandler.SessionContext.ToString("D");
        });
        using var reader = new StreamReader(response.Response.Body);
        var text = await reader.ReadToEndAsync();

        Assert.Null(response.Request.ContentLength);
        Assert.Equal(oversized ? 400 : 200, response.Response.StatusCode);
        Assert.Equal(oversized ? 0 : 1, plugin.SubmitCalls);
        Assert.Equal(length, requestBody.BytesRead);
        Assert.True(requestBody.ReadCalls > 1);
        Assert.InRange(requestBody.MaximumReadLength, 1, fragmentSize);
        Assert.True(CacheControlHeaderValue.TryParse(response.Response.Headers.CacheControl, out var cacheControl));
        Assert.True(cacheControl?.NoStore);
        Assert.DoesNotContain("synthetic-code", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Submit_InvalidUtf8IsRejectedBeforeNativeSubmission()
    {
        var prefix = Encoding.UTF8.GetBytes("{\"authorizationCode\":\"");
        var suffix = Encoding.UTF8.GetBytes("\"}");
        var plugin = new BrowserPlugin();
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var content = new ByteArrayContent([.. prefix, 0xc3, 0x28, .. suffix]);
        using var response = await client.PostAsync(SubmitPath, content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, plugin.SubmitCalls);
        Assert.Equal(0, plugin.StatusCalls);
        Assert.Equal(0, factory.Reconciler.CallCount);
        await AssertSecretFreeErrorAsync(response);
    }

    [Theory]
    [InlineData("Pending", HttpStatusCode.OK, "pending")]
    [InlineData("Succeeded", HttpStatusCode.OK, "succeeded")]
    [InlineData("Failed", HttpStatusCode.OK, "failed")]
    [InlineData("Expired", HttpStatusCode.Gone, "expired")]
    [InlineData("Cancelled", HttpStatusCode.Gone, "cancelled")]
    [InlineData("Unavailable", HttpStatusCode.ServiceUnavailable, null)]
    public async Task Submit_MapsCompletionStatesWithoutDisclosingCodes(
        string stateName, HttpStatusCode expectedStatus, string? expectedState)
    {
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(
                Enum.Parse<ProviderAuthenticationCompletionState>(stateName), ExpiresAt))
        };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        if (expectedState is not null)
        {
            Assert.Equal(expectedState, body.RootElement.GetProperty("status").GetString());
            Assert.Equal(ExpiresAt, body.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
        }
        var expectedStatusReads = stateName is "Pending" or "Unavailable" ? 0 : 1;
        Assert.Equal(expectedStatusReads, plugin.StatusCalls);
        Assert.Equal(expectedStatusReads, factory.Reconciler.CallCount);
        Assert.DoesNotContain("synthetic-code", text, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-session", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Submit_SuccessReadsFreshStatusBeforeReconcilingTheCurrentOwner()
    {
        var operations = new List<string>();
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) =>
            {
                operations.Add("submit");
                return Task.FromResult(new ProviderAuthenticationCompletion(
                    ProviderAuthenticationCompletionState.Succeeded, ExpiresAt));
            },
            ReadStatus = _ =>
            {
                operations.Add("read-account");
                return Task.FromResult(new ProviderAuthenticationStatus(true, "subscription"));
            }
        };
        var reconciler = new Reconciler { Observe = () => operations.Add("reconcile") };
        await using var factory = new AuthenticationFactory(plugin, reconciler);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["submit", "read-account", "reconcile"], operations);
        Assert.Equal(AuthenticationFactory.User.Id, reconciler.OwnerUserId);
    }

    public static IEnumerable<object[]> SettledCompletions()
    {
        foreach (var operation in new[] { "poll", "cancel", "submit" })
            foreach (var state in new[] { "Succeeded", "Cancelled", "Expired", "Failed" })
                yield return [operation, state];
    }

    public static IEnumerable<object[]> RacedCredentialCompletions() =>
        SettledCompletions().Where(row => (string)row[1] != "Succeeded");

    public static IEnumerable<object[]> FailedStatusReads()
    {
        foreach (var row in SettledCompletions())
            foreach (var failure in new[] { "invalid", "unavailable" })
                yield return [row[0], row[1], failure];
    }

    [Theory]
    [MemberData(nameof(RacedCredentialCompletions))]
    public async Task SettledCompletion_ReconcilesCredentialsCommittedDuringCancelExpiryOrFailure(
        string operation, string stateName)
    {
        var authenticated = false;
        var operations = new List<string>();
        Task<ProviderAuthenticationCompletion> CompleteNative()
        {
            // Native CLI settlement can report a false/cancelled outcome after
            // it has already committed the user's credentials.
            authenticated = true;
            operations.Add("complete-native");
            return Task.FromResult(new ProviderAuthenticationCompletion(
                Enum.Parse<ProviderAuthenticationCompletionState>(stateName), ExpiresAt));
        }
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => CompleteNative(),
            Poll = (_, _, _) => CompleteNative(),
            Cancel = (_, _) => CompleteNative(),
            ReadStatus = _ =>
            {
                operations.Add("read-account");
                return Task.FromResult(new ProviderAuthenticationStatus(
                    authenticated, authenticated ? "subscription" : null));
            }
        };
        var reconciler = new Reconciler { Observe = () => operations.Add("reconcile") };
        await using var factory = new AuthenticationFactory(plugin, reconciler);
        using var client = factory.CreateClient();
        using var prior = await client.GetAsync("/api/provider-plugins/claude-code/authentication");
        using var priorBody = JsonDocument.Parse(await prior.Content.ReadAsStringAsync());
        Assert.False(priorBody.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal(0, reconciler.CallCount);
        operations.Clear();

        using var response = await SendCompletionAsync(client, operation);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(TerminalHttpStatus(operation, stateName), response.StatusCode);
        Assert.Equal(stateName.ToLowerInvariant(), body.RootElement.GetProperty("status").GetString());
        Assert.Equal(ExpiresAt, body.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(["complete-native", "read-account", "reconcile"], operations);
        Assert.Equal(2, plugin.StatusCalls);
        Assert.Equal(1, reconciler.CallCount);
        Assert.Equal(AuthenticationFactory.User.Id, reconciler.OwnerUserId);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (response.StatusCode == HttpStatusCode.Gone)
            Assert.Equal(["expiresAt", "status"], body.RootElement.EnumerateObject().Select(property => property.Name).Order());
    }

    [Theory]
    [MemberData(nameof(SettledCompletions))]
    public async Task SettledCompletion_UnauthenticatedAccountIsObservedWithoutFabricatingSuccess(
        string operation, string stateName)
    {
        var state = Enum.Parse<ProviderAuthenticationCompletionState>(stateName);
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(state, ExpiresAt)),
            Poll = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(state, ExpiresAt)),
            Cancel = (_, _) => Task.FromResult(new ProviderAuthenticationCompletion(state, ExpiresAt)),
            ReadStatus = _ => Task.FromResult(new ProviderAuthenticationStatus(false, null))
        };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SendCompletionAsync(client, operation);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(stateName == "Succeeded"
            ? HttpStatusCode.ServiceUnavailable : TerminalHttpStatus(operation, stateName), response.StatusCode);
        Assert.Equal(1, plugin.StatusCalls);
        Assert.Equal(0, factory.Reconciler.CallCount);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (stateName == "Succeeded")
            Assert.False(body.RootElement.TryGetProperty("status", out _));
        else
            Assert.Equal(stateName.ToLowerInvariant(), body.RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [MemberData(nameof(FailedStatusReads))]
    public async Task SettledCompletion_FailedFreshAccountReadCannotPublishTerminalClearance(
        string operation, string stateName, string statusFailure)
    {
        var state = Enum.Parse<ProviderAuthenticationCompletionState>(stateName);
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(state, ExpiresAt)),
            Poll = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(state, ExpiresAt)),
            Cancel = (_, _) => Task.FromResult(new ProviderAuthenticationCompletion(state, ExpiresAt)),
            ReadStatus = _ => statusFailure == "invalid"
                ? Task.FromResult(new ProviderAuthenticationStatus(true, " secret-path "))
                : throw new ProviderUnavailableException("synthetic-code secret-path")
        };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SendCompletionAsync(client, operation);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, plugin.StatusCalls);
        Assert.Equal(0, factory.Reconciler.CallCount);
        Assert.False(body.RootElement.TryGetProperty("status", out _));
        Assert.False(body.RootElement.TryGetProperty("expiresAt", out _));
        await AssertSecretFreeErrorAsync(response);
    }

    [Theory]
    [InlineData("rejected", HttpStatusCode.BadRequest)]
    [InlineData("not-found", HttpStatusCode.NotFound)]
    [InlineData("unsupported", HttpStatusCode.NotFound)]
    [InlineData("protocol", HttpStatusCode.ServiceUnavailable)]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable)]
    public async Task Submit_KnownFailuresAreSecretFree(string kind, HttpStatusCode expectedStatus)
    {
        var plugin = new BrowserPlugin { Submit = (_, _, _) => throw Failure(kind) };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(1, plugin.SubmitCalls);
        Assert.Equal(0, plugin.StatusCalls);
        Assert.Equal(0, factory.Reconciler.CallCount);
        await AssertSecretFreeErrorAsync(response);
    }

    [Fact]
    public async Task Submit_InvalidCompletionMetadataCannotReportSuccess()
    {
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(
                (ProviderAuthenticationCompletionState)256, ExpiresAt))
        };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(0, factory.Reconciler.CallCount);
        await AssertSecretFreeErrorAsync(response);
    }

    [Fact]
    public async Task Submit_NativeInvariantFailureIsNotMisreportedAsAnInvalidCode()
    {
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => throw new InvalidOperationException("synthetic-code secret-path")
        };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, plugin.SubmitCalls);
        Assert.Equal(0, plugin.StatusCalls);
        Assert.Equal(0, factory.Reconciler.CallCount);
        await AssertSecretFreeErrorAsync(response);
    }

    [Fact]
    public async Task Submit_ReconciliationFailurePreventsAFalseSuccessResponse()
    {
        var plugin = new BrowserPlugin
        {
            Submit = (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(
                ProviderAuthenticationCompletionState.Succeeded, ExpiresAt))
        };
        var reconciler = new Reconciler { Observe = () => throw Failure("unavailable") };
        await using var factory = new AuthenticationFactory(plugin, reconciler);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, plugin.StatusCalls);
        Assert.Equal(1, reconciler.CallCount);
        await AssertSecretFreeErrorAsync(response);
    }

    [Theory]
    [InlineData("/api/provider-plugins/not-installed/authentication/login/opaque-session/code")]
    [InlineData("/api/provider-plugins/claude-code/authentication/login/%C2%A0/code")]
    public async Task Submit_UnknownPluginsAndWhitespaceSessionIdsNeverReachTheOwner(string path)
    {
        var plugin = new BrowserPlugin();
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code", path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, plugin.SubmitCalls);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Submit_DefaultInterfaceCapabilityIsExplicitlyUnsupported()
    {
        await using var factory = new AuthenticationFactory(new DefaultUnsupportedPlugin());
        using var client = factory.CreateClient();
        using var response = await SubmitAsync(client, "synthetic-code");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertSecretFreeErrorAsync(response);
    }

    [Fact]
    public async Task Submit_RequestAbortReachesTheNativeOwner()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new BrowserPlugin
        {
            Submit = async (_, _, cancellationToken) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }
                throw new InvalidOperationException("The cancellation fixture unexpectedly continued.");
            }
        };
        await using var factory = new AuthenticationFactory(plugin);
        using var client = factory.CreateClient();
        using var cancellation = new CancellationTokenSource();
        using var content = CodeContent("synthetic-code");
        var request = client.PostAsync(SubmitPath, content, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await request);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, plugin.StatusCalls);
            Assert.Equal(0, factory.Reconciler.CallCount);
        }
        finally
        {
            // A failed diagnostic deadline must also release the pending
            // synthetic request; disposing a CancellationTokenSource does not.
            cancellation.Cancel();
        }
    }

    private static async Task<HttpResponseMessage> SubmitAsync(
        HttpClient client, string code, string path = SubmitPath)
    {
        using var content = CodeContent(code);
        return await client.PostAsync(path, content);
    }

    private static Task<HttpResponseMessage> SendCompletionAsync(HttpClient client, string operation) => operation switch
    {
        "poll" => client.GetAsync(LoginPath),
        "cancel" => client.DeleteAsync(LoginPath),
        "submit" => SubmitAsync(client, "synthetic-code"),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static HttpStatusCode TerminalHttpStatus(string operation, string stateName) => stateName switch
    {
        "Expired" => HttpStatusCode.Gone,
        "Cancelled" when operation != "cancel" => HttpStatusCode.Gone,
        _ => HttpStatusCode.OK
    };

    private static StringContent CodeContent(string code) =>
        new(JsonSerializer.Serialize(new { authorizationCode = code }), Encoding.UTF8, "application/json");

    private static async Task AssertSecretFreeErrorAsync(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("synthetic-code", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-path", text, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-session", text, StringComparison.Ordinal);
        Assert.DoesNotContain("credential", text, StringComparison.OrdinalIgnoreCase);
    }

    private static Exception Failure(string kind) => kind switch
    {
        "rejected" => new ProviderAuthenticationCodeRejectedException(),
        "not-found" => new ProviderAuthenticationSessionNotFoundException(new Exception("synthetic-code secret-path")),
        "unsupported" => new UnsupportedProviderCapabilityException("claude-code", "synthetic-code secret-path"),
        "protocol" => new ProviderProtocolException("synthetic-code secret-path"),
        "unavailable" => new ProviderUnavailableException("synthetic-code secret-path"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private sealed class AuthenticationFactory(
        IProviderPlugin plugin, Reconciler? reconciler = null) : HarnessWebApplicationFactory
    {
        internal static CurrentUser User { get; } =
            new(Guid.Parse("4b320246-2184-4c38-87d5-44866a798963"), "Browser auth owner");

        // Interactive sign-in is for the native kinds, and the fixture's session was started by this owner in this session.
        protected override void ConfigureClient(HttpClient client)
        {
            base.ConfigureClient(client);
            Services.GetRequiredService<NativeSignInSessions>().Bind(ProviderTypes.ClaudeCode, "opaque-session",
                User.Id, TestAuthenticationHandler.SessionContext, DateTimeOffset.MaxValue);
        }
        internal Reconciler Reconciler { get; } = reconciler ?? new Reconciler();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ICodexStartupAdmission>();
                services.AddSingleton<ICodexStartupAdmission, TestCodexStartupAdmission>();
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton<IRuntimeSettingsAccessor>(new StaticRuntimeSettingsAccessor(
                    RuntimeSettingsDefaults.DefaultReservedCompletionTokens));
                services.RemoveAll<CurrentIdentity>();
                services.AddSingleton(new CurrentIdentity(User));
                services.RemoveAll<IProviderPlugin>();
                services.AddSingleton(plugin);
                services.RemoveAll<IProviderAuthenticationReconciler>();
                services.AddSingleton<IProviderAuthenticationReconciler>(Reconciler);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new StaticTimeProvider());
            });
        }
    }

    private sealed class StaticTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Reconciler : IProviderAuthenticationReconciler
    {
        public string ProviderType => "claude-code";
        internal int CallCount { get; private set; }
        internal Guid? OwnerUserId { get; private set; }
        internal Action? Observe { get; init; }

        public Task ReconcileAsync(Guid ownerUserId, CancellationToken cancellationToken)
        {
            CallCount++;
            OwnerUserId = ownerUserId;
            Observe?.Invoke();
            return Task.CompletedTask;
        }
    }

    private class DefaultUnsupportedPlugin :
        IProviderPlugin, IProviderAuthenticationCapability, IProviderInteractiveAuthenticationCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(
            "claude-code", "Browser fixture",
            ProviderCapabilities.Authentication | ProviderCapabilities.InteractiveAuthentication, []);

        public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
            ProviderConfig provider, CancellationToken cancellationToken) =>
            GetAuthenticationStatusAsync(cancellationToken);

        public virtual Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderAuthenticationStatus(true, "subscription"));

        public Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderAuthenticationChallenge(
                "opaque-session", "https://auth.example.test/authorize", null, ExpiresAt,
                ProviderAuthenticationFlowKind.BrowserAuthorizationCode));

        public virtual Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(
            string loginId, TimeSpan wait, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public virtual Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(
            string loginId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class BrowserPlugin : DefaultUnsupportedPlugin, IProviderInteractiveAuthenticationCapability
    {
        internal Func<string, string, CancellationToken, Task<ProviderAuthenticationCompletion>> Submit { get; init; } =
            (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(
                ProviderAuthenticationCompletionState.Pending, ExpiresAt));
        internal Func<CancellationToken, Task<ProviderAuthenticationStatus>> ReadStatus { get; init; } =
            _ => Task.FromResult(new ProviderAuthenticationStatus(true, "subscription"));
        internal Func<string, TimeSpan, CancellationToken, Task<ProviderAuthenticationCompletion>> Poll { get; init; } =
            (_, _, _) => Task.FromResult(new ProviderAuthenticationCompletion(
                ProviderAuthenticationCompletionState.Pending, ExpiresAt));
        internal Func<string, CancellationToken, Task<ProviderAuthenticationCompletion>> Cancel { get; init; } =
            (_, _) => Task.FromResult(new ProviderAuthenticationCompletion(
                ProviderAuthenticationCompletionState.Cancelled, ExpiresAt));
        internal int SubmitCalls { get; private set; }
        internal int StatusCalls { get; private set; }
        internal string? LastLoginId { get; private set; }
        internal string? LastCode { get; private set; }

        public Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(
            string loginId, string authorizationCode, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            LastLoginId = loginId;
            LastCode = authorizationCode;
            return Submit(loginId, authorizationCode, cancellationToken);
        }

        public override Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken)
        {
            StatusCalls++;
            return ReadStatus(cancellationToken);
        }

        public override Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(
            string loginId, TimeSpan wait, CancellationToken cancellationToken) => Poll(loginId, wait, cancellationToken);

        public override Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(
            string loginId, CancellationToken cancellationToken) => Cancel(loginId, cancellationToken);
    }

    private sealed class FragmentedReadStream(byte[] bytes, int fragmentSize) : Stream
    {
        private int _position;
        internal int BytesRead => _position;
        internal int ReadCalls { get; private set; }
        internal int MaximumReadLength { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadFragment(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadFragment(buffer.Span));
        }

        private int ReadFragment(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, fragmentSize), bytes.Length - _position);
            bytes.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            ReadCalls++;
            MaximumReadLength = Math.Max(MaximumReadLength, count);
            return count;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
