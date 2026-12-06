using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// A51's request cases: DNS rebinding and cross-site requests are refused with stable codes; same-origin
// use, loopback curl and a Kubernetes API outage are unaffected.
public sealed class OwnerOriginGateTests
{
    private sealed class Managed(ManagedHostname value) : IManagedHostnameSource
    {
        internal int Reads { get; private set; }
        public ValueTask<ManagedHostname> GetAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return ValueTask.FromResult(value);
        }
    }

    private static OwnerOriginGate Gate(IManagedHostnameSource? managed = null, params string[] allowed) =>
        new(allowed, managed ?? new Managed(new(true, "harness.example.test")), NullLogger.Instance);

    [Theory]
    [InlineData("https://harness.example.test/?mode=bootstrap")]
    [InlineData("https://harness.example.test/#setup")]
    [InlineData("https://user@harness.example.test/")]
    public async Task AccountLinksAndTheRequestGateBothRejectValuesThatAreNotOrigins(string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AccountAuthentication.PublicOriginSetting] = value,
        }).Build();
        Assert.Throws<InvalidOperationException>(() => OwnerOriginGate.ReadPublicOrigin(configuration));
        var links = new AccountLinks(configuration, new Managed(new(true, "harness.example.test")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => links.ActivationAsync("example-capability", TestContext.Current.CancellationToken));
    }

    private static async Task<(int Status, bool Reached, string Body)> Run(
        OwnerOriginGate gate, string method, string path, string host, string? fetchSite = null, string? origin = null, string proto = "https")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString(host);
        context.Request.Headers[OwnerOriginGate.ForwardedProtoHeader] = proto;
        if (fetchSite is not null) context.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        if (origin is not null) context.Request.Headers.Origin = origin;
        var body = new MemoryStream();
        context.Response.Body = body;
        var reached = false;
        await gate.InvokeAsync(context, _ =>
        {
            reached = true;
            return Task.CompletedTask;
        });
        return (context.Response.StatusCode, reached, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("localhost:8080")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("[::1]:5080")]
    [InlineData("harness.example.test")]
    [InlineData("Harness.Example.Test")]
    [InlineData("harness.example.test.")]
    [InlineData("172.16.8.18")]
    public async Task AllowedHostsReachTheRoute(string host)
    {
        var result = await Run(Gate(null, "172.16.8.18"), "GET", "/api/me", host);
        Assert.True(result.Reached, host);
    }

    [Theory]
    [InlineData("attacker.example")]
    [InlineData("harness.example.test.attacker.example")]
    [InlineData("172.16.8.18")]
    [InlineData("harness-companion.example.test")]
    public async Task ARebindingHostIsRefusedOnReadsToo(string host)
    {
        var result = await Run(Gate(), "GET", "/api/settings", host);
        Assert.False(result.Reached);
        Assert.Equal(StatusCodes.Status403Forbidden, result.Status);
        Assert.Contains("\"code\":\"host_refused\"", result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownHostnameDuringADatabaseOutageIsNeverHostRefused()
    {
        var result = await Run(Gate(new Managed(new(false, null))), "GET", "/api/settings", "harness.example.test");
        Assert.False(result.Reached);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.Status);
        Assert.DoesNotContain("host_refused", result.Body, StringComparison.Ordinal);
        Assert.Contains("host_check_unavailable", result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLoopbackAndConfiguredHostsNeverReadTheManagedHostname()
    {
        var managed = new Managed(new(false, null));
        Assert.True((await Run(Gate(managed, "172.16.8.18"), "GET", "/api/me", "172.16.8.18")).Reached);
        Assert.True((await Run(Gate(managed), "GET", "/api/me", "localhost")).Reached);
        Assert.Equal(0, managed.Reads);
    }

    [Theory]
    [InlineData("POST", "cross-site", null)]
    [InlineData("PUT", "same-site", null)]
    [InlineData("PATCH", "cross-site", "https://harness.example.test")] // Sec-Fetch-Site decides when present.
    [InlineData("DELETE", "same-site", null)]
    [InlineData("POST", null, "https://attacker.example")]
    [InlineData("POST", null, "http://attacker.example:8080")]
    [InlineData("POST", null, "null")]
    [InlineData("POST", null, "file:///index.html")]
    public async Task CrossSiteUnsafeRequestsAreRefused(string method, string? fetchSite, string? origin)
    {
        var result = await Run(Gate(), method, "/api/settings", "harness.example.test", fetchSite, origin);
        Assert.False(result.Reached);
        Assert.Equal(StatusCodes.Status403Forbidden, result.Status);
        Assert.Contains("\"code\":\"cross_origin_refused\"", result.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST", "same-origin", null, "harness.example.test")]
    [InlineData("POST", "none", null, "harness.example.test")]
    [InlineData("DELETE", "same-origin", "https://harness.example.test", "harness.example.test")]
    [InlineData("PUT", null, "https://172.16.8.18", "172.16.8.18")]
    // Neither header: a non-browser client such as curl.
    [InlineData("POST", null, null, "localhost")]
    public async Task SameOriginAndNonBrowserRequestsPass(string method, string? fetchSite, string? origin, string host)
    {
        var result = await Run(Gate(null, "172.16.8.18"), method, "/api/settings", host, fetchSite, origin);
        Assert.True(result.Reached);
    }

    [Theory]
    [InlineData("http://harness.example.test")] // Same host on the wrong scheme.
    [InlineData("https://harness.example.test:8443")] // Same host on the wrong port.
    public async Task TheExactOriginIsRequiredNotJustTheHostname(string origin)
    {
        var result = await Run(Gate(), "POST", "/api/settings", "harness.example.test", null, origin);
        Assert.False(result.Reached);
        Assert.Contains("cross_origin_refused", result.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/api/me")]
    [InlineData("POST", "/api/auth/login")]
    public async Task PlainHttpReachesNoRouteExceptThePublicRoot(string method, string path)
    {
        var refused = await Run(Gate(), method, path, "harness.example.test", proto: "http");
        Assert.False(refused.Reached);
        Assert.Contains("https_required", refused.Body, StringComparison.Ordinal);
        Assert.True((await Run(Gate(), "GET", "/api/https/ca-certificate", "harness.example.test", proto: "http")).Reached);
    }

    [Theory]
    [InlineData("/api/devices")]
    [InlineData("/api/devices/enrollments/2f1cf9b8-1d15-4ef1-b5bb-4d1f6e1a3a1c/setup")]
    [InlineData("/API/Devices/support")]
    public async Task DeviceReadsAreCrossSiteProtectedBecauseTheSetupDownloadCarriesASecret(string path)
    {
        Assert.False((await Run(Gate(), "GET", path, "harness.example.test", "cross-site")).Reached);
        Assert.False((await Run(Gate(), "GET", path, "harness.example.test", null, "https://attacker.example")).Reached);
        Assert.True((await Run(Gate(), "GET", path, "harness.example.test", "same-origin")).Reached);
        Assert.True((await Run(Gate(), "GET", path, "harness.example.test")).Reached);
    }

    [Fact]
    public async Task OtherReadsStayAvailableToCrossSiteNavigation()
    {
        // The MCP OAuth callback is a GET reached by a cross-site redirect.
        Assert.True((await Run(Gate(), "GET", "/api/mcp/oauth/callback", "harness.example.test", "cross-site")).Reached);
    }

    [Theory]
    [InlineData("/api/health/live")]
    [InlineData("/api/health/ready")]
    [InlineData("/api/companion/connect")]
    [InlineData("/api/Companion/enroll")]
    [InlineData("/index.html")]
    public async Task ProbesCompanionRoutesAndStaticPathsAreOutsideTheGate(string path)
    {
        var managed = new Managed(new(true, "harness.example.test"));
        Assert.True((await Run(Gate(managed), "POST", path, "attacker.example", "cross-site")).Reached);
        Assert.Equal(0, managed.Reads);
    }

    [Theory]
    [InlineData("10.1.2.3, harness.lan")]
    [InlineData("10.1.2.3;harness.lan")]
    [InlineData("10.1.2.3 harness.lan")]
    public async Task AllowedHostsComeFromConfigurationAsAListOrAnArray(string list)
    {
        var fromList = OwnerOriginGate.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            [new KeyValuePair<string, string?>(OwnerOriginGate.AllowedHostsKey, list)]).Build(),
            new Managed(new(true, null)), NullLogger.Instance);
        var fromArray = OwnerOriginGate.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            [
                new KeyValuePair<string, string?>(OwnerOriginGate.AllowedHostsKey + ":0", "10.1.2.3"),
                new KeyValuePair<string, string?>(OwnerOriginGate.AllowedHostsKey + ":1", "harness.lan")
            ]).Build(),
            new Managed(new(true, null)), NullLogger.Instance);
        foreach (var gate in new[] { fromList, fromArray })
        {
            Assert.True((await Run(gate, "GET", "/api/me", "10.1.2.3")).Reached);
            Assert.True((await Run(gate, "GET", "/api/me", "harness.lan")).Reached);
            Assert.True((await Run(gate, "GET", "/api/me", "localhost")).Reached);
            Assert.False((await Run(gate, "GET", "/api/me", "other.lan")).Reached);
        }
    }

    [Fact]
    public async Task TheRealPipelineRefusesARebindingHostAfterTheKeyCheck()
    {
        using var factory = new TestApplicationFactory();
        using var client = factory.CreateClient();
        using var rebinding = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        rebinding.Headers.Host = "attacker.example";
        using var refused = await client.SendAsync(rebinding);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("host_refused", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var crossSite = new HttpRequestMessage(HttpMethod.Post, "/api/agents");
        crossSite.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        using var cross = await client.SendAsync(crossSite);
        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        Assert.Contains("cross_origin_refused", await cross.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        // Past both gates: an unknown route is answered by routing, with no database on this host.
        using var admitted = await client.GetAsync("/api/no-such-route");
        Assert.Equal(HttpStatusCode.NotFound, admitted.StatusCode);
    }

    private static HttpRequest Forwarded(string host, string? proto)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        if (proto is not null) context.Request.Headers["X-Forwarded-Proto"] = proto;
        return context.Request;
    }

    // Section 8.5: only NGINX's truthful $scheme, forwarded as X-Forwarded-Proto, makes a request HTTPS.
    // The managed hostname in Host never does: http://<hostname> reaches port 80 too.
    [Theory]
    [InlineData("harness.example.test", "http", false)] // http://<hostname> on port 80.
    [InlineData("harness.example.test", null, false)]
    [InlineData("harness.example.test", "https", true)]
    [InlineData("172.16.8.18", "http", false)] // The plain-HTTP address.
    [InlineData("172.16.8.18", "https", true)] // Harness's own TLS listener.
    [InlineData("localhost", "https", true)]
    [InlineData("harness.example.test", "HTTPS", false)]
    public void OnlyATruthfulSchemeSatisfiesTheHttpsRule(string host, string? proto, bool expected) =>
        Assert.Equal(expected, CompanionHttpsRule.IsHttps(Forwarded(host, proto)));

    [Fact]
    public void TwoForwardedProtoValuesAreNotHttps()
    {
        var request = Forwarded("harness.example.test", null);
        request.Headers.Append("X-Forwarded-Proto", "https");
        request.Headers.Append("X-Forwarded-Proto", "https");
        Assert.False(CompanionHttpsRule.IsHttps(request));
    }
}
