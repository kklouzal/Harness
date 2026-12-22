using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// OAuth 2.1 through the SDK adapter against an in-process authorization server protecting a
// reference MCP server (docs/mcp.md#oauth): the authorization code flow with PKCE, resource and
// iss, state and issuer refusals, refresh deduplication, step-up and SSRF on discovery.
public sealed class McpOAuthIntegrationTests
{
    private static readonly Uri Redirect = new("https://harness.test/api/mcp/oauth/callback");

    /// <summary>One server's stored OAuth credential in memory (the McpStore contract).</summary>
    internal sealed class MemoryCredentialStore : IMcpOAuthCredentialStore
    {
        private readonly object gate = new();
        private McpOAuthCredential? credential;
        private byte[] version = [];
        private long generation = 1;
        internal int Replacements;

        internal McpOAuthTokens? Tokens { get { lock (gate) return credential?.Tokens; } }
        internal long Generation { get { lock (gate) return generation; } }

        public Task<McpStore.OAuthSnapshot?> ReadOAuthAsync(Guid serverId, Guid? owner, CancellationToken token)
        {
            lock (gate) return Task.FromResult(credential is null ? null : new McpStore.OAuthSnapshot(credential, version, generation));
        }

        public Task<bool> ReplaceOAuthTokensAsync(Guid serverId, Guid? owner, long expectedGeneration, byte[]? expected, McpOAuthTokens? tokens, CancellationToken token)
        {
            lock (gate)
            {
                if (expectedGeneration != generation) return Task.FromResult(false);
                if (expected is not null && (credential is null || !expected.AsSpan().SequenceEqual(version))) return Task.FromResult(false);
                Write(tokens);
                return Task.FromResult(true);
            }
        }

        public Task<long?> InstallSignInAsync(Guid serverId, Guid? owner, long revision, long expectedGeneration, Guid initiator, McpOAuthTokens tokens, CancellationToken token)
        {
            lock (gate)
            {
                if (expectedGeneration != generation) return Task.FromResult<long?>(null);
                Write(tokens);
                return Task.FromResult<long?>(++generation);
            }
        }

        private void Write(McpOAuthTokens? tokens)
        {
            credential = credential?.Client is null && tokens is null ? null : new McpOAuthCredential(credential?.Client, tokens);
            version = RandomNumberGenerator.GetBytes(16);
            Replacements++;
        }
    }

    private static McpServerConfig Config(Uri url) => ReferenceConfig(url, auth: McpAuthKinds.OAuth);

    private static McpOAuthSignIn SignIn(McpServerConfig config) => new(config.Revision, Guid.NewGuid());

    // The Administrator's browser: follows the authorization URL to the redirect and hands its query back.
    private static Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> Browser(
        Func<IReadOnlyDictionary<string, string?>, McpAuthorizationResponse>? alter = null) => async (request, token) =>
    {
        Assert.Equal(Redirect, request.RedirectUri);
        var query = McpOAuthAuthorizationServer.Query(await McpOAuthAuthorizationServer.BrowseAsync(request.AuthorizationUrl, token));
        return alter?.Invoke(query) ?? new McpAuthorizationResponse(query["code"]!, query["state"]!, query["iss"]);
    };

    private static Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> NoBrowser(McpOAuthTokenCache tokens) =>
        async (request, token) =>
        {
            await tokens.AuthorizationNeededAsync(token);
            throw new McpSignInRequiredException(System.Web.HttpUtility.ParseQueryString(request.AuthorizationUrl.Query)["scope"], true);
        };

    private static Task<IMcpSession> ConnectAsync(McpServerConfig server, McpOAuthOptions oauth, McpHttp.AddressPolicy? policy = null) =>
        McpTestServices.ConnectAsync(server, policy: policy, oauth: oauth, initializationTimeout: TimeSpan.FromSeconds(30));

    private static McpOAuthOptions Options(McpOAuthTokenCache tokens,
        Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> authorize, McpOAuthClient? client = null,
        string? addScope = null) =>
        new(Redirect, client, null, tokens, authorize,
            scopes => addScope is null ? scopes : (scopes ?? []).Union(addScope.Split(' '), StringComparer.Ordinal).ToArray());

