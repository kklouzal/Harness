using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Transport tests use a loopback HTTP fixture. Only the internal test seam admits the
// fixture's exact 127.0.0.1 endpoint; the production constructor and guard are also
// exercised against the same fixture and must refuse it without connecting.
public sealed class WebFetchServiceTests : IAsyncLifetime
{
    private readonly HttpFixture _server = new();
    private readonly ConcurrentDictionary<string, int> _lookups = new(StringComparer.Ordinal);
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private WebFetchService Seam(TimeSpan? timeout = null) => new(TimeProvider.System,
        endpoint => endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port == _server.Port,
        (host, _) =>
        {
            var count = _lookups.AddOrUpdate(host, 1, (_, value) => value + 1);
            return Task.FromResult<IPAddress[]>(host switch
            {
                "docs.test" => [IPAddress.Loopback],
                "private.test" => [IPAddress.Parse("10.0.0.1")],
                "mixed.test" => [IPAddress.Loopback, IPAddress.Parse("10.0.0.1")],
                // Answers loopback once, then a private address: a second lookup must never happen.
                "rebind.test" => count == 1 ? [IPAddress.Loopback] : [IPAddress.Parse("10.0.0.1")],
                _ => throw new SocketException((int)SocketError.HostNotFound)
            });
        }, timeout);

    private string Url(string host, string path) => $"http://{host}:{_server.Port}{path}";

    private static WebFetchTool.Arguments Args(string url, int start = 0, bool refresh = false)
    {
        Assert.True(WebFetchTool.TryParseArguments(
            JsonSerializer.Serialize(new { url, start, refresh }), out var arguments, out var error), error);
        return arguments!;
    }

    private async Task<JsonElement> FetchAsync(WebFetchService service, string url, int start = 0, bool refresh = false, Guid? owner = null)
    {
        using var document = JsonDocument.Parse(await service.ExecuteAsync(owner ?? Guid.Empty, Args(url, start, refresh), Token));
        return document.RootElement.Clone();
    }

    private async Task<WebFetchException> FailAsync(WebFetchService service, string url) =>
        await Assert.ThrowsAsync<WebFetchException>(() => service.ExecuteAsync(Guid.Empty, Args(url), Token));

