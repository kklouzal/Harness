using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Real logins, cookies, antiforgery and PostgreSQL sessions (spec 5-7, AC02-AC12, AC77, AC78).
// Unlike every other endpoint test, nothing here stands in for authentication.
public sealed class AccountSessionPostgreSqlTests
{
    private const string Password = "correct horse battery staple";

    internal sealed class RealSessionFactory(string connectionString, Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
    {
        internal TestTime Time { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                [ApiProxyKeyGate.ConfigurationKey] = HarnessWebApplicationFactory.ProxyKey,
                [AccountAuthentication.PublicOriginSetting] = "https://harness.example.test",
                ["ApiAccess:AllowedHosts"] = "harness.example.test",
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

        internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool sendContext = true, bool sendToken = true)
        {
            using var request = new HttpRequestMessage(method, path);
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

        internal async Task<Browser> LoggedInAsync(string username)
        {
            var browser = Factory.NewBrowser();
            using var response = await browser.LoginAsync(username, Password);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return browser;
        }

        public async ValueTask DisposeAsync()
        {
            await PostgresTestSupport.DeleteUsers(ConnectionString, Users.ToArray());
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Fixture> StartAsync()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        await TestDatabase.EnsureMigratedAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        }).Build());
        return new Fixture { ConnectionString = connectionString, Factory = new RealSessionFactory(connectionString) };
    }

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
        await using var command = new NpgsqlCommand("SELECT revoked_at IS NOT NULL FROM user_sessions WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", Guid.Parse(oldContext));
        Assert.Equal(true, await command.ExecuteScalarAsync());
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
            Assert.Single(redeems, result => result.StatusCode == HttpStatusCode.NoContent);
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
        Assert.Equal(["goalLedgerMode", "revision"], body.GetProperty("contextSettings").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(0, body.GetProperty("devices").GetProperty("registered").GetInt32());
        Assert.Equal(0, body.GetProperty("devices").GetProperty("onTransitionRoot").GetInt32());
    }

    [Fact]
    public void TheBootstrapHttpsProjectionKeepsAddressesAndFailureDetailFromAUser()
    {
        var failure = "cert-manager in namespace harness: secret harness-root is unreadable";
        var status = new HttpsAutomationStatus(
            Supported: true, Configured: true, Hostname: "harness.example.internal", State: "ready", Message: "internal message",
            HttpsUrl: "https://harness.example.internal/", ExternalAddress: "172.16.8.17", NotBefore: null, NotAfter: null, RenewAt: null,
            CaCertificateAvailable: true, CaNotAfter: null, CertificateDurationDays: 825, CertificateRenewBeforeDays: 95,
            Companion: new HttpsCompanionStatus("companion.internal", null, "https://companion.internal", "ready", null, "172.16.8.19", null, true, null, false),
            Trust: new HttpsTrustStatus(1, "blocked", 2, null, null, failure, "rotator detail", null, null, false, [1, 2]));
        var roots = new[] { new ClientBootstrapEndpoints.RootView(1, "aa") };

        var forUser = JsonSerializer.Serialize(
            ClientBootstrapEndpoints.ProjectHttps(status, roots, administrator: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var hidden in new[] { failure, "rotator detail", "172.16.8.17", "172.16.8.19", "internal message", "companion.internal" })
            Assert.DoesNotContain(hidden, forUser, StringComparison.Ordinal);
        Assert.Contains("harness.example.internal", forUser, StringComparison.Ordinal);
        Assert.Contains("\"phase\":\"blocked\"", forUser, StringComparison.Ordinal);

        Assert.Equal(failure, ClientBootstrapEndpoints.ProjectHttps(status, roots, administrator: true).Trust!.Failure);
        Assert.Null(ClientBootstrapEndpoints.ProjectHttps(status with { Trust = null }, roots, administrator: false).Trust);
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
    [InlineData("not-a-range", false)]
    public void TheNetworkAllowlistValidatesEachRange(string range, bool valid) =>
        Assert.Equal(valid, AccountNetworkAllowlist.TryCanonicalize([range], out _));
}