    private static async Task<(McpReferenceServer Server, McpOAuthAuthorizationServer Authorization)> ProtectedAsync(McpEra era,
        IReadOnlyDictionary<string, string>? scopes = null)
    {
        var authorization = await McpOAuthAuthorizationServer.StartAsync();
        McpReferenceServer? server = null;
        server = await McpReferenceServer.StartAsync(era, configure: app => authorization.Protect(app, () => server!.Url, scopes));
        server.Tools = [McpReferenceServer.Tool("read"), McpReferenceServer.Tool("write")];
        return (server, authorization);
    }

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task SignInRunsTheAuthorizationCodeFlowWithPkceTheResourceAndIss(McpEra era)
    {
        var (server, authorization) = await ProtectedAsync(era);
        await using var _ = server;
        await using var __ = authorization;
        var config = Config(server.Url);
        var store = new MemoryCredentialStore();
        var gates = new McpOAuthRefreshGates();
        using var signIn = new McpOAuthTokenCache(store, gates, config.Id, store.Generation, SignIn(config));
        await using (var session = await ConnectAsync(config, Options(signIn, Browser())))
            Assert.Equal(["read", "write"], (await session.ListToolsAsync(TestContext.Current.CancellationToken)).Select(tool => tool.Name));

        // Dynamic registration as a web client with the Harness callback.
        var registration = Assert.Single(authorization.Registrations);
        Assert.Equal("web", registration.GetProperty("application_type").GetString());
        Assert.Equal(Redirect.AbsoluteUri, Assert.Single(registration.GetProperty("redirect_uris").EnumerateArray()).GetString());
        // PKCE S256 and the RFC 8707 resource in both requests.
        var authorize = Assert.Single(authorization.AuthorizeRequests);
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.Equal(server.Url.AbsoluteUri, authorize["resource"]);
        Assert.False(string.IsNullOrEmpty(authorize["state"]));
        var exchange = Assert.Single(authorization.TokenRequests);
        Assert.Equal(("authorization_code", server.Url.AbsoluteUri), (exchange["grant_type"], exchange["resource"]));
        Assert.True(exchange["code_verifier"].Length >= 43);
        var tokens = store.Tokens!;
        Assert.Equal(authorization.Issuer, tokens.AuthorizationServer);
        Assert.StartsWith("dcr-", tokens.ClientId);

        // A stored-token connection uses the tokens without the browser.
        using var stored = new McpOAuthTokenCache(store, gates, config.Id, store.Generation);
        await using (var session = await ConnectAsync(config, Options(stored, NoBrowser(stored))))
            Assert.Equal(2, (await session.ListToolsAsync(TestContext.Current.CancellationToken)).Count);
        Assert.Single(authorization.AuthorizeRequests);
        Assert.Single(authorization.Registrations);

        // Signing in again reuses the stored client registration: no second registration.
        using var again = new McpOAuthTokenCache(store, gates, config.Id, store.Generation, SignIn(config));
        await using (await ConnectAsync(config, Options(again, Browser()))) { }
        Assert.Single(authorization.Registrations);
        Assert.Equal(2, authorization.AuthorizeRequests.Count);
    }

    [Fact]
    public async Task APreRegisteredClientIsUsedInsteadOfRegistration()
    {
        var (server, authorization) = await ProtectedAsync(McpEra.July2026);
        await using var _ = server;
        await using var __ = authorization;
        authorization.AddClient("owner-client", "owner-secret", Redirect.AbsoluteUri);
        var config = Config(server.Url);
        var store = new MemoryCredentialStore();
        using var tokens = new McpOAuthTokenCache(store, new McpOAuthRefreshGates(), config.Id, store.Generation, SignIn(config));
        await using (await ConnectAsync(config, Options(tokens, Browser(), new McpOAuthClient("owner-client", "owner-secret")))) { }
        Assert.Empty(authorization.Registrations);
        Assert.Equal("owner-client", Assert.Single(authorization.AuthorizeRequests)["client_id"]);
        Assert.Equal("owner-secret", Assert.Single(authorization.TokenRequests)["client_secret"]);
    }

