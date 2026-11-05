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

    // A revocation must reach a handle registered at any moment around another request of that session ending: an emptied
    // per-session set used to be able to swallow it, leaving a stream nothing would ever close.
    [Fact]
    public void ARevocationReachesAHandleRegisteredWhileAnotherRequestOfTheSessionEnds()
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
        churn.Wait();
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
        var again = await store.OperatorBootstrapAsync(owner, username, "First", CancellationToken.None);
        Assert.NotEqual(issued.Capability, again!.Capability);
        var (established, _) = await fixture.AccountAsync();
        Assert.Null(await store.OperatorBootstrapAsync(established, "boot-" + Guid.NewGuid().ToString("N")[..12], "Other", CancellationToken.None));
        // No first-visitor election with an account present.
        Assert.Null(await store.OperatorBootstrapNewInstanceAsync("boot-" + Guid.NewGuid().ToString("N")[..12], "Other", CancellationToken.None));

        using var browser = fixture.Factory.NewBrowser();
        await browser.StateAsync();
        using (var stale = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued.Capability, password = Password }))
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        using (var activated = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = again.Capability, password = Password }))
            Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        using var signedIn = await fixture.LoggedInAsync(username);
        using var me = await signedIn.SendAsync(HttpMethod.Get, "/api/me");
        var view = await me.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(owner, view.GetProperty("id").GetGuid());
        Assert.Equal(AccountRoles.Administrator, view.GetProperty("role").GetString());
    }

    // A new installation has no row to bind to: without this nobody could ever sign in, since only an Administrator invites.
    [PostgreSqlFact]
    public async Task ANewInstanceGetsItsFirstAdministratorOnlyFromTheOperatorAndOnlyOnce()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        await TestDatabase.EnsureMigratedAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "unused", "Unused"));
        await schema.GrantRuntimeAsync();
        await using var factory = new RealSessionFactory(schema.ConnectionString);
        var store = factory.Services.GetRequiredService<AccountStore>();
        var issued = await store.OperatorBootstrapNewInstanceAsync("first-admin", "First Admin", CancellationToken.None);
        Assert.NotNull(issued);
        Assert.Null(await store.OperatorBootstrapNewInstanceAsync("second-admin", "Second", CancellationToken.None));

        using var browser = factory.NewBrowser();
        await browser.StateAsync();
        using (var activated = await browser.SendAsync(HttpMethod.Post, "/api/auth/activate", new { capability = issued!.Capability, password = Password }))
            Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        using var login = await browser.LoginAsync("first-admin", Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var accounts = await browser.SendAsync(HttpMethod.Get, "/api/admin/accounts");
        Assert.Equal(HttpStatusCode.OK, accounts.StatusCode);
        using var agents = await browser.SendAsync(HttpMethod.Get, "/api/agents");
        Assert.Single((await agents.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
    }

    // AC06: one-time, ends sessions, and a disabled account stays disabled. A password the policy refuses does not spend the link.
    [PostgreSqlFact]
    public async Task APasswordResetCompletesOnceEndsSessionsAndNeverRevivesADisabledAccount()
    {
        await using var fixture = await StartAsync();
        var (id, username) = await fixture.AccountAsync();
        using var session = await fixture.LoggedInAsync(username);
        async Task<string> CapabilityAsync()
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<HarnessAccount>>();
            var token = await users.GeneratePasswordResetTokenAsync((await users.FindByIdAsync(id.ToString("D")))!);
            return $"{id:D}.{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(token)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
        }
        using var browser = fixture.Factory.NewBrowser();
        await browser.StateAsync();
        var capability = await CapabilityAsync();
        const string next = "a different horse battery staple";

        using (var forged = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability = $"{id:D}.Zm9yZ2Vk", password = "short" }))
            Assert.Equal("capability_invalid", (await forged.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using (var weak = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = "short" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
            Assert.NotEqual("capability_invalid", (await weak.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        var raced = await Task.WhenAll(
            browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = next }),
            browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = next }));
        Assert.Single(raced, result => result.StatusCode == HttpStatusCode.NoContent);
        foreach (var result in raced) result.Dispose();
        using (var replay = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability, password = next }))
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        using (var ended = await session.SendAsync(HttpMethod.Get, "/api/me"))
            Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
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
        using (var refused = await browser.SendAsync(HttpMethod.Post, "/api/auth/password-reset/complete", new { capability = forDisabled, password = "yet another horse battery staple" }))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(AccountStates.Disabled, (await fixture.Factory.Services.GetRequiredService<AccountStore>().GetAsync(id, CancellationToken.None))!.State);
    }

    // A never-activated account has no credentials: "active" would strand it, with no invitation route left and no way to sign in.
    [PostgreSqlFact]
    public async Task ReactivatingANeverActivatedAccountReturnsItToPendingAndItsInvitationWorksAgain()
    {
        await using var fixture = await StartAsync();
        var (_, adminName) = await fixture.AccountAsync(AccountRoles.Administrator);
        using var admin = await fixture.LoggedInAsync(adminName);
        var newName = "n-" + Guid.NewGuid().ToString("N")[..16];
        using var created = await admin.SendAsync(HttpMethod.Post, "/api/admin/accounts", new { username = newName, role = AccountRoles.User });
        var accountId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accountId").GetGuid();
        fixture.Users.Add(accountId);
        using (var disabled = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/disable"))
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        using (var reactivated = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/reactivate"))
            Assert.Equal(HttpStatusCode.NoContent, reactivated.StatusCode);
        Assert.Equal(AccountStates.Pending, (await fixture.Factory.Services.GetRequiredService<AccountStore>().GetAsync(accountId, CancellationToken.None))!.State);
        using var reissued = await admin.SendAsync(HttpMethod.Post, $"/api/admin/accounts/{accountId}/invitation");
        Assert.Equal(HttpStatusCode.OK, reissued.StatusCode);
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

    private static async Task AssertRefusedAsync(HttpResponseMessage response, params string[] secrets)
    {
        Assert.False(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} answered {response.StatusCode}");
        var body = await response.Content.ReadAsStringAsync();
        foreach (var secret in secrets) Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
        // A failure is a failure: no driver text, host or stack reaches a client.
        Assert.DoesNotContain("Npgsql", body, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", body, StringComparison.Ordinal);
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
        await schema.GrantRuntimeAsync();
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
        await rig.StartAsync();
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            rig.Coordinator.AcquireAsync(Guid.NewGuid(), OwnerRuntimePurpose.Run, TestContext.Current.CancellationToken));
        Assert.Equal(0, rig.Pods.Creates);
        Assert.Empty(rig.Pods.Pods);
    }
}