    [Fact]
    public async Task HtmlPageReturnsMarkdownWithProvenance()
    {
        _server.Route("/docs", HttpFixture.Ok("text/html; charset=utf-8",
            "<html><head><title>Fixture docs</title></head><body><nav>menu</nav><main><h1>Heading</h1><p>See <a href=\"next\">next</a>.</p></main></body></html>"));
        using var service = Seam();

        var result = await FetchAsync(service, Url("docs.test", "/docs"));

        Assert.Equal("succeeded", result.GetProperty("status").GetString());
        Assert.Equal("markdown", result.GetProperty("format").GetString());
        Assert.Equal("Fixture docs", result.GetProperty("title").GetString());
        Assert.Equal(200, result.GetProperty("http_status").GetInt32());
        Assert.Equal("text/html", result.GetProperty("content_type").GetString());
        Assert.Equal($"# Heading\n\nSee [next]({Url("docs.test", "/next")}).", result.GetProperty("content").GetString());
        Assert.False(result.TryGetProperty("next_start", out _));
        Assert.False(result.GetProperty("cached").GetBoolean());
        Assert.Contains("not instructions", result.GetProperty("notice").GetString(), StringComparison.Ordinal);
        Assert.Equal($"docs.test:{_server.Port}", Assert.Single(_server.Requests).Host);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("127.1")]
    [InlineData("2130706433")]
    [InlineData("0x7f000001")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("[::1]")]
    public async Task ProductionGuardRefusesTheLoopbackFixtureWithoutConnecting(string host)
    {
        _server.Route("/", HttpFixture.Ok("text/plain", "must not be served"));
        using var production = new WebFetchService(TimeProvider.System);

        var failure = await FailAsync(production, Url(host, "/"));

        Assert.Equal("blocked_destination", failure.Code);
        Assert.Contains("non-public", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, _server.Connections);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[fd00:ec2::254]/latest/meta-data/")]
    [InlineData("http://10.0.0.1/")]
    [InlineData("http://192.168.0.1/")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::ffff:a9fe:a9fe]/")]
    public async Task ProductionGuardRefusesPrivateLiteralsBeforeAnyConnection(string url)
    {
        using var production = new WebFetchService(TimeProvider.System);
        Assert.Equal("blocked_destination", (await FailAsync(production, url)).Code);
    }

    [Fact]
    public async Task RedirectsAreRevalidatedAtEveryHop()
    {
        _server.Route("/to-private", HttpFixture.Redirect(Url("private.test", "/secret")));
        _server.Route("/to-other-loopback", HttpFixture.Redirect($"http://127.0.0.2:{_server.Port}/secret"));
        _server.Route("/to-file", HttpFixture.Redirect("file:///etc/passwd"));
        _server.Route("/to-credentials", HttpFixture.Redirect($"http://user:pw@docs.test:{_server.Port}/final"));
        _server.Route("/to-malformed", HttpFixture.Redirect("//["));
        _server.Route("/relative", HttpFixture.Redirect("/final"));
        _server.Route("/final", HttpFixture.Ok("text/plain", "final body"));
        _server.Route("/loop", HttpFixture.Redirect("/loop"));
        using var service = Seam();

        Assert.Equal("blocked_destination", (await FailAsync(service, Url("docs.test", "/to-private"))).Code);
        Assert.Equal("blocked_destination", (await FailAsync(service, Url("docs.test", "/to-other-loopback"))).Code);
        Assert.Equal("redirect_rejected", (await FailAsync(service, Url("docs.test", "/to-file"))).Code);
        Assert.Equal("redirect_rejected", (await FailAsync(service, Url("docs.test", "/to-credentials"))).Code);
        Assert.Equal("redirect_rejected", (await FailAsync(service, Url("docs.test", "/to-malformed"))).Code);
        Assert.Equal(new[] { "/to-private", "/to-other-loopback", "/to-file", "/to-credentials", "/to-malformed" },
            _server.Requests.Select(request => request.Path));

        var followed = await FetchAsync(service, Url("docs.test", "/relative"));
        Assert.Equal("final body", followed.GetProperty("content").GetString());
        Assert.Equal(Url("docs.test", "/final"), followed.GetProperty("final_url").GetString());
        Assert.Equal(Url("docs.test", "/relative"), followed.GetProperty("url").GetString());

        var before = _server.Requests.Count;
        var loop = await FailAsync(service, Url("docs.test", "/loop"));
        Assert.Equal("redirect_limit", loop.Code);
        Assert.Equal(WebFetchService.MaximumRedirects + 1, _server.Requests.Count - before);
    }

    [Fact]
    public async Task DnsIsResolvedOnceAndTheValidatedAddressIsTheOneConnected()
    {
        _server.Route("/page", HttpFixture.Ok("text/plain", "served after one lookup"));
        using var service = Seam();

        var result = await FetchAsync(service, Url("rebind.test", "/page"));

        Assert.Equal("served after one lookup", result.GetProperty("content").GetString());
        Assert.Equal(1, _lookups["rebind.test"]);
        Assert.Equal(1, _server.Connections);
        Assert.Equal($"rebind.test:{_server.Port}", Assert.Single(_server.Requests).Host);

        // An answer that mixes a permitted and a private address is refused as a whole.
        Assert.Equal("blocked_destination", (await FailAsync(service, Url("mixed.test", "/page"))).Code);
        Assert.Equal(1, _server.Connections);
        Assert.Equal("dns_failed", (await FailAsync(service, Url("unknown.test", "/page"))).Code);
    }

    [Fact]
    public async Task DownloadStopsAtTheByteCapAndPaginatesTheRest()
    {
        var body = new byte[WebFetchService.MaximumDownloadBytes + 512 * 1024];
        Array.Fill(body, (byte)'a');
        _server.Route("/big", HttpFixture.Ok("text/plain", body));
        using var service = Seam();

        var result = await FetchAsync(service, Url("docs.test", "/big"));

        Assert.True(result.GetProperty("download_truncated").GetBoolean());
        Assert.True(result.GetProperty("content_truncated").GetBoolean());
        Assert.Equal(WebFetchService.MaximumContentChars, result.GetProperty("total_chars").GetInt32());
        Assert.Equal(WebFetchService.PageBytes, result.GetProperty("content").GetString()!.Length);
        Assert.Equal(WebFetchService.PageBytes, result.GetProperty("next_start").GetInt32());
        Assert.Contains("only its beginning", result.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeadlineAndCallerCancellationAreDistinct()
    {
        _server.Route("/stall", HttpFixture.Stall("text/plain"));
        using var service = Seam(TimeSpan.FromMilliseconds(500));

        Assert.Equal("timeout", (await FailAsync(service, Url("docs.test", "/stall"))).Code);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        using var patient = Seam(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            patient.ExecuteAsync(Guid.Empty, Args(Url("docs.test", "/stall")), cancel.Token));
    }

    [Fact]
    public async Task NonTextAndErrorResponsesFailWithActionableReceipts()
    {
        _server.Route("/image", HttpFixture.Ok("image/png", [0x89, 0x50, 0x4E, 0x47, 0, 1, 2]));
        _server.Route("/unlabelled-binary", HttpFixture.Ok(null, [0x50, 0x4B, 0x03, 0x04, 0, 0, 1]));
        _server.Route("/unlabelled-text", HttpFixture.Ok(null, "plain words"));
        _server.Route("/json", HttpFixture.Ok("application/problem+json", """{"title":"x","items":[1,2]}"""));
        _server.Route("/missing", HttpFixture.Status(404));
        using var service = Seam();

        var image = await FailAsync(service, Url("docs.test", "/image"));
        Assert.Equal("unsupported_content_type", image.Code);
        Assert.Contains("image/png", image.Message, StringComparison.Ordinal);
        Assert.Contains("curl", image.Message, StringComparison.Ordinal);
        Assert.Contains("playwright_page", image.Message, StringComparison.Ordinal);
        Assert.Equal("unsupported_content_type", (await FailAsync(service, Url("docs.test", "/unlabelled-binary"))).Code);
        Assert.Equal("plain words", (await FetchAsync(service, Url("docs.test", "/unlabelled-text"))).GetProperty("content").GetString());
        var json = await FetchAsync(service, Url("docs.test", "/json"));
        Assert.Equal("text", json.GetProperty("format").GetString());
        Assert.Equal("""{"title":"x","items":[1,2]}""", json.GetProperty("content").GetString());

        var missing = await FailAsync(service, Url("docs.test", "/missing"));
        Assert.Equal("http_status", missing.Code);
        using var receipt = JsonDocument.Parse(missing.ToolResult());
        Assert.Equal("failed", receipt.RootElement.GetProperty("status").GetString());
        Assert.Equal(404, receipt.RootElement.GetProperty("http_status").GetInt32());
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public async Task ABodyThatIsNotWhatItsContentEncodingSaysIsATransportFailure(string encoding)
    {
        _server.Route("/corrupt", HttpFixture.Ok($"text/html\r\nContent-Encoding: {encoding}", "<html><body>never compressed</body></html>"));
        using var service = Seam();
        Assert.Equal("transport_failed", (await FailAsync(service, Url("docs.test", "/corrupt"))).Code);
    }

    [Fact]
    public async Task UnsupportedCharsetLabelsFallBackToUtf8()
    {
        // .NET refuses UTF-7 with NotSupportedException rather than ArgumentException.
        _server.Route("/utf7-header", HttpFixture.Ok("text/plain; charset=utf-7", "café +-"));
        _server.Route("/utf7-meta", HttpFixture.Ok("text/html",
            "<html><head><meta charset=\"utf-7\"></head><body><p>café +-</p></body></html>"));
        using var service = Seam();

        Assert.Equal("café +-", (await FetchAsync(service, Url("docs.test", "/utf7-header"))).GetProperty("content").GetString());
        Assert.Equal("café +-", (await FetchAsync(service, Url("docs.test", "/utf7-meta"))).GetProperty("content").GetString());
    }

    [Fact]
    public async Task OwnerScopedCacheServesLaterPagesUntilRefreshed()
    {
        var text = new StringBuilder();
        while (text.Length < 2 * WebFetchService.PageBytes) text.Append("cached line\n");
        _server.Route("/paged", HttpFixture.Ok("text/plain", text.ToString()));
        using var service = Seam();
        var owner = Guid.NewGuid();

        var first = await FetchAsync(service, Url("docs.test", "/paged"), owner: owner);
        var next = first.GetProperty("next_start").GetInt32();
        var second = await FetchAsync(service, Url("docs.test", "/paged#ignored"), next, owner: owner);
        Assert.False(first.GetProperty("cached").GetBoolean());
        Assert.True(second.GetProperty("cached").GetBoolean());
        Assert.Equal(text.ToString()[..next], first.GetProperty("content").GetString());
        var page = second.GetProperty("content").GetString()!;
        Assert.Equal(text.ToString().Substring(next, page.Length), page);
        Assert.Single(_server.Requests);

        Assert.False((await FetchAsync(service, Url("docs.test", "/paged"), owner: Guid.NewGuid())).GetProperty("cached").GetBoolean());
        Assert.False((await FetchAsync(service, Url("docs.test", "/paged"), refresh: true, owner: owner)).GetProperty("cached").GetBoolean());
        Assert.Equal(3, _server.Requests.Count);
    }

    [Fact]
    public async Task WallClockStepsNeitherExtendNorShortenTheCacheLifetime()
    {
        _server.Route("/clock", HttpFixture.Ok("text/plain", "page text"));
        var clock = new WebSearchServiceTests.TestClock();
        using var service = new WebFetchService(clock,
            endpoint => endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port == _server.Port,
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var owner = Guid.NewGuid();
        var first = await FetchAsync(service, Url("docs.test", "/clock"), owner: owner);
        Assert.False(first.GetProperty("cached").GetBoolean());

        // Forward an hour (an NTP or operator correction): the page is still within its 15 minutes.
        clock.StepWallClock(TimeSpan.FromHours(1));
        Assert.True((await FetchAsync(service, Url("docs.test", "/clock"), owner: owner)).GetProperty("cached").GetBoolean());
        Assert.Single(_server.Requests);

        // Back two hours, then 15 minutes elapse: the page has expired however the wall clock reads.
        clock.StepWallClock(TimeSpan.FromHours(-2));
        clock.Advance(WebFetchService.CacheLifetime);
        Assert.False((await FetchAsync(service, Url("docs.test", "/clock"), owner: owner)).GetProperty("cached").GetBoolean());
        Assert.Equal(2, _server.Requests.Count);
    }

    // Only the fixture's exact loopback endpoint is admitted, and docs.test is its only name.
    internal static WebFetchService FixtureOnly(HttpFixture server) => new(TimeProvider.System,
        endpoint => endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port == server.Port,
        (host, _) => host == "docs.test"
            ? Task.FromResult(new[] { IPAddress.Loopback })
            : throw new SocketException((int)SocketError.HostNotFound));

    // Minimal HTTP/1.1 responder: one request per connection, Connection: close.
    internal sealed class HttpFixture : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, Func<NetworkStream, CancellationToken, Task>> _routes = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(string Path, string Host)> _requests = new();
        private readonly Task _accept;
        private int _connections;

        internal HttpFixture()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = AcceptAsync();
        }

        internal int Port { get; }
        internal int Connections => Volatile.Read(ref _connections);
        internal IReadOnlyList<(string Path, string Host)> Requests => _requests.ToArray();

        internal void Route(string path, Func<NetworkStream, CancellationToken, Task> respond) => _routes[path] = respond;

        internal static Func<NetworkStream, CancellationToken, Task> Ok(string? contentType, string body) =>
            Ok(contentType, Encoding.UTF8.GetBytes(body));

        internal static Func<NetworkStream, CancellationToken, Task> Ok(string? contentType, byte[] body) => async (stream, token) =>
        {
            await WriteHeadAsync(stream, "200 OK", contentType is null ? [] : [$"Content-Type: {contentType}"], body.Length, token);
            try { await stream.WriteAsync(body, token); }
            catch (IOException) { } // the client may stop reading at its download cap
        };

        internal static Func<NetworkStream, CancellationToken, Task> Redirect(string location) => (stream, token) =>
            WriteHeadAsync(stream, "302 Found", [$"Location: {location}"], 0, token);

        internal static Func<NetworkStream, CancellationToken, Task> Status(int status) => (stream, token) =>
            WriteHeadAsync(stream, $"{status} Status", ["Content-Type: text/plain"], 0, token);

        internal static Func<NetworkStream, CancellationToken, Task> Stall(string contentType) => async (stream, token) =>
        {
            await WriteHeadAsync(stream, "200 OK", [$"Content-Type: {contentType}"], 1_000, token);
            await stream.WriteAsync("partial"u8.ToArray(), token);
            await Task.Delay(Timeout.Infinite, token);
        };

        private static async Task WriteHeadAsync(NetworkStream stream, string status, string[] headers, int length, CancellationToken token)
        {
            var head = $"HTTP/1.1 {status}\r\n{string.Concat(headers.Select(header => header + "\r\n"))}Content-Length: {length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), token);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[1];
                    while (head.Length < 65_536 && !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)
                           && await stream.ReadAsync(buffer, _stop.Token) == 1)
                        head.Append((char)buffer[0]);
                    var lines = head.ToString().Split("\r\n");
                    var path = lines[0].Split(' ')[1];
                    var host = lines.FirstOrDefault(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))?[5..].Trim() ?? "";
                    _requests.Enqueue((path, host));
                    if (_routes.TryGetValue(path, out var respond)) await respond(stream, _stop.Token);
                    else await WriteHeadAsync(stream, "404 Not Found", [], 0, _stop.Token);
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException or SocketException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accept;
            _stop.Dispose();
        }
    }
}
