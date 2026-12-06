using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// The server admits API requests only from the web proxy (docs/architecture.md#trust-boundaries).
// The comparison is constant-time by construction (SHA-256 digests of both sides compared with
// CryptographicOperations.FixedTimeEquals); these tests pin the admission contract around it.
public sealed class ApiProxyKeyGateTests : IClassFixture<TestApplicationFactory>
{
    private const string Key = HarnessWebApplicationFactory.ProxyKey;
    private readonly TestApplicationFactory _factory;

    public ApiProxyKeyGateTests(TestApplicationFactory factory) => _factory = factory;

    private static ApiProxyKeyGate Gate(string? key) => ApiProxyKeyGate.FromConfiguration(
        new ConfigurationBuilder().AddInMemoryCollection(
            [new KeyValuePair<string, string?>(ApiProxyKeyGate.ConfigurationKey, key)]).Build(),
        NullLogger.Instance);

    private const string CompanionKey = HarnessWebApplicationFactory.CompanionProxyKey;

    private static ApiProxyKeyGate BothKeysGate(string? companionKey = CompanionKey) => ApiProxyKeyGate.FromConfiguration(
        new ConfigurationBuilder().AddInMemoryCollection(
        [
            new KeyValuePair<string, string?>(ApiProxyKeyGate.ConfigurationKey, Key),
            new KeyValuePair<string, string?>(ApiProxyKeyGate.CompanionConfigurationKey, companionKey)
        ]).Build(),
        NullLogger.Instance);

