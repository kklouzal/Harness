using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// OAuth sign-in through the real application (docs/mcp.md#oauth): durable single-use flows, the
// browser callback, the paste-the-address fallback, expiry, state and issuer refusals, sign-out,
// write-only pre-registered clients, step-up, and responses checked against the wire contract.
[Collection(InstanceScope.Name)]
public sealed class McpOAuthPostgreSqlTests
{
    private const string Redirect = "https://harness.test/api/mcp/oauth/callback";

    private static DatabaseApplicationFactory Factory(string connectionString, CurrentUser owner, string? root = null) =>
        ApiFactory(connectionString, owner, root, services =>
        {
            services.RemoveAll<McpOAuthSettings>();
            services.AddSingleton(new McpOAuthSettings(Configuration((McpOAuthSettings.RedirectUriSetting, Redirect))));
        });

    private static async Task<(CurrentUser Owner, string ConnectionString)> OwnerAsync(string name)
    {
        var connectionString = InstanceScope.ConnectionString!;
        return (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString,
            $"mcp-oauth-{name}-{Guid.NewGuid():N}", "MCP OAuth")), connectionString);
    }

    private sealed class Protected : IAsyncDisposable
    {
        internal required McpReferenceServer Server { get; init; }
        internal required McpOAuthAuthorizationServer Authorization { get; init; }

        internal static async Task<Protected> StartAsync(IReadOnlyDictionary<string, string>? scopes = null, bool prompts = false)
        {
            var authorization = await McpOAuthAuthorizationServer.StartAsync();
            McpReferenceServer? server = null;
            server = await McpReferenceServer.StartAsync(McpEra.July2026, prompts: prompts,
                configure: app => authorization.Protect(app, () => server!.Url, scopes));
            server.Tools = [McpReferenceServer.Tool("read"), McpReferenceServer.Tool("write")];
            return new() { Server = server, Authorization = authorization };
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Authorization.DisposeAsync();
        }
    }

    private static async Task<(Guid Id, JsonElement Server)> CreateAsync(HttpClient client, Uri url, object? credential = null)
    {
        var created = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
        {
            name = "docs",
            url = url.AbsoluteUri,
            authKind = "oauth",
            allowPrivateNetwork = true,
            connectTimeoutSeconds = 10,
            credential
        }), HttpStatusCode.Created);
        McpWireContract.Server(created);
        return (created.GetProperty("id").GetGuid(), created);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, Guid id)
    {
        var server = await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
        McpWireContract.Server(server);
        return server;
    }

    private static async Task<Uri> StartAsync(HttpClient client, Guid id)
    {
        var revision = (await GetAsync(client, id)).GetProperty("revision").GetInt64();
        var started = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/start", new { expectedRevision = revision }),
            HttpStatusCode.OK);
        McpWireContract.SignInStart(started, id);
        return new Uri(started.GetProperty("authorizationUrl").GetString()!);
    }

    private static async Task<HttpResponseMessage> CallbackAsync(HttpClient client, Uri location)
    {
        Assert.StartsWith(Redirect + "?", location.AbsoluteUri, StringComparison.Ordinal);
        return await client.GetAsync("/api/mcp/oauth/callback" + location.Query);
    }

    [PostgreSqlFact]
    public async Task SignInThroughTheCallbackConnectsAndSignOutRemovesTheTokens()
    {
        var (owner, connectionString) = await OwnerAsync("callback");
        await using var fixture = await Protected.StartAsync();
        try
        {
            await using var factory = Factory(connectionString, owner);
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;
            var (id, created) = await CreateAsync(client, fixture.Server.Url);
            Assert.Equal("sign_in_required", created.GetProperty("status").GetString());
            var oauth = created.GetProperty("oauth");
            Assert.Equal((false, Redirect), (oauth.GetProperty("signedIn").GetBoolean(), oauth.GetProperty("redirectUri").GetString()));

            // Without tokens the server is not contacted.
            var tested = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }), HttpStatusCode.OK);
            McpWireContract.ConnectionResult(tested, id);
            Assert.Equal("sign_in_required", tested.GetProperty("server").GetProperty("status").GetString());
            Assert.Empty(fixture.Server.Methods);
            Assert.Equal(0, fixture.Authorization.MetadataRequests);

            var authorizationUrl = await StartAsync(client, id);
            Assert.StartsWith(fixture.Authorization.Issuer + "/authorize?", authorizationUrl.AbsoluteUri, StringComparison.Ordinal);
            var waiting = await GetAsync(client, id);
            Assert.Equal(JsonValueKind.Object, waiting.GetProperty("oauth").GetProperty("pendingFlow").ValueKind);
            var state = McpOAuthAuthorizationServer.Query(authorizationUrl)["state"]!;

            var location = await McpOAuthAuthorizationServer.BrowseAsync(authorizationUrl, token);
            using (var page = await CallbackAsync(client, location))
            {
                var html = await page.Content.ReadAsStringAsync(token);
                Assert.True(page.StatusCode == HttpStatusCode.OK, html);
                Assert.Contains("Signed in", html, StringComparison.Ordinal);
                Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
                Assert.StartsWith("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
                Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
            }
            var signedIn = await GetAsync(client, id);
            Assert.Equal("connected", signedIn.GetProperty("status").GetString());
            oauth = signedIn.GetProperty("oauth");
            Assert.True(oauth.GetProperty("signedIn").GetBoolean());
            Assert.Equal((fixture.Authorization.Issuer, "mcp:read"), (oauth.GetProperty("issuer").GetString(), oauth.GetProperty("scope").GetString()));
            Assert.Equal(JsonValueKind.Null, oauth.GetProperty("pendingFlow").ValueKind);
            Assert.False(signedIn.GetProperty("credential").GetProperty("configured").GetBoolean());
            Assert.Equal(["read", "write"], McpWireContract.ToolList(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/tools"),
                HttpStatusCode.OK)).Select(tool => tool.GetProperty("name").GetString()));

            // The flow is stored by the state's hash and used once; tokens only as ciphertext.
            var access = fixture.Authorization.TokenRequests.Count;
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using (var flows = new NpgsqlCommand(
                    "SELECT state_sha256, consumed_at IS NOT NULL FROM mcp_oauth_flows WHERE server_id=@id", connection))
                {
                    flows.Parameters.AddWithValue("id", id);
                    await using var reader = await flows.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state))), reader.GetString(0));
                    Assert.True(reader.GetBoolean(1));
                }
                await using var credential = new NpgsqlCommand(
                    "SELECT ciphertext, has_token, oauth_client FROM mcp_credentials WHERE server_id=@id AND kind='oauth'", connection);
                credential.Parameters.AddWithValue("id", id);
                await using var row = await credential.ExecuteReaderAsync(token);
                Assert.True(await row.ReadAsync(token));
                var ciphertext = (byte[])row[0];
                Assert.Equal(-1, ciphertext.AsSpan().IndexOf("at-"u8));
                Assert.Equal(-1, ciphertext.AsSpan().IndexOf("rt-"u8));
                Assert.Equal((true, false), (row.GetBoolean(1), row.GetBoolean(2)));
            }
            using (var replay = await CallbackAsync(client, location))
            {
                Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
                Assert.Contains("already used", await replay.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
            }
            Assert.Equal(access, fixture.Authorization.TokenRequests.Count);

            // Sign-out deletes the tokens; the server needs a sign-in again and is not contacted.
            var revision = signedIn.GetProperty("revision").GetInt64();
            var signedOut = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/sign-out", new { expectedRevision = revision }),
                HttpStatusCode.OK);
            McpWireContract.Server(signedOut.GetProperty("server"));
            Assert.Equal("sign_in_required", signedOut.GetProperty("server").GetProperty("status").GetString());
            Assert.False(signedOut.GetProperty("server").GetProperty("oauth").GetProperty("signedIn").GetBoolean());
            var methods = fixture.Server.Methods.Count;
            Assert.Equal("sign_in_required", (await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test",
                new { expectedRevision = revision }), HttpStatusCode.OK)).GetProperty("server").GetProperty("status").GetString());
            Assert.Equal(methods, fixture.Server.Methods.Count);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    // Flows once also recorded the selected issuer, the resource and the callback, which nothing read
    // (the SDK checks iss and sends both itself). Upgrading a table that has them, with a flow in
    // flight, drops the columns, keeps the row and its single use, and sign-in still completes.
    [PostgreSqlFact]
    public async Task UpgradingDropsTheUnreadFlowColumnsKeepsExistingFlowsAndSignInStillCompletes()
    {
        var baseConnection = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"mcp_oauth_flows_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(baseConnection))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection);
            await create.ExecuteNonQueryAsync();
        }
        Exception? primary = null;
        try
        {
            var token = TestContext.Current.CancellationToken;
            var scoped = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = $"{schema},public" }.ConnectionString;
            var configuration = PostgresTestSupport.Configuration(scoped, $"mcp-oauth-upgrade-{Guid.NewGuid():N}", "MCP OAuth");
            var owner = await TestDatabase.InitializeAsync(configuration);
            const string legacyState = "legacy-state";
            var (legacyServer, legacyFlow) = (Guid.NewGuid(), Guid.NewGuid());
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync(token);
            await using (var legacy = new NpgsqlCommand("""
                ALTER TABLE mcp_oauth_flows
                    ADD COLUMN IF NOT EXISTS expected_issuer text CHECK (expected_issuer IS NULL OR char_length(expected_issuer) BETWEEN 1 AND 2048),
                    ADD COLUMN IF NOT EXISTS resource text CHECK (resource IS NULL OR char_length(resource) BETWEEN 1 AND 2048),
                    ADD COLUMN IF NOT EXISTS redirect_uri text NOT NULL CHECK (char_length(redirect_uri) BETWEEN 8 AND 2048);
                INSERT INTO mcp_servers(id, created_by_user_id, name, url, auth_kind) VALUES (@server, @owner, 'legacy', 'https://legacy.test/mcp', 'oauth');
                INSERT INTO mcp_oauth_flows(id, initiated_by_user_id, initiating_session_id, server_id, configuration_revision, credential_generation,
                        state_sha256, expected_issuer, resource, redirect_uri, created_at, expires_at)
                    VALUES (@flow, @owner, @session, @server, 1, 1, @state, 'https://as.legacy.test', 'https://legacy.test/mcp', @redirect,
                        clock_timestamp(), clock_timestamp() + interval '5 minutes');
                """, connection))
            {
                legacy.Parameters.AddWithValue("server", legacyServer);
                legacy.Parameters.AddWithValue("owner", owner.Id);
                legacy.Parameters.AddWithValue("session", TestAuthenticationHandler.SessionContext);
                legacy.Parameters.AddWithValue("flow", legacyFlow);
                legacy.Parameters.AddWithValue("state", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(legacyState))));
                legacy.Parameters.AddWithValue("redirect", Redirect);
                await legacy.ExecuteNonQueryAsync(token);
            }

            await TestDatabase.InitializeAsync(configuration);
            await TestDatabase.InitializeAsync(configuration);
            await using (var columns = new NpgsqlCommand("""
                SELECT array_agg(column_name::text ORDER BY ordinal_position) FROM information_schema.columns
                WHERE table_schema=@schema AND table_name='mcp_oauth_flows'
                """, connection))
            {
                columns.Parameters.AddWithValue("schema", schema);
                Assert.Equal(["id", "initiated_by_user_id", "initiating_session_id", "server_id", "configuration_revision", "credential_generation",
                    "state_sha256", "created_at", "expires_at", "consumed_at"],
                    (string[])(await columns.ExecuteScalarAsync(token))!);
            }
            await using (var kept = new NpgsqlCommand("SELECT count(*) FROM mcp_oauth_flows WHERE id=@flow AND consumed_at IS NULL", connection))
            {
                kept.Parameters.AddWithValue("flow", legacyFlow);
                Assert.Equal(1L, await kept.ExecuteScalarAsync(token));
            }

            await using var factory = Factory(scoped, owner);
            using var client = factory.CreateClient();
            // The flow in flight lost its PKCE verifier with the old process: its response is used
            // once and refused as no longer active, then as already used.
            var legacyComplete = $"/api/mcp/servers/{legacyServer}/oauth/complete";
            var stale = await JsonAsync(await client.PostAsJsonAsync(legacyComplete, new { code = "c", state = legacyState }), HttpStatusCode.Conflict);
            McpWireContract.Conflict(stale);
            Assert.Contains("no longer active", stale.GetProperty("error").GetString(), StringComparison.Ordinal);
            var replay = await JsonAsync(await client.PostAsJsonAsync(legacyComplete, new { code = "c", state = legacyState }), HttpStatusCode.Conflict);
            Assert.Contains("already used", replay.GetProperty("error").GetString(), StringComparison.Ordinal);

            await using var fixture = await Protected.StartAsync();
            var (id, _) = await CreateAsync(client, fixture.Server.Url);
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token)))
                Assert.True(page.StatusCode == HttpStatusCode.OK, await page.Content.ReadAsStringAsync(token));
            Assert.Equal("connected", (await GetAsync(client, id)).GetProperty("status").GetString());
            await using var consumed = new NpgsqlCommand("SELECT count(*) FROM mcp_oauth_flows WHERE server_id=@id AND consumed_at IS NOT NULL", connection);
            consumed.Parameters.AddWithValue("id", id);
            Assert.Equal(1L, await consumed.ExecuteScalarAsync(token));
        }
        catch (Exception exception)
        {
            primary = exception;
            throw;
        }
        finally
        {
            try
            {
                await using var connection = new NpgsqlConnection(baseConnection);
                await connection.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
            }
            catch (Exception cleanup) when (primary is not null)
            {
                throw new AggregateException(primary, cleanup);
            }
        }
    }

    [PostgreSqlFact]
    public async Task ThePastedAddressCompletesASignInOnceAndStaleOrForgedResponsesAreRefused()
    {
        var (owner, connectionString) = await OwnerAsync("paste");
        await using var fixture = await Protected.StartAsync();
        try
        {
            await using var factory = Factory(connectionString, owner);
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;
            var (id, _) = await CreateAsync(client, fixture.Server.Url);
            var complete = $"/api/mcp/servers/{id}/oauth/complete";

            var location = await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token);
            var completed = await JsonAsync(await client.PostAsJsonAsync(complete, new { callbackUrl = location.AbsoluteUri }), HttpStatusCode.OK);
            McpWireContract.Server(completed.GetProperty("server"));
            Assert.Equal("connected", completed.GetProperty("server").GetProperty("status").GetString());
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync(complete, new { callbackUrl = location.AbsoluteUri }),
                HttpStatusCode.Conflict));
            McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync(complete, new { callbackUrl = "not an address" }),
                HttpStatusCode.BadRequest), "callbackUrl");
            McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync(complete, new { code = "c" }), HttpStatusCode.BadRequest), "state");
            McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync(complete, new { callbackUrl = location.AbsoluteUri, code = "c" }),
                HttpStatusCode.BadRequest), "callbackUrl");
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync(complete, new { code = "c", state = "forged" }),
                HttpStatusCode.Conflict));

            // A response pasted into another server's route is refused there and is still usable where it was started.
            var other = (await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "other",
                url = fixture.Server.Url.AbsoluteUri,
                authKind = "oauth",
                allowPrivateNetwork = true,
                connectTimeoutSeconds = 10
            }), HttpStatusCode.Created)).GetProperty("id").GetGuid();
            var misplaced = await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token);
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{other}/oauth/complete",
                new { callbackUrl = misplaced.AbsoluteUri }), HttpStatusCode.Conflict));
            Assert.Equal("connected", (await JsonAsync(await client.PostAsJsonAsync(complete, new { callbackUrl = misplaced.AbsoluteUri }),
                HttpStatusCode.OK)).GetProperty("server").GetProperty("status").GetString());

            // An expired flow is refused even with a genuine response.
            var expiring = await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var age = new NpgsqlCommand("""
                    UPDATE mcp_oauth_flows SET created_at=clock_timestamp() - interval '15 minutes',
                        expires_at=clock_timestamp() - interval '6 minutes'
                    WHERE server_id=@id AND consumed_at IS NULL
                    """, connection);
                age.Parameters.AddWithValue("id", id);
                Assert.Equal(1, await age.ExecuteNonQueryAsync(token));
            }
            var expired = await JsonAsync(await client.PostAsJsonAsync(complete, new { callbackUrl = expiring.AbsoluteUri }), HttpStatusCode.Conflict);
            Assert.Contains("expired", expired.GetProperty("error").GetString(), StringComparison.Ordinal);

            // A response naming another issuer (mix-up) is refused before the code is redeemed.
            var exchanges = fixture.Authorization.CodeExchanges;
            fixture.Authorization.IssOverride = "http://attacker.test";
            var mixedUp = await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token);
            using (var page = await CallbackAsync(client, mixedUp))
            {
                Assert.Equal(HttpStatusCode.BadGateway, page.StatusCode);
                Assert.Contains("issuer", await page.Content.ReadAsStringAsync(token), StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(exchanges, fixture.Authorization.CodeExchanges);
            fixture.Authorization.IssOverride = null;

            // The owner refusing at the authorization server ends the sign-in.
            fixture.Authorization.DenyAuthorization = true;
            var denied = await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token);
            using (var page = await CallbackAsync(client, denied))
            {
                Assert.Equal(HttpStatusCode.Conflict, page.StatusCode);
                Assert.Contains("access_denied", await page.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
            }
            Assert.Equal(exchanges, fixture.Authorization.CodeExchanges);
            // The earlier sign-in's tokens are unaffected by the failed attempts.
            Assert.True((await GetAsync(client, id)).GetProperty("oauth").GetProperty("signedIn").GetBoolean());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task APreRegisteredClientIsWriteOnlyAndReplacingItSignsOut()
    {
        var (owner, connectionString) = await OwnerAsync("client");
        await using var fixture = await Protected.StartAsync();
        try
        {
            await using var factory = Factory(connectionString, owner);
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;
            const string secret = "owner-secret-31f7";
            fixture.Authorization.AddClient("owner-client", secret, Redirect);
            using var createdResponse = await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "docs",
                url = fixture.Server.Url.AbsoluteUri,
                authKind = "oauth",
                allowPrivateNetwork = true,
                credential = new { action = "replace", clientId = "owner-client", clientSecret = secret }
            });
            var createdText = await createdResponse.Content.ReadAsStringAsync(token);
            Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
            Assert.DoesNotContain(secret, createdText, StringComparison.Ordinal);
            Assert.DoesNotContain("owner-client", createdText, StringComparison.Ordinal);
            var created = JsonDocument.Parse(createdText).RootElement;
            McpWireContract.Server(created);
            Assert.True(created.GetProperty("credential").GetProperty("configured").GetBoolean());
            var id = created.GetProperty("id").GetGuid();

            var authorizationUrl = await StartAsync(client, id);
            Assert.Equal("owner-client", McpOAuthAuthorizationServer.Query(authorizationUrl)["client_id"]);
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(authorizationUrl, token)))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Empty(fixture.Authorization.Registrations);
            Assert.Equal(secret, fixture.Authorization.TokenRequests.Single()["client_secret"]);
            var signedIn = await GetAsync(client, id);
            Assert.True(signedIn.GetProperty("oauth").GetProperty("signedIn").GetBoolean());

            foreach (var (credential, field) in new (object Credential, string Field)[]
            {
                (new { action = "replace", token = "abc" }, "credential.token"),
                (new { action = "replace", clientId = "has space" }, "credential.clientId"),
                (new { action = "replace", clientId = "ok", clientSecret = "" }, "credential.clientSecret"),
                (new { action = "keep", clientId = "ok" }, "credential.action")
            })
                McpWireContract.BadRequest(await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}",
                    new { expectedRevision = 1, credential }), HttpStatusCode.BadRequest), field);
            McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "other",
                url = "https://mcp.example/",
                authKind = "bearer",
                credential = new { action = "replace", token = "abcdef", clientId = "x" }
            }), HttpStatusCode.BadRequest), "credential.clientId");

            // A new client signs out: tokens issued to the old one are deleted.
            var replaced = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = 1,
                credential = new { action = "replace", clientId = "public-client" }
            }), HttpStatusCode.OK);
            McpWireContract.Server(replaced);
            Assert.Equal((true, false), (replaced.GetProperty("credential").GetProperty("configured").GetBoolean(),
                replaced.GetProperty("oauth").GetProperty("signedIn").GetBoolean()));
            Assert.Equal("sign_in_required", replaced.GetProperty("status").GetString());

            // Switching to another kind deletes the OAuth credential.
            var none = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = 2,
                authKind = "none",
                credential = new { action = "remove" }
            }), HttpStatusCode.OK);
            McpWireContract.Server(none);
            Assert.Equal(JsonValueKind.Null, none.GetProperty("oauth").ValueKind);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM mcp_credentials WHERE server_id=@id", connection);
            count.Parameters.AddWithValue("id", id);
            Assert.Equal(0L, await count.ExecuteScalarAsync(token));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task AStepUpRefusalAsksForASignInThatGrantsTheAddedScope()
    {
        var (owner, connectionString) = await OwnerAsync("stepup");
        await using var fixture = await Protected.StartAsync(new Dictionary<string, string> { ["write"] = "mcp:write" });
        try
        {
            await using var factory = Factory(connectionString, owner);
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;
            var (id, _) = await CreateAsync(client, fixture.Server.Url);
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token)))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);

            var store = factory.Services.GetRequiredService<McpStore>();
            var connections = factory.Services.GetRequiredService<McpConnectionManager>();
            var config = (await store.GetConfigAsync(id, token))!;
            var arguments = JsonSerializer.SerializeToElement(new { text = "x" });
            Assert.False((await connections.CallAsync(config, owner.Id, "read", arguments, null, null, token)).IsError);
            var refused = await Assert.ThrowsAsync<McpCallRefusedException>(() => connections.CallAsync(config, owner.Id, "write", arguments, null, null, token));
            Assert.Equal("needs_auth", refused.Code);
            var needs = await GetAsync(client, id);
            Assert.Equal("sign_in_required", needs.GetProperty("status").GetString());
            Assert.Contains("mcp:write", needs.GetProperty("oauth").GetProperty("stepUpScope").GetString()!.Split(' '));
            Assert.True(needs.GetProperty("oauth").GetProperty("signedIn").GetBoolean());
            // Other tools keep working on the same sign-in.
            Assert.False((await connections.CallAsync(config, owner.Id, "read", arguments, null, null, token)).IsError);
            // A repeated refusal (the SDK steps up once per connection) is still a refusal: the tool did not run.
            Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpCallRefusedException>(() =>
                connections.CallAsync(config, owner.Id, "write", arguments, null, null, token))).Code);
            Assert.False((await connections.CallAsync(config, owner.Id, "read", arguments, null, null, token)).IsError);

            var authorizationUrl = await StartAsync(client, id);
            Assert.Contains("mcp:write", McpOAuthAuthorizationServer.Query(authorizationUrl)["scope"]!.Split(' '));
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(authorizationUrl, token)))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var granted = await GetAsync(client, id);
            Assert.Equal("connected", granted.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, granted.GetProperty("oauth").GetProperty("stepUpScope").ValueKind);
            // The sign-in started a new credential generation: the configuration read before it is refused, nothing sent.
            Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<McpException>(() =>
                connections.CallAsync(config, owner.Id, "write", arguments, null, null, token))).Code);
            config = (await store.GetConfigAsync(id, token))!;
            Assert.False((await connections.CallAsync(config, owner.Id, "write", arguments, null, null, token)).IsError);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task AStepUpRefusalOfAPromptRequestIsASignInRefusalAndOtherRequestsKeepWorking()
    {
        var (owner, connectionString) = await OwnerAsync("stepup-prompt");
        var root = Directory.CreateTempSubdirectory("harness-mcp-oauth-").FullName;
        await using var fixture = await Protected.StartAsync(new Dictionary<string, string> { ["prompts/get:deploy"] = "mcp:deploy" }, prompts: true);
        fixture.Server.Prompts = [McpReferenceServer.Prompt("review"), McpReferenceServer.Prompt("deploy")];
        try
        {
            await using var factory = Factory(connectionString, owner, root);
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;
            var (id, _) = await CreateAsync(client, fixture.Server.Url);
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token)))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);

            var store = factory.Services.GetRequiredService<McpStore>();
            var connections = factory.Services.GetRequiredService<McpConnectionManager>();
            var config = (await store.GetConfigAsync(id, token))!;
            var none = new Dictionary<string, string>();
            var timeout = TimeSpan.FromSeconds(10);
            Assert.NotEmpty((await connections.RequestAsync(config, owner.Id, (session, linked) => session.GetPromptAsync("review", none, linked),
                timeout, token)).Messages);
            // Prompt, resource and completion callers handle McpCallRefusedException as a refusal, never a broken connection.
            var refused = await Assert.ThrowsAsync<McpCallRefusedException>(() => connections.RequestAsync(config, owner.Id,
                (session, linked) => session.GetPromptAsync("deploy", none, linked), timeout, token));
            Assert.Equal("needs_auth", refused.Code);
            var needs = await GetAsync(client, id);
            Assert.Equal("sign_in_required", needs.GetProperty("status").GetString());
            Assert.Contains("mcp:deploy", needs.GetProperty("oauth").GetProperty("stepUpScope").GetString()!.Split(' '));
            Assert.NotEmpty((await connections.RequestAsync(config, owner.Id, (session, linked) => session.GetPromptAsync("review", none, linked),
                timeout, token)).Messages);

            // The SDK steps up once per connection; asking again is still a sign-in refusal, not a broken connection.
            Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpCallRefusedException>(() => connections.RequestAsync(config, owner.Id,
                (session, linked) => session.GetPromptAsync("deploy", none, linked), timeout, token))).Code);

            // The prompt command reports the refusal as an unavailable prompt naming the sign-in.
            var conversation = (await PostgresTestSupport.CreateConversation(client)).Id;
            await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation}/mcp", new
            {
                servers = new[] { new { serverId = id, enabled = true, tools = Array.Empty<object>() } }
            }), HttpStatusCode.OK);
            var failed = await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation}/commands",
                new { name = "docs-deploy", arguments = (string?)null, requestId = Guid.NewGuid().ToString() }), HttpStatusCode.UnprocessableEntity);
            Assert.Equal("mcp_prompt_unavailable", failed.GetProperty("code").GetString());
            Assert.Contains("refused the request", failed.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task ASignInTheServerNoLongerAcceptsIsNotAStepUpAndClosesTheConnection()
    {
        var (owner, connectionString) = await OwnerAsync("revoked");
        await using var fixture = await Protected.StartAsync();
        try
        {
            await using var factory = Factory(connectionString, owner);
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;
            // Short-lived access tokens; the grant is revoked after the sign-in.
            fixture.Authorization.AccessTokenLifetimeSeconds = 4;
            var (id, _) = await CreateAsync(client, fixture.Server.Url);
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token)))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal("connected", (await GetAsync(client, id)).GetProperty("status").GetString());
            var store = factory.Services.GetRequiredService<McpStore>();
            var connections = factory.Services.GetRequiredService<McpConnectionManager>();
            var config = (await store.GetConfigAsync(id, token))!;
            // This owner's session is established before its refresh fails.
            Assert.False((await connections.CallAsync(config, owner.Id, "read", JsonSerializer.SerializeToElement(new { text = "x" }), null, null, token)).IsError);
            fixture.Authorization.RevokeRefreshTokens();
            await TestWait.UntilAsync(async () => McpOAuthTokenCache.Expired((await store.ReadOAuthAsync(id, token))!.Credential.Tokens!,
                DateTimeOffset.UtcNow));

            // The established connection's refresh is refused: the call is refused as a sign-in, not a step-up.
            var arguments = JsonSerializer.SerializeToElement(new { text = "x" });
            var refused = await Assert.ThrowsAsync<McpCallRefusedException>(() => connections.CallAsync(config, owner.Id, "read", arguments, null, null, token));
            Assert.Equal("needs_auth", refused.Code);
            Assert.Contains("did not accept the saved sign-in", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("additional permission", refused.Message, StringComparison.Ordinal);
            var needs = await GetAsync(client, id);
            Assert.Equal("sign_in_required", needs.GetProperty("status").GetString());
            Assert.Contains("needs an Administrator to sign in", needs.GetProperty("lastError").GetString(), StringComparison.Ordinal);
            Assert.False(needs.GetProperty("oauth").GetProperty("signedIn").GetBoolean());
            Assert.Equal(JsonValueKind.Null, needs.GetProperty("oauth").GetProperty("stepUpScope").ValueKind);

            // The connection closed: further calls do not reach the server until a sign-in succeeds.
            var methods = fixture.Server.Methods.Count;
            Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() =>
                connections.CallAsync(config, owner.Id, "read", arguments, null, null, token))).Code);
            Assert.Equal(methods, fixture.Server.Methods.Count);

            fixture.Authorization.AccessTokenLifetimeSeconds = 3600;
            using (var page = await CallbackAsync(client, await McpOAuthAuthorizationServer.BrowseAsync(await StartAsync(client, id), token)))
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            config = (await store.GetConfigAsync(id, token))!;
            Assert.False((await connections.CallAsync(config, owner.Id, "read", arguments, null, null, token)).IsError);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task WithoutAUsableCredentialKeyCredentialsAndSignInAreRefusedAndUnauthenticatedServersWork()
    {
        var (owner, connectionString) = await OwnerAsync("nokey");
        var keys = Directory.CreateTempSubdirectory("harness-mcp-nokey-").FullName;
        await using var fixture = await Protected.StartAsync();
        await using var open = await McpReferenceServer.StartAsync(McpEra.July2026);
        open.Tools = [McpReferenceServer.Tool("echo")];
        try
        {
            // As in Kubernetes without the optional Secret: the key path is configured, the file is absent.
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, configureServices: services =>
            {
                services.RemoveAll<CredentialProtector>();
                services.AddSingleton(new CredentialProtector(Configuration((CredentialProtector.KeyPathSetting, Path.Combine(keys, "missing.key")))));
                services.RemoveAll<McpOAuthSettings>();
                services.AddSingleton(new McpOAuthSettings(Configuration((McpOAuthSettings.RedirectUriSetting, Redirect))));
            });
            using var client = factory.CreateClient();
            var token = TestContext.Current.CancellationToken;

            var refused = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "keyed",
                url = "https://mcp.example/mcp",
                authKind = "headers",
                credential = new { action = "replace", headers = new Dictionary<string, string> { ["X-Api-Key"] = "header-secret-3" } }
            }), HttpStatusCode.ServiceUnavailable);
            Assert.Contains(CredentialProtector.KeyPathSetting, refused.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain("header-secret-3", refused.GetRawText(), StringComparison.Ordinal);

            // A server without authentication needs no key: it connects and its tools are called.
            var plain = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "plain",
                url = open.Url.AbsoluteUri,
                allowPrivateNetwork = true
            }), HttpStatusCode.Created);
            var plainId = plain.GetProperty("id").GetGuid();
            var tested = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{plainId}/test", new { expectedRevision = 1 }),
                HttpStatusCode.OK);
            McpWireContract.ConnectionResult(tested, plainId);
            Assert.Equal("connected", tested.GetProperty("server").GetProperty("status").GetString());
            var store = factory.Services.GetRequiredService<McpStore>();
            var connections = factory.Services.GetRequiredService<McpConnectionManager>();
            var called = await connections.CallAsync((await store.GetConfigAsync(plainId, token))!, owner.Id, "echo",
                JsonSerializer.SerializeToElement(new { text = "hi" }), null, null, token);
            Assert.False(called.IsError);
            Assert.Contains("hi", called.Content.Single().Text, StringComparison.Ordinal);

            // An oauth server can be saved, but sign-in is unavailable and refused before anything is contacted.
            var (id, created) = await CreateAsync(client, fixture.Server.Url);
            var oauth = created.GetProperty("oauth");
            Assert.Equal(JsonValueKind.Null, oauth.GetProperty("redirectUri").ValueKind);
            Assert.Contains(CredentialProtector.KeyPathSetting, oauth.GetProperty("unavailableReason").GetString(), StringComparison.Ordinal);
            var start = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/start", new { expectedRevision = 1 }),
                HttpStatusCode.ServiceUnavailable);
            Assert.Contains(CredentialProtector.KeyPathSetting, start.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Empty(fixture.Server.Methods);
            Assert.Equal(0, fixture.Authorization.MetadataRequests);
            Assert.Empty(fixture.Authorization.Registrations);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(keys, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task StoredTokensAreReplacedOnlyFromTheVersionTheyCameFrom()
    {
        var (owner, connectionString) = await OwnerAsync("versions");
        try
        {
            var protector = new CredentialProtector(RandomNumberGenerator.GetBytes(32));
            var store = new McpStore(PostgresTestSupport.Configuration(connectionString, "unused", "unused"), protector);
            var token = TestContext.Current.CancellationToken;
            var server = await store.CreateServerAsync(owner.Id, new("docs", "https://mcp.example/mcp", null, McpAuthKinds.OAuth, false, false,
                false, null, null, null, new("replace", null, null, "client-a", "secret-a")), token);
            var id = server.Config.Id;
            McpOAuthTokens Tokens(string access) => new(access, "Bearer", "refresh-" + access, 3600, "mcp:read", DateTimeOffset.UtcNow,
                "client-a", "secret-a", "client_secret_post", "https://as.example");

            Assert.True(await store.ReplaceOAuthTokensAsync(id, 1, null, Tokens("one"), token));
            // A writer of an earlier or later credential generation stores nothing.
            Assert.False(await store.ReplaceOAuthTokensAsync(id, 2, null, Tokens("other-generation"), token));
            var first = (await store.ReadOAuthAsync(id, token))!;
            Assert.Equal(("one", "client-a"), (first.Credential.Tokens!.AccessToken, first.Credential.Client!.ClientId));
            Assert.True(await store.ReplaceOAuthTokensAsync(id, 1, first.Version, Tokens("two"), token));
            // A writer still holding the first version cannot replace or delete the second.
            Assert.False(await store.ReplaceOAuthTokensAsync(id, 1, first.Version, Tokens("stale"), token));
            Assert.False(await store.ReplaceOAuthTokensAsync(id, 1, first.Version, null, token));
            var second = (await store.ReadOAuthAsync(id, token))!;
            Assert.Equal("two", second.Credential.Tokens!.AccessToken);
            var row = (await store.GetServerAsync(id, token))!;
            Assert.Equal((true, true, "https://as.example", "mcp:read"), (row.Credential.Configured, row.Credential.HasToken,
                row.Credential.OAuthIssuer, row.Credential.OAuthScope));
            // Deleting the tokens keeps the pre-registered client; a new URL signs out the same way.
            Assert.True(await store.ReplaceOAuthTokensAsync(id, 1, second.Version, null, token));
            var cleared = (await store.ReadOAuthAsync(id, token))!;
            Assert.Equal(("client-a", null), (cleared.Credential.Client!.ClientId, cleared.Credential.Tokens));
            Assert.True(await store.ReplaceOAuthTokensAsync(id, 1, null, Tokens("three"), token));
            var moved = await store.UpdateServerAsync(id, 1, new(null, "https://mcp.example/other", null, null, null, null, null,
                null, null, null, new("keep", null, null)), token);
            Assert.Equal((true, false), (moved!.Credential.Configured, moved.Credential.HasToken));
            Assert.Equal(2, moved.Config.CredentialGeneration);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task TheClientMetadataDocumentIsServedOnlyWhenConfigured()
    {
        var (owner, connectionString) = await OwnerAsync("cimd");
        const string metadata = "https://harness.test/api/mcp/oauth/client-metadata";
        try
        {
            await using (var unconfigured = Factory(connectionString, owner))
            using (var client = unconfigured.CreateClient())
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(McpOAuthSettings.ClientMetadataPath)).StatusCode);
            await using var factory = ApiFactory(connectionString, owner, configureServices: services =>
            {
                services.RemoveAll<McpOAuthSettings>();
                services.AddSingleton(new McpOAuthSettings(Configuration((McpOAuthSettings.RedirectUriSetting, Redirect),
                    (McpOAuthSettings.ClientMetadataUrlSetting, metadata))));
            });
            using var configured = factory.CreateClient();
            using var response = await configured.GetAsync(McpOAuthSettings.ClientMetadataPath);
            var document = await JsonAsync(response, HttpStatusCode.OK);
            Assert.Equal((metadata, "none", "web"), (document.GetProperty("client_id").GetString(),
                document.GetProperty("token_endpoint_auth_method").GetString(), document.GetProperty("application_type").GetString()));
            Assert.Equal([Redirect], document.GetProperty("redirect_uris").EnumerateArray().Select(uri => uri.GetString()));
            Assert.Equal(["authorization_code", "refresh_token"], document.GetProperty("grant_types").EnumerateArray().Select(grant => grant.GetString()));
            Assert.Equal("public, max-age=300", response.Headers.CacheControl?.ToString());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
