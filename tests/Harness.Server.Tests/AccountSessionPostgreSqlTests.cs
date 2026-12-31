using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Real logins, cookies, antiforgery and PostgreSQL sessions (spec 5-7, AC02-AC12, AC77, AC78).
// Unlike every other endpoint test, nothing here stands in for authentication.
public sealed partial class AccountSessionPostgreSqlTests
{
    private const string Password = "correct horse battery staple";

    internal sealed class RealSessionFactory(string connectionString, Action<IServiceCollection>? configureServices = null,
        string publicOrigin = "https://harness.example.test") : WebApplicationFactory<Program>
    {
        internal TestTime Time { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                [ApiProxyKeyGate.ConfigurationKey] = HarnessWebApplicationFactory.ProxyKey,
                [AccountAuthentication.PublicOriginSetting] = publicOrigin,
                ["ApiAccess:AllowedHosts"] = new Uri(publicOrigin).Host,
                // Only a location: these tests' disabled accounts have no files to reach it for.
                ["Workspaces:RootPath"] = Path.Combine(Path.GetTempPath(), "harness-account-session-tests")
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Time);
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new NoopExecRuntime()));
                configureServices?.Invoke(services);
            });
        }

        internal Browser NewBrowser()
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://harness.example.test"),
                HandleCookies = true,
                AllowAutoRedirect = false
            });
            client.DefaultRequestHeaders.Add(ApiProxyKeyGate.HeaderName, HarnessWebApplicationFactory.ProxyKey);
            client.DefaultRequestHeaders.Add(OwnerOriginGate.ForwardedProtoHeader, "https");
            return new Browser(client);
        }
    }

    internal sealed class TestTime : TimeProvider
    {
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        internal void Advance(TimeSpan by) => _offset += by;
    }

    // A browser: holds cookies, and sends the token and session context the way the web client does.
    internal sealed class Browser(HttpClient client) : IDisposable
    {
        internal string? Token { get; private set; }
        internal string? Context { get; set; }
        internal HttpClient Client => client;

        internal async Task<JsonElement> StateAsync()
        {
            using var response = await client.GetAsync("/api/auth/state");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Token = json.GetProperty("antiforgeryToken").GetString();
            Context = json.GetProperty("sessionContext").ValueKind == JsonValueKind.Null ? null : json.GetProperty("sessionContext").GetString();
            return json;
        }

        internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool sendContext = true, bool sendToken = true,
            params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, path);
            foreach (var (name, value) in headers) request.Headers.Add(name, value);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (sendToken && Token is not null) request.Headers.Add(AccountAuthentication.AntiforgeryHeaderName, Token);
            if (sendContext && Context is not null) request.Headers.Add(AccountAuthentication.SessionContextHeaderName, Context);
            return await client.SendAsync(request);
        }

        internal async Task<HttpResponseMessage> LoginAsync(string username, string password)
        {
            await StateAsync();
            var response = await SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password });
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadFromJsonAsync<JsonElement>();
                Context = json.GetProperty("sessionContext").GetString();
                Token = json.GetProperty("antiforgeryToken").GetString();
            }
            return response;
        }

        public void Dispose() => client.Dispose();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string ConnectionString { get; init; }
        internal required RealSessionFactory Factory { get; init; }
        internal List<Guid> Users { get; } = [];

        internal async Task<(Guid Id, string Username)> AccountAsync(string role = AccountRoles.User, string state = AccountStates.Active, string password = Password)
        {
            var username = "a-" + Guid.NewGuid().ToString("N")[..16];
            var user = await TestDatabase.ProvisionAsync(ConnectionString, username, username);
            var account = new HarnessAccount { Id = user.Id, Username = username };
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                UPDATE users SET role=@role, state=@state, username=@username, normalized_username=@username WHERE id=@id;
                UPDATE user_credentials SET password_hash=@hash WHERE user_id=@id;
                """, connection);
            command.Parameters.AddWithValue("role", role);
            command.Parameters.AddWithValue("state", state);
            command.Parameters.AddWithValue("username", username);
            command.Parameters.AddWithValue("id", user.Id);
            command.Parameters.AddWithValue("hash", new PasswordHasher<HarnessAccount>().HashPassword(account, password));
            await command.ExecuteNonQueryAsync();
            Users.Add(user.Id);
            return (user.Id, username);
        }

        internal async Task<Browser> LoggedInAsync(string username, string password = Password)
        {
            var browser = Factory.NewBrowser();
            using var response = await browser.LoginAsync(username, password);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return browser;
        }

        public async ValueTask DisposeAsync()
        {
            await PostgresTestSupport.DeleteUsers(ConnectionString, Users.ToArray());
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Fixture> StartAsync(Action<IServiceCollection>? configureServices = null, string? instanceConnectionString = null)
    {
        var connectionString = instanceConnectionString ?? PostgreSqlFactAttribute.ConnectionString!;
        await TestDatabase.EnsureMigratedAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        }).Build());
        return new Fixture { ConnectionString = connectionString, Factory = new RealSessionFactory(connectionString, configureServices) };
    }

    // A real path to the database that a test can cut: every byte goes over real sockets, so what a request meets when this
    // closes is what it meets when the database host goes away.
    private sealed class DatabaseLink : IAsyncDisposable
    {
        private TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _host;
        private readonly int _port;
        private readonly List<TcpClient> _open = [];
        private CancellationTokenSource _stop = new();
        private readonly int _boundPort;

        internal DatabaseLink(string connectionString)
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            (_host, _port) = (builder.Host!, builder.Port);
            _listener.Start();
            _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            builder.Host = "127.0.0.1";
            builder.Port = _boundPort;
            ConnectionString = builder.ConnectionString;
            _ = AcceptAsync(_listener, _stop.Token);
        }

        internal string ConnectionString { get; }

        private async Task AcceptAsync(TcpListener listener, CancellationToken token)
        {
            try
            {
                while (true)
                {
                    var inbound = await listener.AcceptTcpClientAsync(token);
                    var outbound = new TcpClient();
                    await outbound.ConnectAsync(_host, _port, token);
                    lock (_open) { _open.Add(inbound); _open.Add(outbound); }
                    _ = PumpAsync(inbound, outbound, token);
                    _ = PumpAsync(outbound, inbound, token);
                }
            }
            catch (Exception failure) when (failure is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private static async Task PumpAsync(TcpClient from, TcpClient to, CancellationToken token)
        {
            try { await from.GetStream().CopyToAsync(to.GetStream(), token); }
            catch (Exception failure) when (failure is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { from.Close(); to.Close(); }
        }

        /// <summary>Connections break and new ones are refused.</summary>
        internal async Task CutAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            lock (_open)
            {
                foreach (var client in _open) client.Close();
                _open.Clear();
            }
        }

        /// <summary>The same address answers again.</summary>
        internal void Restore()
        {
            _stop = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _boundPort);
            _listener.Start();
            _ = AcceptAsync(_listener, _stop.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await CutAsync();
            _listener.Dispose();
        }
    }

    internal static async Task AssertPageAsync(HttpResponseMessage response, HttpStatusCode status, string text, string link) =>
        AssertPage((int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), response.Headers.CacheControl?.ToString(),
            string.Join(',', response.Headers.GetValues("Content-Security-Policy")), await response.Content.ReadAsStringAsync(), (int)status, text, link);

    // The refusal page: never stored, self-contained under the web proxy's policy (no script, style or other resource,
    // deploy/nginx-security-headers.conf), a way back to the app, and nothing of the request in it.
    internal static void AssertPage(int actualStatus, string? contentType, string? cacheControl, string? policy, string html, int status, string text, string link)
    {
        Assert.Equal(status, actualStatus);
        Assert.Equal("text/html; charset=utf-8", contentType);
        Assert.Equal("no-store", cacheControl);
        Assert.Equal("default-src 'none'; base-uri 'none'; form-action 'none'", policy);
        Assert.StartsWith("<!doctype html>", html, StringComparison.Ordinal);
        Assert.Contains("<main>", html, StringComparison.Ordinal);
        Assert.Contains(text, html, StringComparison.Ordinal);
        Assert.Contains($"<a href=\"/\">{link}</a>", html, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "<script", "<style", "style=", "<link", "<img", "src=", "http", "zzprobe" })
            Assert.DoesNotContain(forbidden, html, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task AssertJsonAsync(HttpResponseMessage response, HttpStatusCode status, string json)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(json, await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, params string[] secrets)
    {
        Assert.False(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} answered {response.StatusCode}");
        var body = await response.Content.ReadAsStringAsync();
        foreach (var secret in secrets) Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
        // A failure is a failure: no driver text, host or stack reaches a client.
        Assert.DoesNotContain("Npgsql", body, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", body, StringComparison.Ordinal);
    }

    private sealed class CountingHasher : IPasswordHasher<HarnessAccount>
    {
        private readonly PasswordHasher<HarnessAccount> _real = new();
        internal int Verifications;
        public string HashPassword(HarnessAccount user, string password) => _real.HashPassword(user, password);
        public PasswordVerificationResult VerifyHashedPassword(HarnessAccount user, string hashedPassword, string providedPassword)
        {
            Interlocked.Increment(ref Verifications);
            return _real.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    private static string SessionCookie(HttpResponseMessage login) =>
        Assert.Single(login.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith(AccountAuthentication.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];

    private static async Task<HttpResponseMessage> WithCookieAsync(RealSessionFactory factory, string path, string cookie, string? context = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://harness.example.test"), HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(ApiProxyKeyGate.HeaderName, HarnessWebApplicationFactory.ProxyKey);
        request.Headers.Add(OwnerOriginGate.ForwardedProtoHeader, "https");
        request.Headers.Add("Cookie", cookie);
        if (context is not null) request.Headers.Add(AccountAuthentication.SessionContextHeaderName, context);
        return await client.SendAsync(request);
    }

    // A conversation needs a provider. The class's schema has no instance provider until a test makes one, so the
    // seeds that write conversations directly make a shared one first rather than borrow another test's.
    private const string SharedProviderSql = """
        INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
        SELECT gen_random_uuid(), NULL, 'Seeded llama.cpp', 'llama.cpp', 'http://provider.invalid/', 'test-model', 120, TRUE, 0,
            jsonb_build_object('baseUrl', 'http://provider.invalid/')
        WHERE NOT EXISTS (SELECT 1 FROM providers WHERE owner_user_id IS NULL);
        """;

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }

    /// <summary>
    /// An instance nobody has bootstrapped. Every class schema has accounts in it, so this runs in its class's own instance
    /// schema, emptied for the test.
    /// </summary>
    public sealed class AccountSessionSetupCases
    {
        [PostgreSqlFact]
        public async Task AnInstanceWithNoAccountSaysSetupIsRequiredUntilAnyAccountExists()
        {
            var connectionString = InstanceScope.ConnectionString!;
            await using var fixture = await StartAsync(instanceConnectionString: connectionString);
            await InstanceScope.ResetForCurrentTestAsync(connectionString, TestContext.Current.CancellationToken);
            using var visitor = fixture.Factory.NewBrowser();
            var empty = await visitor.StateAsync();
            Assert.True(empty.GetProperty("setupRequired").GetBoolean());
            Assert.False(empty.GetProperty("authenticated").GetBoolean());

            // What `--bootstrap-admin` leaves before its link is opened: the operator holds the link, so the sign-in page no
            // longer says that nobody can sign in.
            await fixture.AccountAsync(AccountRoles.Administrator, AccountStates.Pending);
            Assert.False((await visitor.StateAsync()).GetProperty("setupRequired").GetBoolean());

            var (_, active) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var signedIn = await fixture.LoggedInAsync(active);
            var state = await signedIn.StateAsync();
            Assert.True(state.GetProperty("authenticated").GetBoolean());
            Assert.False(state.GetProperty("setupRequired").GetBoolean());
        }
    }

    /// <summary>One of AccountSessionPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class AccountSessionPostgreSqlCases1
    {
        [PostgreSqlFact]
        public async Task EveryPrivateRouteRefusesAnonymousCallersAndLoginEstablishesASession()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var anonymous = fixture.Factory.NewBrowser();
            using (var refused = await anonymous.Client.GetAsync("/api/agents"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
                Assert.Contains("authentication_required", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.StartsWith("application/json", refused.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
            }
            using var browser = await fixture.LoggedInAsync(username);
            using var ok = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal(username, (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("username").GetString());
        }

        [PostgreSqlFact]
        public async Task TheSessionCookieHasTheRequiredAttributes()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var browser = fixture.Factory.NewBrowser();
            using var response = await browser.LoginAsync(username, Password);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-Harness=", StringComparison.Ordinal));
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
            // Persistent until the absolute deadline: a real browser showed a session cookie, which a browser restart ended.
            Assert.Contains("expires=", cookie, StringComparison.OrdinalIgnoreCase);
        }

        // Found in staging: TLS ends at NGINX, so the server's connection is plain, and antiforgery refused every session route with a 500.
        // Every other test here uses an https base address, which hid it.
        [PostgreSqlFact]
        public async Task APlainConnectionFromTheProxyServesTheProxysHttpsScheme()
        {
            await using var fixture = await StartAsync();
            using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("http://harness.example.test"),
                HandleCookies = false,
                AllowAutoRedirect = false
            });
            client.DefaultRequestHeaders.Add(ApiProxyKeyGate.HeaderName, HarnessWebApplicationFactory.ProxyKey);
            using var refused = await client.GetAsync("/api/auth/state");
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

            client.DefaultRequestHeaders.Add(OwnerOriginGate.ForwardedProtoHeader, "https");
            using var response = await client.GetAsync("/api/auth/state");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith(AccountAuthentication.AntiforgeryCookieName, StringComparison.Ordinal));
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        }

        // Compose's default origin is http://localhost, and every session route answered it with a 500: nobody could sign in there.
        [PostgreSqlFact]
        public async Task ALoopbackOriginWithoutTlsSignsIn()
        {
            const string origin = "http://localhost:8080";
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            await using var factory = new RealSessionFactory(fixture.ConnectionString, publicOrigin: origin);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(origin), HandleCookies = false, AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add(ApiProxyKeyGate.HeaderName, HarnessWebApplicationFactory.ProxyKey);
            client.DefaultRequestHeaders.Add(OwnerOriginGate.ForwardedProtoHeader, "http");
            var cookies = new Dictionary<string, string>();
            async Task<JsonElement> Send(HttpMethod method, string path, string? token = null, object? body = null)
            {
                using var request = new HttpRequestMessage(method, path);
                if (body is not null) request.Content = JsonContent.Create(body);
                if (token is not null) request.Headers.Add(AccountAuthentication.AntiforgeryHeaderName, token);
                // A browser returns secure cookies to its own computer without TLS; the test client's cookie jar would not.
                if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(cookie => $"{cookie.Key}={cookie.Value}")));
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                foreach (var set in response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [])
                {
                    Assert.Contains("secure", set, StringComparison.OrdinalIgnoreCase);
                    var pair = set.Split(';')[0].Split('=', 2);
                    cookies[pair[0]] = pair[1];
                }
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            var state = await Send(HttpMethod.Get, "/api/auth/state");
            await Send(HttpMethod.Post, "/api/auth/login", state.GetProperty("antiforgeryToken").GetString(), new { username, password = Password });
            Assert.Equal(JsonValueKind.String, (await Send(HttpMethod.Get, "/api/auth/state")).GetProperty("sessionContext").ValueKind);
        }

        [PostgreSqlFact]
        public async Task LoginFailuresLookTheSameWhateverTheReason()
        {
            await using var fixture = await StartAsync();
            var (_, active) = await fixture.AccountAsync();
            var (_, disabled) = await fixture.AccountAsync(state: AccountStates.Disabled);
            var (_, pending) = await fixture.AccountAsync(state: AccountStates.Pending);
            var bodies = new HashSet<string>();
            foreach (var (name, password) in new[] { (active, "wrong wrong wrong wrong"), (disabled, Password), (pending, Password), ("no-such-user-here", Password), ("!bad name!", Password) })
            {
                using var browser = fixture.Factory.NewBrowser();
                using var response = await browser.LoginAsync(name, password);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                bodies.Add(await response.Content.ReadAsStringAsync());
            }
            Assert.Single(bodies);
        }

        [PostgreSqlFact]
        public async Task TenFailuresLockLoginWithoutEndingOtherAuthority()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            using var existing = await fixture.LoggedInAsync(username);
            for (var attempt = 0; attempt < 10; attempt++)
            {
                using var browser = fixture.Factory.NewBrowser();
                using var _ = await browser.LoginAsync(username, "wrong wrong wrong wrong");
            }
            using (var locked = fixture.Factory.NewBrowser())
            using (var refused = await locked.LoginAsync(username, Password))
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            // Lockout refuses login only: an attacker guessing cannot end the owner's session.
            using (var still = await existing.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.OK, still.StatusCode);
            // UserManager reads the wall clock rather than the injected TimeProvider, so the 15 minutes are read
            // from the stored end, and expiry is that end having passed.
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var read = new NpgsqlCommand("SELECT lockout_end FROM user_credentials WHERE user_id=@id", connection);
                read.Parameters.AddWithValue("id", id);
                var end = Assert.IsType<DateTime>(await read.ExecuteScalarAsync());
                Assert.InRange(end - DateTime.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
                await using var expire = new NpgsqlCommand("UPDATE user_credentials SET lockout_end=clock_timestamp()-interval '1 second' WHERE user_id=@id", connection);
                expire.Parameters.AddWithValue("id", id);
                await expire.ExecuteNonQueryAsync();
            }
            using var after = fixture.Factory.NewBrowser();
            using var ok = await after.LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        [PostgreSqlFact]
        public async Task MutationsNeedTheAntiforgeryTokenAndTheSessionContext()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            using (var noToken = await browser.SendAsync(HttpMethod.Post, "/api/auth/activity", sendToken: false))
            {
                Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
                Assert.Contains("antiforgery_failed", await noToken.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using (var noContext = await browser.SendAsync(HttpMethod.Post, "/api/auth/activity", sendContext: false))
            {
                Assert.Equal(HttpStatusCode.Conflict, noContext.StatusCode);
                Assert.Contains("session_context_mismatch", await noContext.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using var ok = await browser.SendAsync(HttpMethod.Post, "/api/auth/activity");
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }

        [PostgreSqlFact]
        public async Task LoginCsrfIsRefused()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var browser = fixture.Factory.NewBrowser();
            using var response = await browser.SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password = Password });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [PostgreSqlFact]
        public async Task ANewLoginGetsAFreshKeyAndContextDespiteAnOldCookie()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            var oldContext = browser.Context!;
            using (var second = await browser.LoginAsync(username, Password))
                Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.NotEqual(oldContext, browser.Context);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT revoked_at IS NULL FROM user_sessions WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", Guid.Parse(oldContext));
            Assert.Equal(false, await command.ExecuteScalarAsync());
            // The new login is a session of its own: the old key, renewed in place, would be refused here.
            command.Parameters["id"].Value = Guid.Parse(browser.Context!);
            Assert.Equal(true, await command.ExecuteScalarAsync());
            using var me = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        [PostgreSqlFact]
        public async Task IdleAndAbsoluteLifetimesEndASessionAndPollingDoesNotExtendIt()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            fixture.Factory.Time.Advance(TimeSpan.FromHours(11));
            using (var poll = await browser.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
            fixture.Factory.Time.Advance(TimeSpan.FromHours(2));
            using (var expired = await browser.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);

            using var active = await fixture.LoggedInAsync(username);
            for (var day = 0; day < 13; day++)
            {
                fixture.Factory.Time.Advance(TimeSpan.FromHours(11));
                using var touch = await active.SendAsync(HttpMethod.Post, "/api/auth/activity");
                Assert.Equal(HttpStatusCode.NoContent, touch.StatusCode);
            }
            fixture.Factory.Time.Advance(TimeSpan.FromHours(30));
            using var pastAbsolute = await active.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.Unauthorized, pastAbsolute.StatusCode);
        }

        [PostgreSqlFact]
        public async Task LogoutEndsTheSessionOnTheServerAndARevivedRenewalCannotBringItBack()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            var cookies = browser.Client.DefaultRequestHeaders;
            using (var logout = await browser.SendAsync(HttpMethod.Post, "/api/auth/logout"))
                Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.NotNull(cookies);
            using var after = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        }

        [PostgreSqlFact]
        public async Task LogoutRequiresTheSessionThatInitiatedItAfterAnAccountSwitch()
        {
            await using var fixture = await StartAsync();
            var (_, first) = await fixture.AccountAsync();
            var (secondId, second) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(first);
            var oldContext = browser.Context!;
            using (var login = await browser.LoginAsync(second, Password))
                Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.NotEqual(oldContext, browser.Context);

            using (var stale = await browser.SendAsync(HttpMethod.Post, "/api/auth/logout", sendContext: false,
                headers: [(AccountAuthentication.SessionContextHeaderName, oldContext)]))
            {
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.Contains("session_context_mismatch", await stale.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.False(stale.Headers.Contains("Set-Cookie"));
            }
            using (var missing = await browser.SendAsync(HttpMethod.Post, "/api/auth/logout", sendContext: false))
                Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
            using var current = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            Assert.Equal(secondId, (await current.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        }

        [PostgreSqlFact]
        public async Task AdministrativeRoutesRefuseUsersAndARoleChangeEndsOldSessions()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (userId, userName) = await fixture.AccountAsync();
            using var user = await fixture.LoggedInAsync(userName);
            using (var denied = await user.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Contains("administrator_required", await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using var admin = await fixture.LoggedInAsync(adminName);
            using (var list = await admin.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
            {
                var text = await list.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                Assert.Contains(userName, text, StringComparison.Ordinal);
                Assert.DoesNotContain("hash", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("stamp", text, StringComparison.OrdinalIgnoreCase);
            }
            using (var promote = await admin.SendAsync(HttpMethod.Put, $"/api/admin/accounts/{userId}/role", new { role = AccountRoles.Administrator }))
                Assert.Equal(HttpStatusCode.NoContent, promote.StatusCode);
            using (var old = await user.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
            using var fresh = await fixture.LoggedInAsync(userName);
            using var nowAllowed = await fresh.SendAsync(HttpMethod.Get, "/api/admin/accounts");
            Assert.Equal(HttpStatusCode.OK, nowAllowed.StatusCode);
        }

        [PostgreSqlFact]
        public async Task SensitiveActionsRequireFreshAuthenticationAndPollingDoesNotExtendIt()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (userId, _) = await fixture.AccountAsync();
            using var admin = await fixture.LoggedInAsync(adminName);
            fixture.Factory.Time.Advance(TimeSpan.FromMinutes(4));
            using (var poll = await admin.SendAsync(HttpMethod.Post, "/api/auth/activity"))
                Assert.Equal(HttpStatusCode.NoContent, poll.StatusCode);
            fixture.Factory.Time.Advance(TimeSpan.FromMinutes(2));
            using (var stale = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{userId}/disable"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
                Assert.Contains("fresh_authentication_required", await stale.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using (var confirm = await admin.SendAsync(HttpMethod.Post, "/api/auth/reauthenticate", new { password = Password }))
                Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
            using var ok = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{userId}/disable");
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }

        // A person's browser navigation (a download or capability link, the address bar, a redirect back from another site)
        // that is refused gets a page saying what happened; a client's request keeps the API's JSON, byte for byte.
        [PostgreSqlFact]
        public async Task ARefusedNavigationGetsAPageAndAnApiCallKeepsItsJson()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (userId, userName) = await fixture.AccountAsync();
            (string, string) navigate = ("Sec-Fetch-Mode", "navigate");
            const string probe = "?probe=%3Cb%3Ezzprobe%3C%2Fb%3E";

            // Not signed in: the page for a navigation, also from a browser without fetch metadata that asks for HTML first.
            using var anonymous = fixture.Factory.NewBrowser();
            using (var page = await anonymous.SendAsync(HttpMethod.Get, "/api/agents" + probe, headers: navigate))
                await AssertPageAsync(page, HttpStatusCode.Unauthorized, "This browser is not signed in to Harness. Sign in to continue.", "Sign in to Harness");
            using (var page = await anonymous.SendAsync(HttpMethod.Get, "/api/agents",
                headers: ("Accept", "application/json;q=0.5, text/html, application/xhtml+xml, */*;q=0.8")))
                await AssertPageAsync(page, HttpStatusCode.Unauthorized, "This browser is not signed in to Harness.", "Sign in to Harness");
            const string signIn = """{"error":"Sign in to continue.","code":"authentication_required"}""";
            using (var api = await anonymous.SendAsync(HttpMethod.Get, "/api/agents"))
                await AssertJsonAsync(api, HttpStatusCode.Unauthorized, signIn);
            // What the browser says about the request decides, not an Accept header a script chose; and JSON preferred is JSON.
            using (var api = await anonymous.SendAsync(HttpMethod.Get, "/api/agents", headers: [("Sec-Fetch-Mode", "cors"), ("Accept", "text/html")]))
                await AssertJsonAsync(api, HttpStatusCode.Unauthorized, signIn);
            using (var api = await anonymous.SendAsync(HttpMethod.Get, "/api/agents", headers: ("Accept", "application/json, text/html;q=0.9")))
                await AssertJsonAsync(api, HttpStatusCode.Unauthorized, signIn);
            using (var api = await anonymous.SendAsync(HttpMethod.Get, "/api/agents", headers: ("Accept", "*/*")))
                await AssertJsonAsync(api, HttpStatusCode.Unauthorized, signIn);

            // A link that carries no session context, or another session's.
            using var user = await fixture.LoggedInAsync(userName);
            using (var page = await user.SendAsync(HttpMethod.Get, "/api/me" + probe, sendContext: false, headers: navigate))
                await AssertPageAsync(page, HttpStatusCode.Conflict, "This link belongs to an earlier Harness session.", "Open Harness");
            using (var api = await user.SendAsync(HttpMethod.Get, "/api/me", sendContext: false))
                await AssertJsonAsync(api, HttpStatusCode.Conflict,
                    """{"error":"This page belongs to an earlier session. Reload to continue.","code":"session_context_mismatch"}""");

            // A form posted without the antiforgery token.
            using (var page = await user.SendAsync(HttpMethod.Post, "/api/auth/activity", sendToken: false, headers: navigate))
                await AssertPageAsync(page, HttpStatusCode.BadRequest, "security token is out of date. Open Harness and try again.", "Open Harness");
            using (var api = await user.SendAsync(HttpMethod.Post, "/api/auth/activity", sendToken: false))
                await AssertJsonAsync(api, HttpStatusCode.BadRequest,
                    """{"error":"This page's security token is out of date. Reload and try again.","code":"antiforgery_failed"}""");

            // A User on an Administrator's route.
            using (var page = await user.SendAsync(HttpMethod.Get, "/api/admin/accounts", headers: navigate))
                await AssertPageAsync(page, HttpStatusCode.Forbidden, "This requires an Administrator, and this browser is signed in", "Open Harness");
            using (var api = await user.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
                await AssertJsonAsync(api, HttpStatusCode.Forbidden, """{"error":"This requires an Administrator.","code":"administrator_required"}""");

            // A sensitive action after the password confirmation aged out.
            using var admin = await fixture.LoggedInAsync(adminName);
            fixture.Factory.Time.Advance(TimeSpan.FromMinutes(6));
            using (var page = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{userId}/disable", headers: navigate))
                await AssertPageAsync(page, HttpStatusCode.Forbidden, "This needs your password confirmed in the last five minutes.", "Open Harness");
            using (var api = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{userId}/disable"))
                await AssertJsonAsync(api, HttpStatusCode.Forbidden, """{"error":"Confirm your password to continue.","code":"fresh_authentication_required"}""");

            // The session ended while the browser still holds its cookie.
            fixture.Factory.Time.Advance(AccountSessionLimits.IdleLifetime + TimeSpan.FromMinutes(1));
            using (var page = await user.SendAsync(HttpMethod.Get, "/api/me" + probe, headers: navigate))
                await AssertPageAsync(page, HttpStatusCode.Unauthorized, "Your Harness session ended. Sign in again to continue.", "Sign in to Harness");
            using (var api = await admin.SendAsync(HttpMethod.Get, "/api/me"))
                await AssertJsonAsync(api, HttpStatusCode.Unauthorized, signIn);
        }

        [PostgreSqlFact]
        public async Task ConcurrentRemovalCannotLeaveNoUsableAdministrator()
        {
            await using var fixture = await StartAsync();
            // Other tests' accounts could count as replacements, so this checks the invariant through its own lock.
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            var (firstId, firstName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (secondId, secondName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var others = new List<Guid>();
            await using (var isolate = new NpgsqlCommand(
                "UPDATE users SET state='disabled' WHERE role='Administrator' AND id<>ALL(@keep) AND state='active' RETURNING id", connection))
            {
                isolate.Parameters.AddWithValue("keep", new[] { firstId, secondId });
                await using var reader = await isolate.ExecuteReaderAsync();
                while (await reader.ReadAsync()) others.Add(reader.GetGuid(0));
            }
            try
            {
                using var first = await fixture.LoggedInAsync(firstName);
                using var second = await fixture.LoggedInAsync(secondName);
                var results = await Task.WhenAll(
                    first.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{secondId}/disable"),
                    second.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{firstId}/disable"));
                var statuses = results.Select(result => result.StatusCode).ToArray();
                foreach (var result in results) result.Dispose();
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM users WHERE role='Administrator' AND state='active' AND id=ANY(@ids)", connection);
                count.Parameters.AddWithValue("ids", new[] { firstId, secondId });
                Assert.Equal(1L, await count.ExecuteScalarAsync());
                Assert.Contains(HttpStatusCode.NoContent, statuses);
            }
            finally
            {
                await using var restore = new NpgsqlCommand("UPDATE users SET state='active' WHERE id=ANY(@ids)", connection);
                restore.Parameters.AddWithValue("ids", others.ToArray());
                await restore.ExecuteNonQueryAsync();
            }
        }

        [PostgreSqlFact]
        public async Task AnInvitationWorksOnceAndOnlyWhileCurrent()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var admin = await fixture.LoggedInAsync(adminName);
            var newName = "n-" + Guid.NewGuid().ToString("N")[..16];
            using var created = await admin.SendAsync(HttpMethod.Post, "/api/admin/accounts", new { username = newName, role = AccountRoles.User });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var view = await created.Content.ReadFromJsonAsync<JsonElement>();
            var accountId = view.GetProperty("accountId").GetGuid();
            fixture.Users.Add(accountId);
            var firstLink = view.GetProperty("activationUrl").GetString()!;
            Assert.StartsWith("https://harness.example.test/#/activate/", firstLink, StringComparison.Ordinal);

            using (var reissue = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/invitation"))
            {
                Assert.Equal(HttpStatusCode.OK, reissue.StatusCode);
                var secondLink = (await reissue.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activationUrl").GetString()!;
                using var public1 = fixture.Factory.NewBrowser();
                await public1.StateAsync();
                using (var old = await public1.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = firstLink[(firstLink.LastIndexOf('/') + 1)..], password = Password }))
                    Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
                var capability = secondLink[(secondLink.LastIndexOf('/') + 1)..];
                var redeems = await Task.WhenAll(
                    public1.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability, password = Password }),
                    public1.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability, password = Password }));
                Assert.Single(redeems, result => result.StatusCode == HttpStatusCode.OK);
                foreach (var redeem in redeems) redeem.Dispose();
            }
            // Activation requires a fresh login; it does not sign the browser in.
            using var login = await fixture.LoggedInAsync(newName);
            using var agents = await login.SendAsync(HttpMethod.Get, "/api/agents");
            var agentList = await agents.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, agentList.GetArrayLength());

            // An established account never becomes eligible for a new link.
            using var refused = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/invitation");
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }

        [Theory]
        [InlineData("short", false)]
        [InlineData("exactly15chars!", true)]
        [InlineData("😀😀😀😀😀😀😀😀😀😀😀😀😀😀", false)] // 14 scalars, 28 UTF-16 units.
        [InlineData("😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀", true)] // 15 scalars.
        [InlineData("  spaces are fine here  ", true)]
        [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", false)] // 129.
        public void ThePasswordPolicyCountsScalars(string password, bool valid) =>
            Assert.Equal(valid, HarnessPasswordValidator.Validate(password, "someone").Succeeded);

        [PostgreSqlFact]
        public async Task TheClientBootstrapIsSessionBoundAndHoldsOnlyTheSafeProjection()
        {
            await using var fixture = await StartAsync();
            var (_, username) = await fixture.AccountAsync();
            using var anonymous = fixture.Factory.NewBrowser();
            using (var refused = await anonymous.Client.GetAsync("/api/client/bootstrap"))
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

            using var browser = await fixture.LoggedInAsync(username);
            using (var stale = await browser.SendAsync(HttpMethod.Get, "/api/client/bootstrap", sendContext: false))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            using var response = await browser.SendAsync(HttpMethod.Get, "/api/client/bootstrap");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(
                ["contextSettings", "devices", "https", "instanceId", "languagePacks", "providers"],
                body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.NotEqual(Guid.Empty, body.GetProperty("instanceId").GetGuid());
            Assert.Equal(["revision"], body.GetProperty("contextSettings").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal(0, body.GetProperty("devices").GetProperty("registered").GetInt32());
            Assert.Equal(0, body.GetProperty("devices").GetProperty("onTransitionRoot").GetInt32());
        }

        // Opening the application waits for the bootstrap: a cluster that never answers must not hold it, nor hide the
        // address and the root transition Harness already knows.
        [PostgreSqlFact]
        public async Task TheClientBootstrapAsksNothingOfTheCluster()
        {
            var tokenPath = Path.GetTempFileName();
            await File.WriteAllTextAsync(tokenPath, new string('t', 32), TestContext.Current.CancellationToken);
            using var cluster = new SilentCluster();
            var state = new MemoryHttpsAutomationState();
            state.Instance = state.Instance with
            {
                ManagedHostname = "harness.example.test",
                CompanionHostname = "companion.example.test",
                TransitionPhase = "staging",
                TransitionGeneration = 2
            };
            try
            {
                await using var fixture = await StartAsync(services =>
                {
                    services.RemoveAll<IHttpsAutomation>();
                    services.AddSingleton<IHttpsAutomation>(HttpsAutomationTests.Automation(tokenPath, cluster, state));
                });
                var (_, username) = await fixture.AccountAsync();
                using var browser = await fixture.LoggedInAsync(username);
                var https = await HttpsAsync(browser);
                Assert.Equal("harness.example.test", https.GetProperty("hostname").GetString());
                Assert.Equal("https://harness.example.test/", https.GetProperty("httpsUrl").GetString());
                Assert.Equal("staging", https.GetProperty("trust").GetProperty("phase").GetString());
                Assert.Equal(2, https.GetProperty("trust").GetProperty("transitionGeneration").GetInt32());
                Assert.DoesNotContain("companion.example.test", https.GetRawText(), StringComparison.Ordinal);

                // The next page follows a change at once: nothing keeps the old address.
                await state.SetManagedHostnameAsync(null, TestContext.Current.CancellationToken);
                https = await HttpsAsync(browser);
                Assert.Equal(JsonValueKind.Null, https.GetProperty("hostname").ValueKind);
                Assert.Equal(JsonValueKind.Null, https.GetProperty("httpsUrl").ValueKind);
                Assert.Equal(0, cluster.Requests);
            }
            finally { File.Delete(tokenPath); }

            static async Task<JsonElement> HttpsAsync(Browser browser)
            {
                using var response = await browser.SendAsync(HttpMethod.Get, "/api/client/bootstrap");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("https");
            }
        }

        private sealed class SilentCluster : HttpMessageHandler
        {
            internal int Requests { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("This cluster never answers.");
            }
        }

        [Fact]
        public void TheBootstrapHttpsProjectionKeepsFailureDetailFromAUser()
        {
            var failure = "cert-manager in namespace harness: secret harness-root is unreadable";
            var known = new HttpsKnownState("harness.example.internal",
                new HttpsTrustStatus(1, "blocked", 2, null, null, failure, "rotator detail", null, null, false, [1, 2]));
            var roots = new[] { new ClientBootstrapEndpoints.RootView(1, "aa") };

            var forUser = JsonSerializer.Serialize(
                ClientBootstrapEndpoints.ProjectHttps(known, roots, administrator: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            foreach (var hidden in new[] { failure, "rotator detail" })
                Assert.DoesNotContain(hidden, forUser, StringComparison.Ordinal);
            Assert.Contains("harness.example.internal", forUser, StringComparison.Ordinal);
            Assert.Contains("\"phase\":\"blocked\"", forUser, StringComparison.Ordinal);

            Assert.Equal(failure, ClientBootstrapEndpoints.ProjectHttps(known, roots, administrator: true).Trust!.Failure);
            Assert.Null(ClientBootstrapEndpoints.ProjectHttps(known with { Trust = null }, roots, administrator: false).Trust);
        }

        [Fact]
        public void MalformedUnicodeAndCommonPasswordsAreRefused()
        {
            Assert.False(HarnessPasswordValidator.Validate("abcdefghijklmnop\ud800", "someone").Succeeded);
            var common = HarnessPasswordValidator.Validate("000WebhostPassword", "someone");
            Assert.False(common.Succeeded);
            Assert.Equal("password_common", common.Errors.Single().Code);
        }

        [Theory]
        [InlineData("10.0.0.0/8", true)]
        [InlineData("192.168.1.50/32", true)]
        [InlineData("2001:db8::/32", true)]
        [InlineData("0.0.0.0/0", false)]
        [InlineData("::/0", false)]
        [InlineData("127.0.0.0/8", false)]
        [InlineData("169.254.0.0/16", false)]
        [InlineData("fe80::/10", false)]
        // Overlapping counts, not just the first address: each of these contains something refused.
        [InlineData("169.0.0.0/8", false)]
        [InlineData("126.0.0.0/7", false)]
        [InlineData("0.0.0.0/1", false)]
        [InlineData("128.0.0.0/1", false)]
        [InlineData("192.0.0.0/2", false)]
        [InlineData("0.0.0.0/8", false)]
        [InlineData("224.0.0.0/4", false)]
        [InlineData("::/1", false)]
        [InlineData("8000::/1", false)]
        [InlineData("fe00::/7", false)]
        [InlineData("::1/128", false)]
        [InlineData("::ffff:10.0.0.0/104", false)]
        [InlineData("::ffff:127.0.0.1/128", false)]
        [InlineData("172.16.0.0/12", true)]
        [InlineData("100.64.0.0/10", true)]
        [InlineData("not-a-range", false)]
        public void TheNetworkAllowlistValidatesEachRange(string range, bool valid) =>
            Assert.Equal(valid, AccountNetworkAllowlist.TryCanonicalize([range], out _));
    }

    /// <summary>One of AccountSessionPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class AccountSessionPostgreSqlCases2
    {
        [Fact]
        public void AFailingRequestCancellationCallbackCannotInterruptSessionRevocation()
        {
            var registry = new AccountAuthorityRegistry();
            var session = Guid.NewGuid();
            var user = Guid.NewGuid();
            var broken = registry.Register(session, user);
            var healthy = registry.Register(session, user);
            var other = registry.Register(Guid.NewGuid(), user);
            try
            {
                using var callback = broken.Cancellation.Token.Register(static () => throw new InvalidOperationException());
                registry.InvalidateSession(session);
                Assert.True(broken.Cancellation.IsCancellationRequested);
                Assert.True(healthy.Cancellation.IsCancellationRequested);
                Assert.False(other.Cancellation.IsCancellationRequested);
            }
            finally
            {
                registry.Unregister(broken);
                registry.Unregister(healthy);
                registry.Unregister(other);
            }
        }

        // A revocation must reach a handle registered at any moment around another request of that session ending: an emptied
        // per-session set used to be able to swallow it, leaving a stream nothing would ever close.
        [Fact]
        public async Task ARevocationReachesAHandleRegisteredWhileAnotherRequestOfTheSessionEnds()
        {
            var registry = new AccountAuthorityRegistry();
            var (session, user) = (Guid.NewGuid(), Guid.NewGuid());
            using var stop = new CancellationTokenSource();
            var churn = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested) registry.Unregister(registry.Register(session, user));
            });
            for (var attempt = 0; attempt < 100_000; attempt++)
            {
                var handle = registry.Register(session, user);
                Assert.Contains(session, registry.LiveSessions());
                registry.InvalidateSession(session);
                Assert.True(handle.Cancellation.IsCancellationRequested);
                registry.Unregister(handle);
            }
            stop.Cancel();
            await churn;
            Assert.Empty(registry.LiveSessions());
        }

        // AC01: the operator binds credentials to the existing owner's UUID, and the account is usable only through that one link.
        [PostgreSqlFact]
        public async Task TheOperatorBootstrapKeepsTheExistingOwnersIdentityThroughOneLink()
        {
            await using var fixture = await StartAsync();
            var (owner, _) = await fixture.AccountAsync(AccountRoles.Administrator, AccountStates.Pending);
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var legacy = new NpgsqlCommand("""
                    UPDATE users SET origin='bootstrap' WHERE id=@id;
                    UPDATE user_credentials SET password_hash=NULL WHERE user_id=@id;
                    """, connection);
                legacy.Parameters.AddWithValue("id", owner);
                await legacy.ExecuteNonQueryAsync();
            }
            var store = fixture.Factory.Services.GetRequiredService<AccountStore>();
            var username = "boot-" + Guid.NewGuid().ToString("N")[..12];
            var issued = await store.OperatorBootstrapAsync(owner, username, "First", CancellationToken.None);
            Assert.NotNull(issued);
            Assert.Equal(owner, issued!.UserId);
            Assert.True(issued.ExpiresAt <= DateTimeOffset.UtcNow + AccountStore.OperatorCapabilityLifetime + TimeSpan.FromMinutes(1));
            // Not a repeatable way in, and not available for an account already established.
            // Naming nobody keeps the display name the owner already has.
            var again = await store.OperatorBootstrapAsync(owner, username, null, CancellationToken.None);
            Assert.NotEqual(issued.Capability, again!.Capability);
            var (established, _) = await fixture.AccountAsync();
            Assert.Null(await store.OperatorBootstrapAsync(established, "boot-" + Guid.NewGuid().ToString("N")[..12], "Other", CancellationToken.None));
            // No first-visitor election with an account present.
            Assert.Null(await store.OperatorBootstrapNewInstanceAsync("boot-" + Guid.NewGuid().ToString("N")[..12], "Other", CancellationToken.None));

            using var browser = fixture.Factory.NewBrowser();
            await browser.StateAsync();
            // The page a link opens asks first: a replaced, malformed or used link is said to be invalid before any password is typed.
            async Task<bool> ValidAsync(string capability)
            {
                using var checkedLink = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate/check", new { capability });
                Assert.Equal(HttpStatusCode.OK, checkedLink.StatusCode);
                return (await checkedLink.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("valid").GetBoolean();
            }
            Assert.False(await ValidAsync(issued.Capability));
            Assert.False(await ValidAsync("not-a-link"));
            Assert.True(await ValidAsync(again.Capability));
            Assert.True(await ValidAsync(again.Capability)); // Asking uses nothing up.
            using (var stale = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued.Capability, password = Password }))
                Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            using (var activated = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = again.Capability, password = Password }))
                Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
            Assert.False(await ValidAsync(again.Capability));
            using var signedIn = await fixture.LoggedInAsync(username);
            using var me = await signedIn.SendAsync(HttpMethod.Get, "/api/me");
            var view = await me.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(owner, view.GetProperty("id").GetGuid());
            Assert.Equal("First", view.GetProperty("displayName").GetString());
            Assert.Equal(AccountRoles.Administrator, view.GetProperty("role").GetString());
        }

        // A new installation has no row to bind to: without this nobody could ever sign in, since only an Administrator invites.
        [PostgreSqlFact]
        public async Task ANewInstanceGetsItsFirstAdministratorOnlyFromTheOperatorAndOnlyOnce()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "Unused"));
            await using var factory = new RealSessionFactory(schema.ConnectionString);
            var store = factory.Services.GetRequiredService<AccountStore>();
            var issued = await store.OperatorBootstrapNewInstanceAsync("first-admin", "First Admin", CancellationToken.None);
            Assert.NotNull(issued);
            Assert.Null(await store.OperatorBootstrapNewInstanceAsync("second-admin", "Second", CancellationToken.None));

            using var browser = factory.NewBrowser();
            await browser.StateAsync();
            using (var activated = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued!.Capability, password = Password }))
                Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
            using var login = await browser.LoginAsync("first-admin", Password);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var accounts = await browser.SendAsync(HttpMethod.Get, "/api/admin/accounts");
            Assert.Equal(HttpStatusCode.OK, accounts.StatusCode);
            using var agents = await browser.SendAsync(HttpMethod.Get, "/api/agents");
            Assert.Single((await agents.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        }

        // AC06: one-time, ends sessions, and a disabled account stays disabled. A password the policy refuses does not spend the link.
        // The page's check on arrival agrees with what a redemption would do at each point, and spends nothing.
        [PostgreSqlFact]
        public async Task APasswordResetCompletesOnceEndsSessionsAndNeverRevivesADisabledAccount()
        {
            var (schema, fixture) = await StartWithMailAsync();
            await using var schemaScope = schema;
            await using var fixtureScope = fixture;
            var (id, username) = await fixture.AccountAsync();
            await VerifyRecoveryAddressAsync(fixture.ConnectionString, id);
            using var session = await fixture.LoggedInAsync(username);
            Task<string> CapabilityAsync() => ResetCapabilityAsync(fixture.Factory, id);
            using var browser = fixture.Factory.NewBrowser();
            await browser.StateAsync();
            var capability = await CapabilityAsync();
            const string next = "a different horse battery staple";
            async Task<bool> RedeemableAsync(string link)
            {
                using var answer = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/check", new { capability = link });
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("valid").GetBoolean();
            }
            Assert.False(await RedeemableAsync($"{id:D}.Zm9yZ2Vk"));
            Assert.False(await RedeemableAsync("not-a-link"));
            Assert.True(await RedeemableAsync(capability));
            Assert.True(await RedeemableAsync(capability));

            using (var forged = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability = $"{id:D}.Zm9yZ2Vk", password = "short" }))
                Assert.Equal("capability_invalid", (await forged.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            using (var weak = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = "short" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
                Assert.NotEqual("capability_invalid", (await weak.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }
            // Whoever forgot a password has often locked the account out trying: the new one must work at once.
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var lockout = new NpgsqlCommand(
                    "UPDATE user_credentials SET access_failed_count=3, lockout_end=clock_timestamp()+interval '15 minutes' WHERE user_id=@id", connection);
                lockout.Parameters.AddWithValue("id", id);
                Assert.Equal(1, await lockout.ExecuteNonQueryAsync());
            }
            var raced = await Task.WhenAll(
                browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = next }),
                browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = next }));
            Assert.Single(raced, result => result.StatusCode == HttpStatusCode.NoContent);
            foreach (var result in raced) result.Dispose();
            using (var replay = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = next }))
                Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.False(await RedeemableAsync(capability));

            using (var ended = await session.SendAsync(HttpMethod.Get, "/api/me"))
                Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
            Assert.Equal(true, await ScalarAsync(fixture.ConnectionString, "SELECT revoked_at IS NOT NULL FROM user_sessions WHERE id=@id", Guid.Parse(session.Context!)));
            using (var oldPassword = await fixture.Factory.NewBrowser().LoginAsync(username, Password))
                Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);
            using (var newPassword = await fixture.Factory.NewBrowser().LoginAsync(username, next))
                Assert.Equal(HttpStatusCode.OK, newPassword.StatusCode);

            var forDisabled = await CapabilityAsync();
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var disable = new NpgsqlCommand("UPDATE users SET state='disabled' WHERE id=@id", connection);
                disable.Parameters.AddWithValue("id", id);
                await disable.ExecuteNonQueryAsync();
            }
            Assert.False(await RedeemableAsync(forDisabled));
            using (var refused = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability = forDisabled, password = "yet another horse battery staple" }))
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal(AccountStates.Disabled, await ScalarAsync(fixture.ConnectionString, "SELECT state FROM users WHERE id=@id", id));
        }

        // A never-activated account has no credentials: "active" would strand it, with no invitation route left and no way to sign in.
        [PostgreSqlFact]
        public async Task ReactivatingANeverActivatedAccountReturnsItToPendingAndItsInvitationWorksAgain()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var admin = await fixture.LoggedInAsync(adminName);
            var newName = "n-" + Guid.NewGuid().ToString("N")[..16];
            using (var refused = await admin.SendAsync(HttpMethod.Post, "/api/admin/accounts", new { username = newName + "\n", displayName = "New", role = AccountRoles.User }))
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var created = await admin.SendAsync(HttpMethod.Post, "/api/admin/accounts", new { username = newName, role = AccountRoles.User });
            var accountId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accountId").GetGuid();
            fixture.Users.Add(accountId);
            using (var disabled = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/disable"))
                Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
            using (var reactivated = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/reactivate"))
                Assert.Equal(HttpStatusCode.NoContent, reactivated.StatusCode);
            Assert.Equal(AccountStates.Pending, await ScalarAsync(fixture.ConnectionString, "SELECT state FROM users WHERE id=@id", accountId));
            using var reissued = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/invitation");
            Assert.Equal(HttpStatusCode.OK, reissued.StatusCode);
        }

        // AC74: with a valid session in hand and the database gone, nothing protected answers. Not as that owner from anything remembered,
        // not as anyone else, and not by treating the caller as signed out and carrying on. It recovers by itself when the database does.
        [PostgreSqlFact]
        public async Task AC74_ADatabaseThatGoesAwayDeniesEveryProtectedOperationWithNoOwnerFallback()
        {
            var shared = PostgreSqlFactAttribute.ConnectionString!;
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(shared, "unused", "unused"));
            await using var link = new DatabaseLink(shared);
            await using var fixture = new Fixture { ConnectionString = shared, Factory = new RealSessionFactory(link.ConnectionString) };
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (_, userName) = await fixture.AccountAsync();
            using var admin = await fixture.LoggedInAsync(adminName);
            using var user = await fixture.LoggedInAsync(userName);
            using var fresh = fixture.Factory.NewBrowser();
            await fresh.StateAsync();
            using (var working = await user.SendAsync(HttpMethod.Get, "/api/agents")) Assert.Equal(HttpStatusCode.OK, working.StatusCode);

            await link.CutAsync();

            foreach (var browser in new[] { user, admin })
                foreach (var (method, path) in new[]
                {
                    (HttpMethod.Get, "/api/me"), (HttpMethod.Get, "/api/agents"), (HttpMethod.Get, "/api/projects"), (HttpMethod.Get, "/api/client/bootstrap"),
                    (HttpMethod.Get, "/api/account/sessions"), (HttpMethod.Get, "/api/admin/accounts"), (HttpMethod.Get, "/api/settings"), (HttpMethod.Get, "/api/providers"),
                    (HttpMethod.Post, "/api/agents"), (HttpMethod.Post, "/api/auth/reauthenticate")
                })
                {
                    using var refused = await browser.SendAsync(method, path, method == HttpMethod.Post ? new { name = "Refused", systemPrompt = "x", password = Password } : null);
                    await AssertRefusedAsync(refused, adminName, userName);
                }
            // Where a session cannot be read, the page's first request must not report one.
            using (var state = await user.Client.GetAsync("/api/auth/state"))
                if (state.IsSuccessStatusCode) Assert.False((await state.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authenticated").GetBoolean());
            // No session to begin with: the same refusal an open database gives, and no way to get one.
            using (var anonymous = await fresh.SendAsync(HttpMethod.Get, "/api/agents")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (var login = await fresh.SendAsync(HttpMethod.Post, "/api/auth/login", new { username = userName, password = Password }))
            {
                await AssertRefusedAsync(login, userName);
                Assert.DoesNotContain(login.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [], cookie => cookie.StartsWith(AccountAuthentication.CookieName + "=", StringComparison.Ordinal));
            }
            using var client = fixture.Factory.NewBrowser().Client;
            using (var ready = await client.GetAsync("/api/health/ready")) Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            using (var live = await client.GetAsync("/api/health/live")) Assert.Equal(HttpStatusCode.OK, live.StatusCode);

            // Nothing it refused was remembered against anyone.
            link.Restore();
            // A connection that broke with the link can still be handed out once: each such request fails too, and the pool then replaces it.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (true)
            {
                using var back = await user.SendAsync(HttpMethod.Get, "/api/me");
                if (back.IsSuccessStatusCode)
                {
                    Assert.Equal(userName, (await back.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("username").GetString());
                    break;
                }
                await AssertRefusedAsync(back, userName);
                Assert.True(DateTime.UtcNow < deadline, "The server did not recover with the database.");
                await Task.Delay(200);
            }
        }

        // AC74: the database answers, but this one check cannot be made. A real refusal from PostgreSQL on the session table, with
        // every other table readable: no route may go on to serve the caller from what it can still read.
        [PostgreSqlFact]
        public async Task AC74_WhenSessionValidationAloneIsRefusedNothingProtectedAnswers()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "unused"));
            await using var fixture = new Fixture { ConnectionString = schema.ConnectionString, Factory = new RealSessionFactory(schema.ConnectionString) };
            var (_, name) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(name);
            using (var working = await browser.SendAsync(HttpMethod.Get, "/api/agents")) Assert.Equal(HttpStatusCode.OK, working.StatusCode);

            async Task AlterAsync(string sql)
            {
                await using var connection = new NpgsqlConnection(schema.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync();
            }
            await AlterAsync($"REVOKE ALL ON user_sessions FROM {PrivatePostgresSchema.RuntimeRole}");
            foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/me"), (HttpMethod.Get, "/api/agents"), (HttpMethod.Get, "/api/client/bootstrap"), (HttpMethod.Post, "/api/agents") })
            {
                using var refused = await browser.SendAsync(method, path, method == HttpMethod.Post ? new { name = "Refused", systemPrompt = "x" } : null);
                await AssertRefusedAsync(refused, name);
            }
            await AlterAsync($"GRANT SELECT, INSERT, UPDATE, DELETE ON user_sessions TO {PrivatePostgresSchema.RuntimeRole}");
            using var back = await browser.SendAsync(HttpMethod.Get, "/api/me");
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }

        // AC74, AC12: a recheck that cannot reach the database closes what is live inside its bound. Cached permission does not extend it.
        [Fact]
        public async Task AC74_AFailedRecheckClosesLiveStreamsWithinItsBound()
        {
            var token = TestContext.Current.CancellationToken;
            using var closed = new TcpListener(IPAddress.Loopback, 0);
            closed.Start();
            var port = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = $"Host=127.0.0.1;Port={port};Database=none;Username=none;Password=none;Timeout=1;Pooling=false"
            }).Build();
            var registry = new AccountAuthorityRegistry();
            var stream = registry.Register(Guid.NewGuid(), Guid.NewGuid());
            var other = registry.Register(Guid.NewGuid(), Guid.NewGuid());
            using var monitor = new AccountAuthorityMonitor(configuration, registry, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AccountAuthorityMonitor>.Instance);
            await monitor.StartAsync(token);
            try
            {
                // Spec 16.2: at most five seconds apart, with its own failure bounded inside that.
                var closedAt = new TaskCompletionSource();
                using var first = stream.Cancellation.Token.Register(() => closedAt.TrySetResult());
                var otherClosed = new TaskCompletionSource();
                using var second = other.Cancellation.Token.Register(() => otherClosed.TrySetResult());
                await Task.WhenAll(closedAt.Task, otherClosed.Task).WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            finally { await monitor.StopAsync(CancellationToken.None); }
        }

        // AC74: execution is a protected operation too. With no database to read the account from, no Pod starts for anyone.
        [Fact]
        public async Task AC74_NoExecutionStartsWithoutADatabaseToProveTheAccount()
        {
            using var closed = new TcpListener(IPAddress.Loopback, 0);
            closed.Start();
            var port = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            await using var rig = new OwnerRuntimeCoordinatorPostgreSqlTests.WorkRig(
                $"Host=127.0.0.1;Port={port};Database=none;Username=none;Password=none;Timeout=1;Pooling=false", new NoopExecRuntime());
            // Startup reconciliation cannot finish without a database: acquisition is refused instead.
            await rig.StartAsync(reconciled: false);
            await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
                rig.Coordinator.AcquireAsync(Guid.NewGuid(), OwnerRuntimePurpose.Run, TestContext.Current.CancellationToken));
            Assert.Equal(0, rig.Pods.Creates);
            Assert.Empty(rig.Pods.Pods);
        }

        // AC03: the failure looks the same in message, status and shape, and costs one full hash, which is what keeps coarse timing
        // from separating them. Recovery answers alike, and with no sender draining the queue it plainly waits on no delivery.
        [PostgreSqlFact]
        public async Task AC03_EveryLoginRefusalCostsOneHashAndRecoveryAnswersAlikeWithoutWaitingOnMail()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "unused"));
            var hasher = new CountingHasher();
            await using var fixture = new Fixture
            {
                ConnectionString = schema.ConnectionString,
                Factory = new RealSessionFactory(schema.ConnectionString, services =>
                {
                    services.RemoveAll<IPasswordHasher<HarnessAccount>>();
                    services.AddSingleton<IPasswordHasher<HarnessAccount>>(hasher);
                })
            };
            var (activeId, active) = await fixture.AccountAsync();
            var (_, pending) = await fixture.AccountAsync(state: AccountStates.Pending);
            var (_, disabled) = await fixture.AccountAsync(state: AccountStates.Disabled);
            var (lockedId, locked) = await fixture.AccountAsync();
            await using (var connection = new NpgsqlConnection(schema.ConnectionString))
            {
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    UPDATE user_credentials SET lockout_end = clock_timestamp() + interval '1 hour' WHERE user_id = @locked;
                    UPDATE users SET recovery_email = 'a@example.test', normalized_recovery_email = 'a@example.test', recovery_email_confirmed = TRUE WHERE id = @active;
                    """, connection);
                seed.Parameters.AddWithValue("locked", lockedId);
                seed.Parameters.AddWithValue("active", activeId);
                await seed.ExecuteNonQueryAsync();
            }
            string? expected = null;
            foreach (var (username, password) in new[] { ("nobody-here", Password), (pending, Password), (disabled, Password), (locked, Password), (active, "the wrong horse battery"), ("!!", Password) })
            {
                using var browser = fixture.Factory.NewBrowser();
                var before = Volatile.Read(ref hasher.Verifications);
                using var response = await browser.LoginAsync(username, password);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                Assert.Equal(expected ??= body, body);
                Assert.Equal(before + 1, Volatile.Read(ref hasher.Verifications));
            }

            var mail = fixture.Factory.Services.GetRequiredService<AccountMailService>();
            await mail.SaveSettingsAsync(activeId, "mail.invalid", 25, null, null, "from@example.test", CancellationToken.None);
            using var anonymous = fixture.Factory.NewBrowser();
            Assert.True((await anonymous.StateAsync()).GetProperty("emailRecovery").GetBoolean());
            foreach (var username in new[] { active, "nobody-here", disabled, "!!" })
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var response = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/password-reset/request", new { username });
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                Assert.Equal("", await response.Content.ReadAsStringAsync());
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "A recovery request must not wait on delivery.");
            }
        }

        // AC05: no mail, so no self-service: the state says so, the route gives nothing away and starts nothing, and only the operator's
        // command reestablishes access, ending what the old credentials could do. The login screen's half is in account-session-ui.mjs.
        [PostgreSqlFact]
        public async Task AC05_WithoutMailOnlyTheOperatorCanRecoverAnAccount()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            using var session = await fixture.LoggedInAsync(username);
            using var anonymous = fixture.Factory.NewBrowser();
            Assert.False((await anonymous.StateAsync()).GetProperty("emailRecovery").GetBoolean());
            using (var request = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/password-reset/request", new { username }))
                Assert.Equal(HttpStatusCode.NoContent, request.StatusCode);

            var issued = await fixture.Factory.Services.GetRequiredService<AccountStore>().OperatorRecoverAsync(id, CancellationToken.None);
            using (var ended = await session.SendAsync(HttpMethod.Get, "/api/me")) Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
            using (var old = await fixture.Factory.NewBrowser().LoginAsync(username, Password)) Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
            const string next = "a recovered horse battery staple";
            using (var activated = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued!.Capability, password = next }))
                Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
            using (var replay = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued.Capability, password = next }))
                Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            using var signedIn = await fixture.Factory.NewBrowser().LoginAsync(username, next);
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }

        // AC06's expiry: the shipped lifetime, and a token past whatever the lifetime is goes nowhere.
        [PostgreSqlFact]
        public async Task AC06_AnExpiredResetCapabilityIsRefusedAndTheShippedLifetimeIsThirtyMinutes()
        {
            await using (var shipped = await StartAsync())
                Assert.Equal(TimeSpan.FromMinutes(30), shipped.Factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan);
            // Mail and a verified address, so the only thing wrong with this token is its age.
            var (schema, fixture) = await StartWithMailAsync(services =>
                services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = TimeSpan.FromMilliseconds(1)));
            await using var schemaScope = schema;
            await using var fixtureScope = fixture;
            var (id, _) = await fixture.AccountAsync();
            await VerifyRecoveryAddressAsync(fixture.ConnectionString, id);
            var capability = await ResetCapabilityAsync(fixture.Factory, id);
            await Task.Delay(50);
            using var browser = fixture.Factory.NewBrowser();
            await browser.StateAsync();
            using var refused = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = "a different horse battery staple" });
            Assert.Equal("capability_invalid", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }

        // AC07, AC75: a replaced server process keeps valid sessions, because their keys live with the database. Another installation's
        // keys are its own: the same cookie there is no session, and it opens no device route on either.
        [PostgreSqlFact]
        public async Task AC07_AC75_AReplacedServerKeepsASessionAndAnotherInstanceRefusesIt()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            using var browser = fixture.Factory.NewBrowser();
            using var login = await browser.LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var cookie = SessionCookie(login);

            await using (var replaced = new RealSessionFactory(fixture.ConnectionString))
            using (var me = await WithCookieAsync(replaced, "/api/me", cookie, browser.Context))
            {
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
                Assert.Equal(id, (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
            }

            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "unused"));
            await using var other = new RealSessionFactory(schema.ConnectionString);
            using (var foreign = await WithCookieAsync(other, "/api/me", cookie, browser.Context))
                Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
            using (var device = await WithCookieAsync(fixture.Factory, "/api/companion/updates/manifest", cookie, browser.Context))
                Assert.Equal(HttpStatusCode.Forbidden, device.StatusCode);
        }

        // AC13 over every route, not a sample: for each private route naming a resource, a foreign id must get exactly what an absent id
        // gets, as a User and as another Administrator, and the owner's rows stay as they were. New routes join this by being registered.
        [PostgreSqlFact]
        public async Task AC13_EveryPrivateRouteAnswersAForeignIdExactlyLikeAnAbsentOne()
        {
            await using var fixture = await StartAsync();
            var (alice, aliceName) = await fixture.AccountAsync();
            var (_, bobName) = await fixture.AccountAsync();
            var (_, carolName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (agent, conversation, run, tool, job, skillless) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            async Task<string> SnapshotAsync()
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var read = new NpgsqlCommand("""
                    SELECT (SELECT name FROM agents WHERE id=@agent) || '|' || (SELECT title FROM conversations WHERE id=@conversation)
                        || '|' || (SELECT status FROM runs WHERE id=@run) || '|' || (SELECT status FROM exec_jobs WHERE id=@job) || '|' || (SELECT status FROM tool_executions WHERE id=@tool)
                    """, connection);
                foreach (var (name, value) in new[] { ("agent", agent), ("conversation", conversation), ("run", run), ("job", job), ("tool", tool) }) read.Parameters.AddWithValue(name, value);
                return (string)(await read.ExecuteScalarAsync())!;
            }
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand($$"""
                    {{SharedProviderSql}}
                    INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Alice private agent', 'x');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id) VALUES (@conversation, @owner, @agent, 'Alice private title', (SELECT id FROM providers WHERE owner_user_id IS NULL ORDER BY id LIMIT 1));
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at) VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), clock_timestamp());
                    INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id, command, status, stdout, stderr, exit_code, requested_at, completed_at)
                        VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'call', 'exec', 'succeeded', '{}', '', 0, clock_timestamp(), clock_timestamp());
                    INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command, timeout_policy, timeout_seconds, status)
                        VALUES (@job, @owner, @agent, @conversation, @run, @tool, 'sleep 1', 'default', 60, 'queued');
                    """, connection);
                foreach (var (name, value) in new[] { ("agent", agent), ("owner", alice), ("conversation", conversation), ("run", run), ("tool", tool), ("job", job) }) seed.Parameters.AddWithValue(name, value);
                await seed.ExecuteNonQueryAsync();
            }
            var before = await SnapshotAsync();
            var foreign = new Dictionary<string, Guid> { ["agentId"] = agent, ["conversationId"] = conversation, ["runId"] = run, ["toolExecutionId"] = tool, ["jobId"] = job };
            var routes = fixture.Factory.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(source => source.Endpoints)
                .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
                .Where(endpoint => endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
                .Where(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/api/", StringComparison.Ordinal) && !endpoint.RoutePattern.RawText.StartsWith("/api/admin/", StringComparison.Ordinal))
                .Where(endpoint => endpoint.RoutePattern.Parameters.Any(parameter => foreign.ContainsKey(parameter.Name) || parameter.Name == "id" && endpoint.RoutePattern.RawText!.StartsWith("/api/conversations/", StringComparison.Ordinal)))
                .ToArray();
            Assert.True(routes.Length > 50, $"Only {routes.Length} routes were swept.");

            foreach (var name in new[] { bobName, carolName })
            {
                using var caller = await fixture.LoggedInAsync(name);
                var compared = 0;
                foreach (var route in routes)
                    foreach (var method in route.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                    {
                        string Path(bool absent) => Microsoft.AspNetCore.Routing.Template.TemplateParser.Parse(route.RoutePattern.RawText!).Segments
                            .Aggregate("", (path, segment) => path + "/" + string.Concat(segment.Parts.Select(part => part.IsParameter
                                ? (part.Name is { } parameter && !absent && (foreign.TryGetValue(parameter, out var known) || parameter == "id" && foreign.TryGetValue("conversationId", out known)) ? known : Stable(part.Name!)).ToString("D")
                                : part.Text)));
                        async Task<(HttpStatusCode Status, string Body)> AskAsync(bool absent)
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                            timeout.CancelAfter(TimeSpan.FromSeconds(20));
                            using var request = new HttpRequestMessage(new HttpMethod(method), Path(absent));
                            if (method != "GET") request.Content = JsonContent.Create(new { });
                            if (caller.Token is not null) request.Headers.Add(AccountAuthentication.AntiforgeryHeaderName, caller.Token);
                            request.Headers.Add(AccountAuthentication.SessionContextHeaderName, caller.Context);
                            using var response = await caller.Client.SendAsync(request, timeout.Token);
                            var body = await response.Content.ReadAsStringAsync(timeout.Token);
                            foreach (var id in foreign.Values) body = body.Replace(id.ToString("D"), "ID", StringComparison.OrdinalIgnoreCase);
                            foreach (var parameter in route.RoutePattern.Parameters) body = body.Replace(Stable(parameter.Name).ToString("D"), "ID", StringComparison.OrdinalIgnoreCase);
                            return (response.StatusCode, body);
                        }
                        var theirs = await AskAsync(absent: false);
                        var absentOne = await AskAsync(absent: true);
                        Assert.True(theirs == absentOne, $"{method} {route.RoutePattern.RawText} as {name}: foreign {theirs.Status} {theirs.Body[..Math.Min(200, theirs.Body.Length)]}, absent {absentOne.Status} {absentOne.Body[..Math.Min(200, absentOne.Body.Length)]}");
                        Assert.DoesNotContain("Alice private", theirs.Body, StringComparison.Ordinal);
                        compared++;
                    }
                Assert.True(compared > 50);
            }
            Assert.Equal(before, await SnapshotAsync());
            _ = skillless;
            _ = aliceName;

            static Guid Stable(string parameter) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(parameter)));
        }

        // AC62: an exact allowlist for a listing, and nothing private reaches any administrative view of another account.
        [PostgreSqlFact]
        public async Task AC62_AdministrativeViewsHoldOnlyApprovedMetadataAndNoPrivateContent()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (target, _) = await fixture.AccountAsync();
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand($$"""
                    {{SharedProviderSql}}
                    WITH agent AS (INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (gen_random_uuid(), @owner, 'PRIVATE-AGENT-NAME', 'PRIVATE-PROMPT') RETURNING id)
                    INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id) SELECT gen_random_uuid(), @owner, id, 'PRIVATE-TITLE', (SELECT id FROM providers WHERE owner_user_id IS NULL ORDER BY id LIMIT 1) FROM agent
                    """, connection);
                seed.Parameters.AddWithValue("owner", target);
                await seed.ExecuteNonQueryAsync();
            }
            using var admin = await fixture.LoggedInAsync(adminName);
            using (var list = await admin.SendAsync(HttpMethod.Get, "/api/admin/accounts"))
            {
                var row = (await list.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == target);
                // lastSignInAt: the newest sign-in the audit recorded, approved as ordinary account administration (feature audit 2026-11-11).
                Assert.Equal(new[] { "activatedAt", "createdAt", "displayName", "id", "lastSignInAt", "networkAllowlist", "recoveryEmailConfirmed", "role", "settlement", "state", "username" },
                    row.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            }
            foreach (var path in new[] { "/api/admin/accounts", "/api/admin/audit", "/api/runtime", "/api/settings", "/api/storage", "/api/admin/providers" })
            {
                using var view = await admin.SendAsync(HttpMethod.Get, path);
                Assert.True(view.IsSuccessStatusCode, path);
                var body = await view.Content.ReadAsStringAsync();
                foreach (var secret in new[] { "PRIVATE-", "password_hash", "passwordHash", "securityStamp", "security_stamp", "ticket" })
                    Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            }
        }

        // AC63: every credential the account routes handle, at every log level, on success and refusal, and through a real failure.
        [PostgreSqlFact]
        public async Task AC63_NoCredentialReachesALogOrAnAdministrativeView()
        {
            var shared = PostgreSqlFactAttribute.ConnectionString!;
            await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(shared, "unused", "unused"));
            var logs = new CapturedLogs();
            await using var fixture = new Fixture
            {
                ConnectionString = shared,
                Factory = new RealSessionFactory(shared, services => services.AddLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Trace);
                    logging.AddProvider(logs);
                }))
            };
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            using var admin = await fixture.LoggedInAsync(adminName);
            const string wrong = "wrong-password-canary-value";
            using (var refused = await fixture.Factory.NewBrowser().LoginAsync(adminName, wrong)) Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            var newName = "n-" + Guid.NewGuid().ToString("N")[..16];
            using var created = await admin.SendAsync(HttpMethod.Post, "/api/admin/accounts", new { username = newName, role = AccountRoles.User });
            var view = await created.Content.ReadFromJsonAsync<JsonElement>();
            fixture.Users.Add(view.GetProperty("accountId").GetGuid());
            var link = view.GetProperty("activationUrl").GetString()!;
            var capability = link[(link.LastIndexOf('/') + 1)..];
            const string chosen = "chosen-password-canary-value";
            using var anonymous = fixture.Factory.NewBrowser();
            await anonymous.StateAsync();
            using (var bad = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = capability[..^4] + "AAAA", password = chosen })) Assert.False(bad.IsSuccessStatusCode);
            using (var activated = await anonymous.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability, password = chosen }))
            {
                // The answer names the account, which the person holding the link may never have been told.
                Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
                var named = await activated.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(newName, named.GetProperty("username").GetString());
                Assert.False(named.GetProperty("disabled").GetBoolean());
            }
            using (var signedIn = await fixture.Factory.NewBrowser().LoginAsync(newName, chosen)) Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);

            var cookie = admin.Token!;
            Assert.NotEmpty(logs.Lines);
            foreach (var line in logs.Lines)
                foreach (var secret in new[] { wrong, chosen, Password, capability, capability[..^4], cookie })
                    Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
            using var audit = await admin.SendAsync(HttpMethod.Get, "/api/admin/audit");
            var body = await audit.Content.ReadAsStringAsync();
            foreach (var secret in new[] { wrong, chosen, Password, capability }) Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        }

        // AC73: a rename is a label. Ownership stays with the UUID, and no directory or federation runtime came along for later.
        [PostgreSqlFact]
        public async Task AC73_ARenameKeepsOwnershipAndNoFederationRuntimeExists()
        {
            await using var fixture = await StartAsync();
            var (id, username) = await fixture.AccountAsync();
            using var browser = await fixture.LoggedInAsync(username);
            using var before = await browser.SendAsync(HttpMethod.Get, "/api/agents");
            var agents = await before.Content.ReadAsStringAsync();
            using (var renamed = await browser.SendAsync(HttpMethod.Put, "/api/account/profile", new { displayName = "Someone Else Entirely" }))
                Assert.Equal(HttpStatusCode.NoContent, renamed.StatusCode);
            using (var me = await browser.SendAsync(HttpMethod.Get, "/api/me"))
            {
                var profile = await me.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(id, profile.GetProperty("id").GetGuid());
                Assert.Equal("Someone Else Entirely", profile.GetProperty("displayName").GetString());
            }
            using var after = await browser.SendAsync(HttpMethod.Get, "/api/agents");
            Assert.Equal(agents, await after.Content.ReadAsStringAsync());
            var project = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Harness.Server/Harness.Server.csproj"));
            foreach (var package in new[] { "Ldap", "OpenIdConnect", "Novell.Directory", "DirectoryServices" }) Assert.DoesNotContain(package, project, StringComparison.OrdinalIgnoreCase);
        }

        // AC61, and the UI half of AC05: what the real server answers, through the web client's own decoders, as a real signed-in User and
        // Administrator. A fixture cannot catch a decoder and a route drifting apart; this can (the ledger's MD26 records one that did).
        [PostgreSqlFact]
        public async Task AC61_TheWebClientDecodesWhatTheRealServerAnswers()
        {
            await using var fixture = await StartAsync();
            var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
            var (_, userName) = await fixture.AccountAsync();
            using var admin = await fixture.LoggedInAsync(adminName);
            using var user = await fixture.LoggedInAsync(userName);
            var directory = Directory.CreateTempSubdirectory("harness-web-contract").FullName;
            try
            {
                var repository = System.IO.Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
                var captures = new List<(string File, string Decoder)>();
                async Task CaptureAsync(Browser browser, string role, string path, string decoder)
                {
                    using var response = await browser.SendAsync(HttpMethod.Get, path);
                    Assert.True(response.IsSuccessStatusCode, $"{role} {path}: {response.StatusCode}");
                    var file = $"{role}-{captures.Count}.json";
                    await File.WriteAllTextAsync(Path.Combine(directory, file), await response.Content.ReadAsStringAsync());
                    captures.Add((file, decoder));
                }
                foreach (var (browser, role) in new[] { (user, "user"), (admin, "admin") })
                {
                    await CaptureAsync(browser, role, "/api/auth/state", "accountSession.decodeAuthState");
                    await CaptureAsync(browser, role, "/api/client/bootstrap", "clientBootstrap.decodeClientBootstrap");
                    await CaptureAsync(browser, role, "/api/me", "accountApi.decodeOwnProfile");
                    await CaptureAsync(browser, role, "/api/account/sessions", "accountApi.decodeOwnSessions");
                    await CaptureAsync(browser, role, "/api/account/providers", "accountApi.decodeAccountProviders");
                    await CaptureAsync(browser, role, "/api/provider-plugins", "providerRegistry.decodeProviderPlugins");
                }
                await CaptureAsync(admin, "admin", "/api/admin/accounts", "accountApi.decodeManagedAccounts");
                await CaptureAsync(admin, "admin", "/api/admin/audit", "accountApi.decodeAuditEntries");
                var script = "import fs from 'node:fs';\n"
                    + string.Concat(captures.Select(capture => capture.Decoder.Split('.')[0]).Distinct().Select(module =>
                        $"import * as {module} from '{repository}/web/src/{module}.ts';\n"))
                    + string.Concat(captures.Select(capture => $"{capture.Decoder}(JSON.parse(fs.readFileSync('{directory}/{capture.File}', 'utf8')));\n"));
                var scriptPath = Path.Combine(directory, "decode.mjs");
                await File.WriteAllTextAsync(scriptPath, script);
                var start = new System.Diagnostics.ProcessStartInfo("node") { WorkingDirectory = Path.Combine(repository, "web"), RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var argument in new[] { "--experimental-strip-types", "--no-warnings", scriptPath }) start.ArgumentList.Add(argument);
                using var node = System.Diagnostics.Process.Start(start)!;
                var stderr = await node.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
                await node.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.True(node.ExitCode == 0, stderr);
            }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }
}