    private static HttpRequest CompanionRequest(string path, params string[] keys)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (keys.Length > 0) context.Request.Headers[ApiProxyKeyGate.CompanionHeaderName] = keys;
        return context.Request;
    }

    // A50: neither key admits the other's routes, whichever spelling of the path is used.
    [Theory]
    [InlineData("/api/companion/connect")]
    [InlineData("/api/Companion/connect")]
    [InlineData("/API/COMPANION/CONNECT")]
    [InlineData("/api/companion")]
    [InlineData("/api/COMPANION")]
    [InlineData("/api/companion/")]
    public void TheCompanionFamilyAdmitsOnlyTheCompanionKey(string path)
    {
        var gate = BothKeysGate();
        Assert.True(ApiProxyKeyGate.IsCompanionRoute(new PathString(path)));
        Assert.True(gate.Admits(CompanionRequest(path, CompanionKey)));
        Assert.False(gate.Admits(Request(path, Key)));
        Assert.False(gate.Admits(Request(path)));
        Assert.False(gate.Admits(CompanionRequest(path, Key)));
        Assert.False(gate.Admits(CompanionRequest(path, CompanionKey, CompanionKey)));
        Assert.False(BothKeysGate(null).Admits(CompanionRequest(path, CompanionKey)));
    }

    [Theory]
    [InlineData("/api/me")]
    [InlineData("/api/companionx")]
    [InlineData("/api/companion-settings")]
    [InlineData("/api/devices")]
    [InlineData("/api/voice-device-audio/a-private-ticket")]
    [InlineData("/")]
    public void OwnerRoutesAdmitOnlyTheOwnerKey(string path)
    {
        var gate = BothKeysGate();
        Assert.False(ApiProxyKeyGate.IsCompanionRoute(new PathString(path)));
        Assert.True(gate.Admits(Request(path, Key)));
        Assert.False(gate.Admits(CompanionRequest(path, CompanionKey)));
    }

    [Theory]
    [InlineData("/api/voice-device-audio/secret", "/api/voice-device-audio/[redacted]")]
    [InlineData("/API/Voice-Device-Audio/secret", "/api/voice-device-audio/[redacted]")]
    [InlineData("/api/voice-device-audio-status", "/api/voice-device-audio-status")]
    public void RefusalLogsHideTheWholeVoiceTicketFamily(string path, string expected) =>
        Assert.Equal(expected, ApiProxyKeyGate.PathForLog(new PathString(path)));

    [Fact]
    public async Task TheVoiceReplyRouteStillRequiresTheProxyAndHttpsWithoutABrowserSession()
    {
        using var anonymous = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<CurrentIdentity>();
            services.AddScoped<CurrentIdentity>();
        }));
        using var client = anonymous.Server.CreateClient();
        const string path = "/api/voice-device-audio/no-such-ticket";
        using var bypass = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, bypass.StatusCode);
        client.DefaultRequestHeaders.Add(ApiProxyKeyGate.HeaderName, Key);
        using var cleartext = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, cleartext.StatusCode);
        client.DefaultRequestHeaders.Add(OwnerOriginGate.ForwardedProtoHeader, "https");
        using var unknown = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.True(unknown.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", Assert.Single(unknown.Headers.GetValues("Referrer-Policy")));
    }

    [Fact]
    public void TheTwoKeysMustDifferAndTheCompanionKeyObeysTheSameAlphabet()
    {
        Assert.Throws<InvalidOperationException>(() => BothKeysGate(Key));
        Assert.Throws<InvalidOperationException>(() => BothKeysGate("short"));
        Assert.Throws<InvalidOperationException>(() => BothKeysGate(CompanionKey + "\""));
    }

    [Fact]
    public async Task TheServerRefusesEachKeyOnTheOtherFamily()
    {
        using var direct = _factory.Server.CreateClient();
        using var owner = new HttpRequestMessage(HttpMethod.Get, "/api/Companion/trust") { Headers = { { ApiProxyKeyGate.HeaderName, Key } } };
        using var refused = await direct.SendAsync(owner);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var companion = new HttpRequestMessage(HttpMethod.Get, "/api/me") { Headers = { { ApiProxyKeyGate.CompanionHeaderName, CompanionKey } } };
        using var refusedOwner = await direct.SendAsync(companion);
        Assert.Equal(HttpStatusCode.Forbidden, refusedOwner.StatusCode);
    }

    private static HttpRequest Request(string path, params string[] keys)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (keys.Length > 0) context.Request.Headers[ApiProxyKeyGate.HeaderName] = keys;
        return context.Request;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcde")] // 31 characters
    [InlineData("0123456789abcdef0123456789abcdef\n")]
    [InlineData(" 0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef\"")]
    [InlineData("0123456789abcdef0123456789abcdef$x")]
    [InlineData("0123456789abcdef0123456789abcdef;")]
    [InlineData("0123456789abcdef0123456789abcdef\\")]
    [InlineData("0123456789abcdef0123456789abcdefé")]
    public void AMissingOrUnsafeKeyStopsStartup(string? key)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Gate(key));
        Assert.Contains(ApiProxyKeyGate.ConfigurationKey, exception.Message, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(key)) Assert.DoesNotContain(key, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyLengthBoundsAreInclusive()
    {
        Assert.True(Gate(new string('a', 32)).Admits(Request("/api/me", new string('a', 32))));
        Assert.True(Gate(new string('Z', 512)).Admits(Request("/api/me", new string('Z', 512))));
        Assert.Throws<InvalidOperationException>(() => Gate(new string('a', 513)));
        Assert.True(Gate("AZaz09+/=_-AZaz09+/=_-AZaz09+/=_-").Admits(Request("/api/me", "AZaz09+/=_-AZaz09+/=_-AZaz09+/=_-")));
    }

    [Fact]
    public void OnlyTheExactKeyAsTheSingleHeaderValueIsAdmitted()
    {
        var gate = Gate(Key);
        Assert.True(gate.Admits(Request("/api/me", Key)));
        Assert.True(gate.Admits(Request("/api/conversations/x/turns", Key)));
        Assert.True(gate.Admits(Request("/", Key)));

        Assert.False(gate.Admits(Request("/api/me")));
        Assert.False(gate.Admits(Request("/api/me", "")));
        Assert.False(gate.Admits(Request("/api/me", Key, Key)));
        Assert.False(gate.Admits(Request("/api/me", "wrong", Key)));
        Assert.False(gate.Admits(Request("/api/me", Key.ToUpperInvariant())));
        Assert.False(gate.Admits(Request("/api/me", Key[..^1])));
        Assert.False(gate.Admits(Request("/api/me", Key + "0")));
        Assert.False(gate.Admits(Request("/api/me", "X" + Key[1..])));
        Assert.False(gate.Admits(Request("/api/me", Key[..^1] + "X")));
        Assert.False(gate.Admits(Request("/api/me", " " + Key)));
        Assert.False(gate.Admits(Request("/api/me", new string('a', ApiProxyKeyGate.MaximumLength + 1))));
        Assert.False(gate.Admits(Request("/api/me", new string('é', ApiProxyKeyGate.MaximumLength))));
        // Without a request header there is nothing to read the key from elsewhere.
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/me";
        context.Request.QueryString = new QueryString("?" + ApiProxyKeyGate.HeaderName + "=" + Key);
        Assert.False(gate.Admits(context.Request));
    }

    [Theory]
    [InlineData("/api/health/live", true)]
    [InlineData("/api/health/ready", true)]
    [InlineData("/api/health/live/", false)]
    [InlineData("/API/health/live", false)]
    [InlineData("/api/health/livex", false)]
    [InlineData("/api/health", false)]
    [InlineData("/api/runtime", false)]
    [InlineData("/api/provider/status", false)]
    public void OnlyTheProbeEndpointsAreExempt(string path, bool exempt)
    {
        Assert.Equal(exempt, ApiProxyKeyGate.IsExempt(new PathString(path)));
        Assert.Equal(exempt, Gate(Key).Admits(Request(path)));
    }

    [Fact]
    public async Task TheServerRejectsDirectRequestsAndAdmitsProxiedOnes()
    {
        // TestServer's own client carries no proxy key: a direct connection to the server.
        using var direct = _factory.Server.CreateClient();
        using var proxied = _factory.CreateClient();

        using (var live = await direct.GetAsync("/api/health/live"))
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using (var ready = await direct.GetAsync("/api/health/ready"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode); // no database here, but not gated

        foreach (var request in new Func<HttpRequestMessage>[]
        {
            () => new(HttpMethod.Get, "/api/me"),
            () => new(HttpMethod.Get, "/api/runtime"),
            () => new(HttpMethod.Get, "/api/no-such-route"),
            () => new(HttpMethod.Put, "/api/settings") { Content = JsonContent.Create(new { }) },
            () => new(HttpMethod.Get, "/api/me") { Headers = { { ApiProxyKeyGate.HeaderName, "wrong-key-0123456789abcdef0123456789" } } },
            () => new(HttpMethod.Get, "/api/me") { Headers = { { ApiProxyKeyGate.HeaderName, new[] { Key, Key } } } },
        })
        {
            using var message = request();
            using var response = await direct.SendAsync(message);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var body = await response.Content.ReadFromJsonAsync<ErrorBody>();
            Assert.Equal("This request did not come through the Harness web proxy.", body?.Error);
        }

        // The same route the direct client was refused: routing answers it now that the key is present.
        using var missing = await proxied.GetAsync("/api/no-such-route");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public void TheServerDoesNotStartWithoutAKey()
    {
        using var factory = new UnkeyedFactory();
        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        Assert.Contains(messages, message => message.Contains(
            $"Required configuration '{ApiProxyKeyGate.ConfigurationKey}' is missing or empty.", StringComparison.Ordinal));
    }

    private sealed record ErrorBody(string Error);

    private sealed class UnkeyedFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
        });
    }
}