    [Theory]
    [InlineData("state")]
    [InlineData("iss")]
    public async Task AResponseWithAnotherStateOrIssuerIsRefusedBeforeTheCodeIsRedeemed(string tampered)
    {
        var (server, authorization) = await ProtectedAsync(McpEra.July2026);
        await using var _ = server;
        await using var __ = authorization;
        if (tampered == "iss") authorization.IssOverride = "http://attacker.test";
        var config = Config(server.Url);
        var store = new MemoryCredentialStore();
        using var tokens = new McpOAuthTokenCache(store, new McpOAuthRefreshGates(), config.Id, store.Generation, SignIn(config));
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(config, Options(tokens, Browser(query =>
            new McpAuthorizationResponse(query["code"]!, tampered == "state" ? query["state"] + "x" : query["state"]!, query["iss"])))));
        Assert.Contains(tampered == "state" ? "state" : "issuer", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, authorization.CodeExchanges);
        Assert.Null(store.Tokens);
    }

    [Fact]
    public async Task ConcurrentConnectionsRefreshRotatingTokensOnce()
    {
        var (server, authorization) = await ProtectedAsync(McpEra.July2026);
        await using var _ = server;
        await using var __ = authorization;
        var config = Config(server.Url);
        var store = new MemoryCredentialStore();
        var gates = new McpOAuthRefreshGates();
        authorization.AccessTokenLifetimeSeconds = 1;
        using (var signIn = new McpOAuthTokenCache(store, gates, config.Id, store.Generation, SignIn(config)))
        await using (await ConnectAsync(config, Options(signIn, Browser()))) { }
        authorization.AccessTokenLifetimeSeconds = 3600;
        authorization.RefreshDelay = TimeSpan.FromMilliseconds(300);
        await TestWait.UntilAsync(() => McpOAuthTokenCache.Expired(store.Tokens!, DateTimeOffset.UtcNow));

        var caches = Enumerable.Range(0, 4)
            .Select(_ => new McpOAuthTokenCache(store, gates, config.Id, store.Generation)).ToArray();
        try
        {
            var sessions = await Task.WhenAll(caches.Select(cache => ConnectAsync(config, Options(cache, NoBrowser(cache)))));
            foreach (var session in sessions)
            {
                Assert.Equal(2, (await session.ListToolsAsync(TestContext.Current.CancellationToken)).Count);
                await session.DisposeAsync();
            }
        }
        finally
        {
            foreach (var cache in caches) cache.Dispose();
        }
        Assert.Equal(1, authorization.RefreshRequests);
        Assert.Equal(0, authorization.RefreshReuses);
        Assert.False(McpOAuthTokenCache.Expired(store.Tokens!, DateTimeOffset.UtcNow));
    }

    // The calls of one session share its token cache: a rotated refresh token must not be sent twice.
    [Fact]
    public async Task ConcurrentCallsOfOneSessionRefreshRotatingTokensOnce()
    {
        var (server, authorization) = await ProtectedAsync(McpEra.July2026);
        await using var _ = server;
        await using var __ = authorization;
        var config = Config(server.Url);
        var store = new MemoryCredentialStore();
        authorization.AccessTokenLifetimeSeconds = 1;
        using var cache = new McpOAuthTokenCache(store, new McpOAuthRefreshGates(), config.Id, store.Generation, SignIn(config));
        await using var session = await ConnectAsync(config, Options(cache, Browser()));
        authorization.AccessTokenLifetimeSeconds = 3600;
        authorization.RefreshDelay = TimeSpan.FromMilliseconds(300);
        await TestWait.UntilAsync(() => McpOAuthTokenCache.Expired(store.Tokens!, DateTimeOffset.UtcNow));
        var before = authorization.RefreshRequests;

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => session.CallToolAsync(server.Tools[0].Name,
            JsonSerializer.SerializeToElement(new { text = "x" }), null, null, TestContext.Current.CancellationToken)));
        Assert.All(results, result => Assert.False(result.IsError));
        Assert.Equal(before + 1, authorization.RefreshRequests);
        Assert.Equal(0, authorization.RefreshReuses);
    }

    [Fact]
    public async Task FailedRefreshesInvalidateOnlyTheTokensTheyRefreshed()
    {
        var store = new MemoryCredentialStore();
        var server = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        McpOAuthTokens Expired(string access) => new(access, "Bearer", "refresh-" + access, 60, "mcp:read",
            DateTimeOffset.UtcNow.AddHours(-1), "client", null, "none", "https://as.test");
        await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("first"), token);

        // The expired tokens are handed out under the lease; the refresh fails and the SDK asks for
        // a browser: they are deleted because they are still the stored version.
        using (var cache = new McpOAuthTokenCache(store, new McpOAuthRefreshGates(), server, store.Generation))
        {
            Assert.Equal("first", (await cache.GetAsync(token))!.AccessToken);
            await cache.AuthorizationNeededAsync(token);
        }
        Assert.Null(store.Tokens);

        // Another connection stored new tokens meanwhile: the failed refresh leaves them alone.
        var gates = new McpOAuthRefreshGates();
        await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("second"), token);
        using (var cache = new McpOAuthTokenCache(store, gates, server, store.Generation))
        {
            Assert.Equal("second", (await cache.GetAsync(token))!.AccessToken);
            await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("third") with { ObtainedAt = DateTimeOffset.UtcNow }, token);
            await cache.AuthorizationNeededAsync(token);
        }
        Assert.Equal("third", store.Tokens!.AccessToken);

        // A refresh result based on a version that was replaced meanwhile is discarded.
        await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("fourth"), token);
        using (var cache = new McpOAuthTokenCache(store, gates, server, store.Generation))
        {
            Assert.Equal("fourth", (await cache.GetAsync(token))!.AccessToken);
            await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("signed-in") with { ObtainedAt = DateTimeOffset.UtcNow }, token);
            await cache.StoreAsync(Expired("refreshed") with { ObtainedAt = DateTimeOffset.UtcNow }, token);
        }
        Assert.Equal("signed-in", store.Tokens!.AccessToken);
        // The lease was released: a fresh cache can take it at once.
        using var next = new McpOAuthTokenCache(store, gates, server, store.Generation);
        await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("fifth"), token);
        Assert.Equal("fifth", (await next.GetAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token))!.AccessToken);
    }

    [Fact]
    public async Task ALeaseReleasedByItsLifetimeIsNoLongerHeld()
    {
        var store = new MemoryCredentialStore();
        var server = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        McpOAuthTokens Expired(string access) => new(access, "Bearer", "refresh-" + access, 60, "mcp:read",
            DateTimeOffset.UtcNow.AddHours(-1), "client", null, "none", "https://as.test");
        await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, Expired("first"), token);
        var gates = new McpOAuthRefreshGates { LeaseLifetime = TimeSpan.FromSeconds(2) };

        // A connection takes the lease with the expired tokens and never finishes its refresh.
        using var stalled = new McpOAuthTokenCache(store, gates, server, store.Generation);
        Assert.Equal("first", (await stalled.GetAsync(token))!.AccessToken);
        // Once the lease's lifetime passes, another connection takes it.
        using var other = new McpOAuthTokenCache(store, gates, server, store.Generation);
        Assert.Equal("first", (await other.GetAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token))!.AccessToken);
        // The first connection no longer holds it: it waits for the other's refresh instead of
        // handing out the expired tokens again (which would spend the refresh token twice).
        var waiting = stalled.GetAsync(token).AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(300), token);
        Assert.False(waiting.IsCompleted, "the expired tokens were handed out without the refresh lease");
        await other.StoreAsync(Expired("refreshed") with { ObtainedAt = DateTimeOffset.UtcNow }, token);
        Assert.Equal("refreshed", (await waiting.WaitAsync(TimeSpan.FromSeconds(10), token))!.AccessToken);
        // Giving up now deletes nothing: the lease it lost was not held when the tokens changed.
        await stalled.AuthorizationNeededAsync(token);
        Assert.Equal("refreshed", store.Tokens!.AccessToken);
    }

    [Fact]
    public async Task RefreshedTokensAreStoredEvenWhenTheRequestIsCancelled()
    {
        var store = new MemoryCredentialStore();
        var server = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        await store.ReplaceOAuthTokensAsync(server, null, store.Generation, null, new("first", "Bearer", "refresh-first", 60, "mcp:read",
            DateTimeOffset.UtcNow.AddHours(-1), "client", null, "none", "https://as.test"), token);
        using var cache = new McpOAuthTokenCache(store, new McpOAuthRefreshGates(), server, store.Generation);
        Assert.Equal("first", (await cache.GetAsync(token))!.AccessToken);
        // The authorization server already rotated the refresh token: losing the answer would lose the grant.
        await cache.StoreAsync(new("second", "Bearer", "refresh-second", 3600, "mcp:read", DateTimeOffset.UtcNow, "client", null, "none",
            "https://as.test"), new CancellationToken(canceled: true));
        Assert.Equal(("second", "refresh-second"), (store.Tokens!.AccessToken, store.Tokens.RefreshToken));
    }

    [Fact]
    public async Task AStepUpChallengeAsksForTheUnionOfScopesAndASignInGrantsIt()
    {
        var (server, authorization) = await ProtectedAsync(McpEra.July2026, new Dictionary<string, string> { ["write"] = "mcp:write" });
        await using var _ = server;
        await using var __ = authorization;
        var config = Config(server.Url);
        var store = new MemoryCredentialStore();
        var gates = new McpOAuthRefreshGates();
        using (var signIn = new McpOAuthTokenCache(store, gates, config.Id, store.Generation, SignIn(config)))
        await using (await ConnectAsync(config, Options(signIn, Browser()))) { }
        Assert.Equal("mcp:read", store.Tokens!.Scope);

        using var stored = new McpOAuthTokenCache(store, gates, config.Id, store.Generation);
        string? stepUp;
        await using (var session = await ConnectAsync(config, Options(stored, NoBrowser(stored))))
        {
            Assert.False((await session.CallToolAsync("read", JsonSerializer.SerializeToElement(new { text = "a" }), null, null,
                TestContext.Current.CancellationToken)).IsError);
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => session.CallToolAsync("write",
                JsonSerializer.SerializeToElement(new { text = "b" }), null, null, TestContext.Current.CancellationToken));
            var required = McpFailure.SignInRequired(refused);
            Assert.NotNull(required);
            stepUp = required.Scope;
        }
        Assert.Contains("mcp:write", stepUp!.Split(' '));
        Assert.Contains("mcp:read", stepUp.Split(' '));
        // The step-up tokens were not invalidated: they still work for other tools.
        Assert.Equal("mcp:read", store.Tokens!.Scope);

        using var again = new McpOAuthTokenCache(store, gates, config.Id, store.Generation, SignIn(config));
        await using (var session = await ConnectAsync(config, Options(again, Browser(), addScope: stepUp)))
            Assert.False((await session.CallToolAsync("write", JsonSerializer.SerializeToElement(new { text = "b" }), null, null,
                TestContext.Current.CancellationToken)).IsError);
        Assert.Contains("mcp:write", authorization.AuthorizeRequests.Last()["scope"]!.Split(' '));
        Assert.Contains("mcp:write", store.Tokens!.Scope!.Split(' '));
    }

    [Fact]
    public async Task DiscoveryRequestsGoThroughTheDestinationGuard()
    {
        // The authorization server is named as.test; the policy decides where that may resolve.
        var authorization = await McpOAuthAuthorizationServer.StartAsync(host: "as.test");
        await using var _ = authorization;
        McpReferenceServer? server = null;
        server = await McpReferenceServer.StartAsync(McpEra.July2026, configure: app => authorization.Protect(app, () => server!.Url));
        await using var __ = server;
        server.Tools = [McpReferenceServer.Tool("read")];
        var config = Config(server.Url);
        McpHttp.AddressPolicy Policy(bool allowAuthorizationServer) => new(_ => false,
            address => address.Equals(IPAddress.Loopback) || allowAuthorizationServer && address.Equals(IPAddress.Parse("127.0.0.2")),
            (host, _) => Task.FromResult(host == "as.test" ? new[] { IPAddress.Parse("127.0.0.2") } : [IPAddress.Loopback]));

        using (var refusedTokens = new McpOAuthTokenCache(new MemoryCredentialStore(), new McpOAuthRefreshGates(), config.Id, 1, SignIn(config)))
            await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(config, Options(refusedTokens, Browser()), Policy(false)));
        Assert.Equal(0, authorization.MetadataRequests);
        Assert.Empty(authorization.Registrations);

        // The same discovery reaches the authorization server once its address is allowed.
        using var tokens = new McpOAuthTokenCache(new MemoryCredentialStore(), new McpOAuthRefreshGates(), config.Id, 1, SignIn(config));
        await using (await ConnectAsync(config, Options(tokens, async (request, token) =>
        {
            // The browser is not the server: it reaches the authorization server directly.
            var direct = new UriBuilder(request.AuthorizationUrl) { Host = "127.0.0.1" }.Uri;
            var query = McpOAuthAuthorizationServer.Query(await McpOAuthAuthorizationServer.BrowseAsync(direct, token));
            return new McpAuthorizationResponse(query["code"]!, query["state"]!, query["iss"]);
        }), Policy(true))) { }
        Assert.True(authorization.MetadataRequests > 0);
    }
}
