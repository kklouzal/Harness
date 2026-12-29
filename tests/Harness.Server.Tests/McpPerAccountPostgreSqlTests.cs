using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// docs/mcp.md#per-account-credentials: one real host serves several real accounts over the restricted database role
// against in-process MCP and authorization servers. What the MCP server received (its Authorization header per request)
// is the evidence that an account's calls carry that account's credential and nobody else's.
public sealed class McpPerAccountPostgreSqlTests
{
    private const string Redirect = "https://harness.test/api/mcp/oauth/callback";
    private const string AccountHeader = "X-Test-Account";
    private const string Credentials = "/api/account/mcp-credentials";

    private static string Cs => InstanceScope.ConnectionString!;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly JsonElement Echo = JsonSerializer.SerializeToElement(new { text = "x" });

    private static async Task<CurrentUser> AccountAsync(string key, string role)
    {
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, $"{key}-{Guid.NewGuid():N}", key));
        await ExecuteAsync("UPDATE users SET role=@role WHERE id=@id", ("role", role), ("id", user.Id));
        return new CurrentUser(user.Id, key, role);
    }

    private static async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    private static DatabaseApplicationFactory Host(params CurrentUser[] accounts) => Host(accounts, null);

    private static DatabaseApplicationFactory Host(CurrentUser[] accounts, Action<IServiceCollection>? more) =>
        ApiFactory(Cs, accounts[0], configureServices: services =>
        {
            more?.Invoke(services);
            var byId = accounts.ToDictionary(account => account.Id);
            services.RemoveAll<CurrentIdentity>();
            services.AddScoped(provider =>
                Guid.TryParse(provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers[AccountHeader].ToString(), out var id)
                && byId.TryGetValue(id, out var account) ? new CurrentIdentity(account) : new CurrentIdentity());
            services.RemoveAll<McpOAuthSettings>();
            services.AddSingleton(new McpOAuthSettings(Configuration((McpOAuthSettings.RedirectUriSetting, Redirect))));
        });

    private static HttpClient ClientOf(DatabaseApplicationFactory factory, CurrentUser account)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(AccountHeader, account.Id.ToString("D"));
        return client;
    }

    private static async Task<Guid> ServerAsync(HttpClient admin, Uri url, string name, string authKind, string credentialMode = "per_account",
        object? credential = null)
    {
        var created = await JsonAsync(await admin.PostAsJsonAsync("/api/mcp/servers", new
        {
            name,
            url = url.AbsoluteUri,
            authKind,
            credentialMode,
            allowPrivateNetwork = true,
            connectTimeoutSeconds = 10,
            credential
        }), HttpStatusCode.Created);
        McpWireContract.Server(created);
        return created.GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ServerViewAsync(HttpClient admin, Guid id)
    {
        var view = await JsonAsync(await admin.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
        McpWireContract.Server(view);
        return view;
    }

    private static async Task<JsonElement> TestAsync(HttpClient admin, Guid id)
    {
        var tested = await JsonAsync(await admin.PostAsJsonAsync($"/api/mcp/servers/{id}/test",
            new { expectedRevision = (await ServerViewAsync(admin, id)).GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        McpWireContract.ConnectionResult(tested, id);
        return tested;
    }

    private static async Task<JsonElement> UpdateAsync(HttpClient admin, Guid id, object change, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = JsonSerializer.SerializeToNode(change)!.AsObject();
        body["expectedRevision"] = (await ServerViewAsync(admin, id)).GetProperty("revision").GetInt64();
        if (!body.ContainsKey("credential")) body["credential"] = JsonSerializer.SerializeToNode(new { action = "keep" });
        return await JsonAsync(await admin.PutAsync($"/api/mcp/servers/{id}", JsonContent.Create(body)), expected);
    }

    private static async Task<JsonElement> SelectionServerAsync(HttpClient client, Guid conversation, Guid server)
    {
        var view = await JsonAsync(await client.GetAsync($"/api/conversations/{conversation}/mcp"), HttpStatusCode.OK);
        McpWireContract.Selection(view);
        return view.GetProperty("servers").EnumerateArray().Single(item => item.GetProperty("serverId").GetGuid() == server);
    }

    private static async Task SelectAsync(HttpClient client, Guid conversation, Guid server, params string[] tools) =>
        McpWireContract.Selection(await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation}/mcp", new
        {
            servers = new[] { new { serverId = server, enabled = true, tools = tools.Select(tool => new { name = tool, enabled = true }).ToArray() } }
        }), HttpStatusCode.OK));

    private static async Task<JsonElement> OwnAsync(HttpClient client, Guid server)
    {
        var body = await JsonAsync(await client.GetAsync(Credentials), HttpStatusCode.OK);
        McpWireContract.AccountServers(body);
        return body.GetProperty("servers").EnumerateArray().Single(item => item.GetProperty("serverId").GetGuid() == server);
    }

    private static async Task SaveTokenAsync(HttpClient client, Guid server, string token) =>
        McpWireContract.AccountServer((await JsonAsync(await PutTokenAsync(client, server, token), HttpStatusCode.OK)).GetProperty("server"));

    /// <summary>The account's save of its own token, made against the server revision its own view shows (1 for a server that view does not list).</summary>
    private static async Task<HttpResponseMessage> PutTokenAsync(HttpClient client, Guid server, string token)
    {
        var listed = (await JsonAsync(await client.GetAsync(Credentials), HttpStatusCode.OK)).GetProperty("servers").EnumerateArray()
            .Where(item => item.GetProperty("serverId").GetGuid() == server).Select(item => item.GetProperty("revision").GetInt64()).ToArray();
        return await client.PutAsJsonAsync($"{Credentials}/{server}", new { token, expectedRevision = listed.Length == 1 ? listed[0] : 1 }, Token);
    }

    private static Task<string> RunToolsAsync(CurrentUser owner, Guid conversation) =>
        ScalarAsync<string>("SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", owner.Id), ("c", conversation));

    /// <summary>The Authorization header of every request the MCP server received since the last call, then forgotten.</summary>
    private static string[] Received(McpReferenceServer reference)
    {
        var seen = new List<string>();
        while (reference.RequestHeaders.TryDequeue(out var headers)) seen.Add(headers.Authorization.ToString());
        return [.. seen];
    }

    /// <summary>
    /// Every request the MCP server received since the last look carried this credential or none (an unauthenticated
    /// probe before the OAuth challenge): never another account's. At least one carried it.
    /// </summary>
    private static void AssertOnly(McpReferenceServer reference, string expected)
    {
        var seen = Received(reference);
        Assert.Contains(expected, seen);
        Assert.All(seen, header => Assert.True(header.Length == 0 || header == expected, $"a request carried '{header}', not '{expected}'"));
    }

    [PostgreSqlFact]
    public async Task EachAccountsCallsCarryOnlyItsOwnTokenAndAnAccountWithoutOneNeedsItsSignInAndGetsNoTools()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, bob, carol) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-bob", AccountRoles.User),
            await AccountAsync("pa-carol", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        await using var factory = Host(admin, alice, bob, carol);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        using var carolClient = ClientOf(factory, carol);
        var id = await ServerAsync(adminClient, reference.Url, "tickets", "bearer");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();

        // The Administrator's view: the mode and a count. A test uses the Administrator's own credential, so without one
        // it says so and the server is not contacted.
        var created = await ServerViewAsync(adminClient, id);
        Assert.Equal("per_account", created.GetProperty("credentialMode").GetString());
        Assert.Equal((0, false), (created.GetProperty("accountCredentials").GetProperty("count").GetInt32(), created.GetProperty("accountCredentials").GetProperty("own").GetBoolean()));
        Assert.False(created.GetProperty("credential").GetProperty("configured").GetBoolean());
        var untested = await TestAsync(adminClient, id);
        Assert.Contains("your own", untested.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(Received(reference));
        await SaveTokenAsync(adminClient, id, "admin-token-0001");
        var tested = await TestAsync(adminClient, id);
        Assert.Equal(JsonValueKind.Null, tested.GetProperty("error").ValueKind);
        Assert.Equal("connected", tested.GetProperty("server").GetProperty("status").GetString());
        Assert.Contains(tested.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("name").GetString() == "echo");
        AssertOnly(reference, "Bearer admin-token-0001");

        // Every role enters its own; a User's view names the server and never its address.
        await SaveTokenAsync(aliceClient, id, "alice-token-0001");
        await SaveTokenAsync(bobClient, id, "bob-token-0001");
        var own = await OwnAsync(aliceClient, id);
        Assert.Equal(("tickets", "bearer", true), (own.GetProperty("name").GetString(), own.GetProperty("authKind").GetString(),
            own.GetProperty("credential").GetProperty("configured").GetBoolean()));
        var listing = await (await aliceClient.GetAsync(Credentials, Token)).Content.ReadAsStringAsync(Token);
        foreach (var forbidden in new[] { reference.Url.Authority, "alice-token", "bob-token", "admin-token", "\"url\"", bob.Id.ToString("D"), admin.Id.ToString("D") })
            Assert.DoesNotContain(forbidden, listing, StringComparison.OrdinalIgnoreCase);
        Assert.False((await OwnAsync(carolClient, id)).GetProperty("credential").GetProperty("configured").GetBoolean());
        // The Administrator sees how many, never who.
        var counted = await (await adminClient.GetAsync($"/api/mcp/servers/{id}", Token)).Content.ReadAsStringAsync(Token);
        Assert.Equal(3, JsonDocument.Parse(counted).RootElement.GetProperty("accountCredentials").GetProperty("count").GetInt32());
        foreach (var forbidden in new[] { alice.Id.ToString("D"), bob.Id.ToString("D"), "alice-token", "bob-token" })
            Assert.DoesNotContain(forbidden, counted, StringComparison.OrdinalIgnoreCase);

        // Row-level security: an owner's transaction holds only its own row, and no owner can clear the others'.
        await using (var scope = await OwnerDb.ScopeAsync(Cs, alice.Id, Token))
        {
            await using var count = new NpgsqlCommand("SELECT count(*) FROM mcp_account_credentials", scope.Connection, scope.Transaction);
            Assert.Equal(1L, await count.ExecuteScalarAsync(Token));
        }
        await using (var scope = await OwnerDb.BeginAsync(Cs, alice.Id, Token))
        {
            await using var clear = new NpgsqlCommand("SELECT harness_mcp_clear_account_credentials(@server)", scope.Connection, scope.Transaction);
            clear.Parameters.AddWithValue("server", id);
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => clear.ExecuteScalarAsync(Token))).SqlState);
        }
        await using (var system = await SystemDb.OpenAsync(Cs, Token))
        {
            await using var count = new NpgsqlCommand("SELECT count(*) FROM mcp_account_credentials", system);
            Assert.Equal(0L, await count.ExecuteScalarAsync(Token));
        }

        // The conversation's view and the run snapshot: with its own credential the tools are offered, without it the
        // server needs the account's sign-in (not "failed") and offers nothing, whatever is selected.
        var aliceConversation = await PostgresTestSupport.CreateConversation(aliceClient);
        var carolConversation = await PostgresTestSupport.CreateConversation(carolClient);
        await SelectAsync(aliceClient, aliceConversation.Id, id, "echo");
        await SelectAsync(carolClient, carolConversation.Id, id, "echo");
        var aliceView = await SelectionServerAsync(aliceClient, aliceConversation.Id, id);
        Assert.Equal(("per_account", true), (aliceView.GetProperty("credentialMode").GetString(), aliceView.GetProperty("ownCredential").GetBoolean()));
        Assert.NotEqual("sign_in_required", aliceView.GetProperty("status").GetString());
        var carolView = await SelectionServerAsync(carolClient, carolConversation.Id, id);
        Assert.Equal(("per_account", false, "sign_in_required"), (carolView.GetProperty("credentialMode").GetString(),
            carolView.GetProperty("ownCredential").GetBoolean(), carolView.GetProperty("status").GetString()));
        Assert.Contains("Account → MCP servers", carolView.GetProperty("lastError").GetString(), StringComparison.Ordinal);
        var carolSelection = await JsonAsync(await carolClient.GetAsync($"/api/conversations/{carolConversation.Id}/mcp"), HttpStatusCode.OK);
        Assert.Equal(0, carolSelection.GetProperty("totals").GetProperty("enabledTools").GetInt32());
        Assert.Contains("tickets__echo", await RunToolsAsync(alice, aliceConversation.Id), StringComparison.Ordinal);
        Assert.Equal("[]", await RunToolsAsync(carol, carolConversation.Id));

        // Isolation on the wire: what the MCP server received for each caller.
        var config = (await store.GetConfigAsync(id, Token))!;
        Assert.True(config.PerAccount);
        Received(reference);
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer alice-token-0001");
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer bob-token-0001");
        // Interleaved on their open sessions, each still carries its own.
        await Task.WhenAll(Enumerable.Range(0, 6).Select(index => connections.CallAsync(config, index % 2 == 0 ? alice.Id : bob.Id, "echo", Echo, null, null, Token)));
        Assert.All(Received(reference), header => Assert.Contains(header, new[] { "Bearer alice-token-0001", "Bearer bob-token-0001" }));
        // No credential: told to sign in, and nothing is sent, with anyone's token or with none.
        var refused = await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, carol.Id, "echo", Echo, null, null, Token));
        Assert.Equal("needs_auth", refused.Code);
        Assert.Contains("needs your own credential (Account → MCP servers)", refused.Message, StringComparison.Ordinal);
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.ReconnectAsync(config, carol.Id, Token))).Code);
        Assert.Empty(Received(reference));
        // The executor (what a run's tool call goes through) reports the same and sends nothing.
        var executor = factory.Services.GetRequiredService<McpToolExecutor>();
        var request = new McpToolExecutor.Request(carol.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/nonexistent",
            new(id, "tickets", "echo", new string('a', 64)), """{"text":"x"}""", false, false);
        var receipt = (await executor.ExecuteAsync(request, await executor.SwitchedOnTargetAsync(carol.Id, request.Binding, Token), Token)).Content;
        Assert.Contains("needs your own credential", receipt, StringComparison.Ordinal);
        Assert.Empty(Received(reference));

        // Replacing closes only that account's session: the next call carries the new token, the other account's is untouched.
        await SaveTokenAsync(aliceClient, id, "alice-token-0002");
        // Closing her old session ended it at the server with the token it was opened with; that is behind us.
        Received(reference);
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer alice-token-0002");
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer bob-token-0001");

        // Removing: the account needs its sign-in again and its runs get no tools; nobody else is affected.
        Assert.Equal(HttpStatusCode.NoContent, (await aliceClient.DeleteAsync($"{Credentials}/{id}", Token)).StatusCode);
        Received(reference);
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Empty(Received(reference));
        Assert.Equal("[]", await RunToolsAsync(alice, aliceConversation.Id));
        Assert.Equal("sign_in_required", (await SelectionServerAsync(aliceClient, aliceConversation.Id, id)).GetProperty("status").GetString());
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(2, (await ServerViewAsync(adminClient, id)).GetProperty("accountCredentials").GetProperty("count").GetInt32());

        // A User reaches its own credential routes and none of the configuration; bad input names its field.
        Assert.Equal(HttpStatusCode.Forbidden, (await aliceClient.GetAsync($"/api/mcp/servers/{id}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await aliceClient.PostAsJsonAsync($"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }, Token)).StatusCode);
        var invalid = await JsonAsync(await PutTokenAsync(aliceClient, id, "has space"), HttpStatusCode.BadRequest);
        Assert.Equal("token", invalid.GetProperty("field").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await PutTokenAsync(aliceClient, Guid.NewGuid(), "x-token-0001")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync(Credentials, Token)).StatusCode);
    }

    [PostgreSqlFact]
    public async Task SwitchingTheModeDeletesTheOtherModesCredentialsAndAPerAccountServerNeverFallsBackToAShared()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var alice = await AccountAsync("pa-alice", AccountRoles.User);
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        await using var factory = Host(admin, alice);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        Task<long> SharedRowsAsync(Guid server) => ScalarAsync<long>("SELECT count(*) FROM mcp_credentials WHERE server_id=@id", ("id", server));
        Task<long> AccountRowsAsync(Guid server) => ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id", ("id", server));

        // A shared server behaves as before: every account's call carries the one stored token.
        var id = await ServerAsync(adminClient, reference.Url, "mailbox", "bearer", "shared", new { action = "replace", token = "shared-token-0001" });
        Assert.Equal("shared", (await ServerViewAsync(adminClient, id)).GetProperty("credentialMode").GetString());
        Assert.Equal(JsonValueKind.Null, (await ServerViewAsync(adminClient, id)).GetProperty("accountCredentials").ValueKind);
        await TestAsync(adminClient, id);
        var shared = (await store.GetConfigAsync(id, Token))!;
        Received(reference);
        Assert.False((await connections.CallAsync(shared, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer shared-token-0001");
        // An account cannot enter its own credential for a shared server.
        Assert.Equal(HttpStatusCode.NotFound, (await PutTokenAsync(aliceClient, id, "alice-token-0001")).StatusCode);

        // To per-account, one revision: the shared credential is deleted, every session closes, and nothing falls back to it.
        var switched = await UpdateAsync(adminClient, id, new { credentialMode = "per_account" });
        Assert.Equal((shared.Revision + 1, "per_account", false), (switched.GetProperty("revision").GetInt64(), switched.GetProperty("credentialMode").GetString(),
            switched.GetProperty("credential").GetProperty("configured").GetBoolean()));
        Assert.Equal(0L, await SharedRowsAsync(id));
        // The sessions of the shared configuration were ended at the server as they were opened; nothing follows with that token.
        Received(reference);
        var perAccount = (await store.GetConfigAsync(id, Token))!;
        Assert.True(perAccount.CredentialGeneration > shared.CredentialGeneration);
        // A caller still holding the shared configuration finds no shared credential: refused before anything is sent.
        await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(shared, alice.Id, "echo", Echo, null, null, Token));
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(perAccount, alice.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Empty(Received(reference));
        // No shared credential can be entered while it is per-account, and per-account needs a method.
        var noShared = await UpdateAsync(adminClient, id, new { credential = new { action = "replace", token = "shared-token-0002" } }, HttpStatusCode.BadRequest);
        Assert.Equal("credential.action", noShared.GetProperty("field").GetString());
        var noMethod = await UpdateAsync(adminClient, id, new { authKind = "none" }, HttpStatusCode.BadRequest);
        Assert.Equal("credentialMode", noMethod.GetProperty("field").GetString());
        Assert.Equal(0L, await SharedRowsAsync(id));

        // The account's own credential then serves its calls.
        await JsonAsync(await PutTokenAsync(aliceClient, id, "alice-token-0001"), HttpStatusCode.OK);
        Assert.False((await connections.CallAsync(perAccount, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer alice-token-0001");

        // A new address deletes every account's credential: a personal token goes only where its owner entered it for.
        await using var elsewhere = await McpReferenceServer.StartAsync(McpEra.November2025);
        elsewhere.Tools = [McpReferenceServer.Tool("echo")];
        await UpdateAsync(adminClient, id, new { url = elsewhere.Url.AbsoluteUri });
        Assert.Equal(0L, await AccountRowsAsync(id));
        var moved = (await store.GetConfigAsync(id, Token))!;
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(moved, alice.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Empty(Received(elsewhere));
        await UpdateAsync(adminClient, id, new { url = reference.Url.AbsoluteUri });
        await JsonAsync(await PutTokenAsync(aliceClient, id, "alice-token-0002"), HttpStatusCode.OK);
        Assert.Equal(1L, await AccountRowsAsync(id));

        // Back to shared, with its credential in the same edit: every account's own credential is deleted and all use the shared one.
        var back = await UpdateAsync(adminClient, id, new { credentialMode = "shared", credential = new { action = "replace", token = "shared-token-0003" } });
        Assert.Equal(("shared", true), (back.GetProperty("credentialMode").GetString(), back.GetProperty("credential").GetProperty("configured").GetBoolean()));
        Assert.Equal(0L, await AccountRowsAsync(id));
        var again = (await store.GetConfigAsync(id, Token))!;
        Received(reference);
        Assert.False((await connections.CallAsync(again, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(reference, "Bearer shared-token-0003");

        // Removing a per-account server deletes its accounts' credentials with it.
        await UpdateAsync(adminClient, id, new { credentialMode = "per_account" });
        await JsonAsync(await PutTokenAsync(aliceClient, id, "alice-token-0003"), HttpStatusCode.OK);
        Assert.Equal(1L, await AccountRowsAsync(id));
        Assert.Equal(HttpStatusCode.NoContent, (await adminClient.DeleteAsync($"/api/mcp/servers/{id}", Token)).StatusCode);
        Assert.Equal(0L, await AccountRowsAsync(id));
        Assert.DoesNotContain((await JsonAsync(await aliceClient.GetAsync(Credentials), HttpStatusCode.OK)).GetProperty("servers").EnumerateArray(),
            server => server.GetProperty("serverId").GetGuid() == id);
        // Deleting an account removes its credentials (the foreign key's cascade is rehearsed in SchemaVersionTwentyThreePostgreSqlTests).
    }

    private sealed class Protected : IAsyncDisposable
    {
        internal required McpReferenceServer Server { get; init; }
        internal required McpOAuthAuthorizationServer Authorization { get; init; }

        internal static async Task<Protected> StartAsync()
        {
            var authorization = await McpOAuthAuthorizationServer.StartAsync();
            McpReferenceServer? server = null;
            server = await McpReferenceServer.StartAsync(McpEra.July2026, configure: app => authorization.Protect(app, () => server!.Url, null));
            server.Tools = [McpReferenceServer.Tool("echo")];
            return new() { Server = server, Authorization = authorization };
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Authorization.DisposeAsync();
        }
    }

    // A browser sign-in of the account itself: start, approve at the authorization server, arrive at the callback.
    private static async Task<Uri> StartAsync(HttpClient client, Guid id)
    {
        var started = await JsonAsync(await client.PostAsJsonAsync($"{Credentials}/{id}/oauth/start", new { }), HttpStatusCode.OK);
        McpWireContract.AccountServer(started.GetProperty("server"));
        return await McpOAuthAuthorizationServer.BrowseAsync(new Uri(started.GetProperty("authorizationUrl").GetString()!), Token);
    }

    // The paths beside a run's tool call: an account's cached session, the absence of a discovery session and of list-change
    // listening, prompts, resources and completions, the run snapshot's one identity, and an account that is disabled or deleted.
    [PostgreSqlFact]
    public async Task NoOtherPathCarriesAnotherAccountsCredentialAndADisabledOrDeletedAccountsIsNeverUsed()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, bob, carol) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-bob", AccountRoles.User),
            await AccountAsync("pa-carol", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, prompts: true, resources: true, completions: true);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        reference.Prompts = [McpReferenceServer.Prompt("greet", ("name", true))];
        reference.Resources = [new() { Uri = "file:///notes/a.txt", Name = "a" }];
        await using var factory = Host([admin, alice, bob, carol], services =>
            services.AddSingleton(new WorkspaceSettings(Path.Combine(Path.GetTempPath(), "harness-mcp-tests-unused"))));
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        using var carolClient = ClientOf(factory, carol);
        var id = await ServerAsync(adminClient, reference.Url, "notes", "bearer");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var lifecycle = factory.Services.GetRequiredService<AccountLifecycle>();
        await SaveTokenAsync(adminClient, id, "admin-token-0001");
        await SaveTokenAsync(aliceClient, id, "alice-token-0001");
        await SaveTokenAsync(bobClient, id, "bob-token-0001");
        Assert.Equal(JsonValueKind.Null, (await TestAsync(adminClient, id)).GetProperty("error").ValueKind);
        var config = (await store.GetConfigAsync(id, Token))!;
        int Initializations() => reference.Methods.Count(method => method == "initialize");
        Task<long> RowsOfAsync(CurrentUser owner) =>
            ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id AND owner_user_id=@owner", ("id", id), ("owner", owner.Id));
        async Task CallsAsAsync(CurrentUser owner, string token)
        {
            Received(reference);
            Assert.False((await connections.CallAsync(config, owner.Id, "echo", Echo, null, null, Token)).IsError);
            AssertOnly(reference, "Bearer " + token);
        }
        // Each account's own session was opened when its credential was saved (it lists what that account is offered),
        // and the Administrator's test made one more connection and closed it: the calls below open none.
        var opened = Initializations();

        // Cached sessions: one per account, and a call right after another account's reuses nothing of it.
        await CallsAsAsync(alice, "alice-token-0001");
        await CallsAsAsync(bob, "bob-token-0001");
        await CallsAsAsync(alice, "alice-token-0001");
        await CallsAsAsync(bob, "bob-token-0001");
        Assert.Equal(opened, Initializations());

        // No discovery session opens beside the accounts' sessions and nobody listens for list changes: a changed tool
        // list causes no request with anyone's credential and reaches the registry only through an Administrator's Refresh.
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("added")];
        await reference.NotifyToolsChangedAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(750), Token);
        Assert.Empty(Received(reference));
        Assert.Equal(opened, Initializations());
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM mcp_server_tools WHERE server_id=@id AND tool_name='added'", ("id", id)));

        // Prompts, resources and completions run on the account's own session (McpPromptCommands, McpResourceService).
        var arguments = new Dictionary<string, string> { ["name"] = "x" };
        var timeout = TimeSpan.FromSeconds(10);
        Func<IMcpSession, CancellationToken, Task<bool>>[] requests =
        [
            async (session, linked) => await session.GetPromptAsync("greet", arguments, linked) is not null,
            async (session, linked) => await session.ListResourcesAsync(null, linked) is not null,
            async (session, linked) => await session.ReadResourceAsync("file:///notes/a.txt", linked) is not null,
            async (session, linked) => await session.CompleteAsync(new("ref/prompt", "greet"), "name", "x", null, linked) is not null,
        ];
        foreach (var (owner, token) in new[] { (alice, "alice-token-0001"), (bob, "bob-token-0001") })
            foreach (var request in requests)
            {
                Received(reference);
                Assert.True(await connections.RequestAsync(config, owner.Id, request, timeout, Token));
                AssertOnly(reference, "Bearer " + token);
            }
        Assert.Equal(opened, Initializations());
        Received(reference);
        foreach (var request in requests)
            Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.RequestAsync(config, carol.Id, request, timeout, Token))).Code);
        Assert.Empty(Received(reference));

        // The run snapshot has one identity, the run's owner (RunWorker's claim passes the run's owner and conversation):
        // another account's credential offers nothing for a conversation that is not its own, and an owner without a
        // credential is offered nothing however many other accounts have one. A channel conversation's other speakers
        // and a Cron occurrence have no identity here but that owner.
        var aliceConversation = await PostgresTestSupport.CreateConversation(aliceClient);
        var carolConversation = await PostgresTestSupport.CreateConversation(carolClient);
        await SelectAsync(aliceClient, aliceConversation.Id, id, "echo");
        await SelectAsync(carolClient, carolConversation.Id, id, "echo");
        Assert.Contains("notes__echo", await RunToolsAsync(alice, aliceConversation.Id), StringComparison.Ordinal);
        Assert.Equal("[]", await RunToolsAsync(bob, aliceConversation.Id));
        Assert.Equal("[]", await RunToolsAsync(carol, aliceConversation.Id));
        Assert.Equal("[]", await RunToolsAsync(carol, carolConversation.Id));
        Assert.Equal("[]", await RunToolsAsync(bob, carolConversation.Id));

        // Disabled: the account's session closes, its credential stays stored and unusable, and nothing is sent with it.
        await ExecuteAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", alice.Id));
        await lifecycle.AfterDisabledAsync(alice.Id);
        Received(reference);
        Assert.Equal("account_inactive", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Equal("account_inactive", (await Assert.ThrowsAsync<McpException>(() => connections.RequestAsync(config, alice.Id, requests[0], timeout, Token))).Code);
        Assert.Empty(Received(reference));
        Assert.Equal(1L, await RowsOfAsync(alice));
        await CallsAsAsync(bob, "bob-token-0001");
        Assert.Equal(opened, Initializations());
        // Enabled again, it connects anew with its own.
        await ExecuteAsync("UPDATE users SET state='active' WHERE id=@id", ("id", alice.Id));
        await CallsAsAsync(alice, "alice-token-0001");
        Assert.Equal(opened + 1, Initializations());

        // Deleted: settlement closes the session, and the account's row goes with the account.
        await ExecuteAsync("UPDATE users SET state='deleting' WHERE id=@id", ("id", bob.Id));
        await lifecycle.SettleOnceAsync(bob.Id, deleting: true, Token);
        Received(reference);
        Assert.Equal("account_inactive", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Empty(Received(reference));
        await ExecuteAsync("DELETE FROM users WHERE id=@id", ("id", bob.Id));
        Assert.Equal(0L, await RowsOfAsync(bob));
        await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token));
        Assert.Empty(Received(reference));
        Assert.Equal(2, (await ServerViewAsync(adminClient, id)).GetProperty("accountCredentials").GetProperty("count").GetInt32());
        await CallsAsAsync(alice, "alice-token-0001");
    }

    // A per-account server's prompts are slash commands only for an account that has its own credential: without one
    // prompts/get could only be refused, so the command is not offered (as its tools are not).
    [PostgreSqlFact]
    public async Task APerAccountServersPromptsAreOfferedOnlyToAnAccountWithItsOwnCredential()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, carol) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-carol", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, prompts: true);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        reference.Prompts = [McpReferenceServer.Prompt("greet", ("name", true))];
        await using var factory = Host(admin, alice, carol);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var carolClient = ClientOf(factory, carol);
        var id = await ServerAsync(adminClient, reference.Url, "greeter", "bearer");
        var store = factory.Services.GetRequiredService<McpStore>();
        await SaveTokenAsync(adminClient, id, "admin-token-0001");
        Assert.Equal(JsonValueKind.Null, (await TestAsync(adminClient, id)).GetProperty("error").ValueKind);
        await SaveTokenAsync(aliceClient, id, "alice-token-0001");
        var aliceConversation = await PostgresTestSupport.CreateConversation(aliceClient);
        var carolConversation = await PostgresTestSupport.CreateConversation(carolClient);
        await SelectAsync(aliceClient, aliceConversation.Id, id, "echo");
        await SelectAsync(carolClient, carolConversation.Id, id, "echo");
        async Task<string[]> PromptsAsync(CurrentUser owner, Guid conversation) =>
            [.. (await store.ListConversationPromptsAsync(owner.Id, conversation, Token)).Select(item => item.Prompt.Name)];

        Assert.Equal(["greet"], await PromptsAsync(alice, aliceConversation.Id));
        Assert.Empty(await PromptsAsync(carol, carolConversation.Id));
        await SaveTokenAsync(carolClient, id, "carol-token-0001");
        Assert.Equal(["greet"], await PromptsAsync(carol, carolConversation.Id));
        Assert.Equal(HttpStatusCode.NoContent, (await aliceClient.DeleteAsync($"{Credentials}/{id}", Token)).StatusCode);
        Assert.Empty(await PromptsAsync(alice, aliceConversation.Id));
        // The conversation's view names what the account enters: a credential here (a token), not a sign-in.
        Assert.Equal("credential", (await SelectionServerAsync(aliceClient, aliceConversation.Id, id)).GetProperty("ownCredentialKind").GetString());
    }

    // A credential is entered for the server the account saw. A save that waits behind an Administrator's edit (here a
    // new address, which deletes every account's credential) reads the edited server when it resumes and must store
    // nothing: otherwise a token typed for the old address would be kept for, and sent to, the new one. A sign-in that
    // was started before an edit is refused in the same way.
    [PostgreSqlFact]
    public async Task ACredentialEnteredForAnEarlierRevisionOfTheServerIsNotStored()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var alice = await AccountAsync("pa-alice", AccountRoles.User);
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        await using var factory = Host(admin, alice);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        var id = await ServerAsync(adminClient, reference.Url, "moving", "bearer");
        var seen = (await OwnAsync(aliceClient, id)).GetProperty("revision").GetInt64();
        Assert.Equal((await ServerViewAsync(adminClient, id)).GetProperty("revision").GetInt64(), seen);
        Task<long> RowsAsync() => ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id", ("id", id));

        // The barrier: an Administrator's edit holds the server's row, as McpStore.UpdateServerAsync does.
        Task<HttpResponseMessage> saving;
        await using (var edit = new NpgsqlConnection(Cs))
        {
            await edit.OpenAsync(Token);
            await using var transaction = await edit.BeginTransactionAsync(Token);
            await using (var hold = new NpgsqlCommand("SELECT 1 FROM mcp_servers WHERE id=@id FOR UPDATE", edit, transaction))
            {
                hold.Parameters.AddWithValue("id", id);
                await hold.ExecuteScalarAsync(Token);
            }
            saving = aliceClient.PutAsJsonAsync($"{Credentials}/{id}", new { token = "alice-token-0001", expectedRevision = seen }, Token);
            await using (var blocked = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", edit, transaction))
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (await blocked.ExecuteScalarAsync(Token) is not true)
                {
                    Assert.True(DateTime.UtcNow < deadline, "The save never waited on the server's row.");
                    Assert.False(saving.IsCompleted);
                    await Task.Delay(20, Token);
                }
            }
            // The edit moves the server and clears every account's credential, in its one transaction.
            await using (var move = new NpgsqlCommand("""
                UPDATE mcp_servers SET url='https://moved.example/mcp', revision=revision+1, credential_generation=credential_generation+1 WHERE id=@id;
                SELECT harness_mcp_clear_account_credentials(@id);
                """, edit, transaction))
            {
                move.Parameters.AddWithValue("id", id);
                await move.ExecuteNonQueryAsync(Token);
            }
            await transaction.CommitAsync(Token);
        }
        using (var answer = await saving)
        {
            var refused = await JsonAsync(answer, HttpStatusCode.Conflict);
            Assert.Equal("revision_conflict", refused.GetProperty("code").GetString());
            Assert.Contains("nothing was saved", refused.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal(0L, await RowsAsync());
        Assert.False((await OwnAsync(aliceClient, id)).GetProperty("credential").GetProperty("configured").GetBoolean());

        // Without the revision the save is refused outright; with the current one it is stored.
        var missing = await JsonAsync(await aliceClient.PutAsJsonAsync($"{Credentials}/{id}", new { token = "alice-token-0001" }, Token), HttpStatusCode.BadRequest);
        Assert.Equal("expectedRevision", missing.GetProperty("field").GetString());
        await JsonAsync(await aliceClient.PutAsJsonAsync($"{Credentials}/{id}", new { token = "alice-token-0001", expectedRevision = seen }, Token), HttpStatusCode.Conflict);
        Assert.Equal(0L, await RowsAsync());
        await SaveTokenAsync(aliceClient, id, "alice-token-0002");
        Assert.Equal(1L, await RowsAsync());
    }

    [PostgreSqlFact]
    public async Task ASignInStartedBeforeAnAdministratorsEditStoresNothing()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var alice = await AccountAsync("pa-alice", AccountRoles.User);
        await using var fixture = await Protected.StartAsync();
        await using var factory = Host(admin, alice);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        var id = await ServerAsync(adminClient, fixture.Server.Url, "desk-moving", "oauth");
        var store = factory.Services.GetRequiredService<McpStore>();
        var before = (await store.GetConfigAsync(id, Token))!;

        // Alice has approved at the authorization server; before her browser arrives, an Administrator edits the server.
        var arrived = await StartAsync(aliceClient, id);
        await UpdateAsync(adminClient, id, new { connectTimeoutSeconds = 11 });
        using (var page = await aliceClient.GetAsync("/api/mcp/oauth/callback" + arrived.Query, Token))
            Assert.Equal(HttpStatusCode.Conflict, page.StatusCode);
        var pasted = await JsonAsync(await aliceClient.PostAsJsonAsync($"{Credentials}/{id}/oauth/complete",
            new { callbackUrl = Redirect + arrived.Query }), HttpStatusCode.Conflict);
        Assert.Equal("sign_in_stale", pasted.GetProperty("code").GetString());
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id", ("id", id)));
        // The store refuses tokens of a sign-in made against the earlier revision, whatever reached it.
        var tokens = new McpOAuthTokens("access-stale", "Bearer", "refresh-stale", 3600, "mcp:read", DateTimeOffset.UtcNow, "client", null, "none", fixture.Authorization.Issuer);
        Assert.Null(await store.InstallSignInAsync(id, alice.Id, before.Revision, 0, alice.Id, tokens, Token));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id", ("id", id)));
    }

    // The routes that change an account's credential close its session afterwards. If that close does not happen (the
    // request ended between the two), the session opened with the earlier credential must still never be used again:
    // every use is checked against the generation of the credential stored now. Here the store is changed directly,
    // so no close runs at all.
    [PostgreSqlFact]
    public async Task ARemovedOrReplacedCredentialIsNeverUsedAgainEvenWhenItsSessionWasNotClosed()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, bob) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("slow")];
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reference.Call = async (request, _, cancellation) =>
        {
            if (request.Name == "slow")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
            return new ModelContextProtocol.Protocol.CallToolResult { Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = "ok" }] };
        };
        await using var factory = Host(admin, alice, bob);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        var id = await ServerAsync(adminClient, reference.Url, "rotating", "bearer");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        await SaveTokenAsync(aliceClient, id, "alice-token-0001");
        await SaveTokenAsync(bobClient, id, "bob-token-0001");
        var config = (await store.GetConfigAsync(id, Token))!;
        async Task CallsAsAsync(CurrentUser owner, string token)
        {
            Received(reference);
            Assert.False((await connections.CallAsync(config, owner.Id, "echo", Echo, null, null, Token)).IsError);
            AssertOnly(reference, "Bearer " + token);
        }
        await CallsAsAsync(alice, "alice-token-0001");
        await CallsAsAsync(bob, "bob-token-0001");

        // After a change the earlier session is ended at the server, as every closed session is, with the token it was
        // opened with: one request, whenever it arrives. Every other request, the calls included, carries the
        // credential stored now, and the second call reuses the new session.
        async Task CallsWithNewAsync(string token, string earlier)
        {
            Received(reference);
            var initialized = reference.Methods.Count(method => method == "initialize");
            Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
            Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
            Assert.Equal(initialized + 1, reference.Methods.Count(method => method == "initialize"));
            var seen = Received(reference);
            Assert.True(seen.Count(header => header == "Bearer " + token) >= 3, string.Join(", ", seen));
            Assert.True(seen.Count(header => header == "Bearer " + earlier) <= 1, string.Join(", ", seen));
            Assert.All(seen, header => Assert.True(header.Length == 0 || header == "Bearer " + token || header == "Bearer " + earlier, $"a request carried '{header}'"));
        }

        // Replaced without the close: the next call carries the new token, not the open session's.
        await store.SaveAccountCredentialAsync(alice.Id, id, config.Revision, null, "alice-token-0002", Token);
        await CallsWithNewAsync("alice-token-0002", "alice-token-0001");
        await CallsAsAsync(bob, "bob-token-0001");

        // Removed while one of its calls is in flight, again without the close: the next call sends nothing, with the
        // removed token or any other, and says the account needs its credential.
        var inFlight = connections.CallAsync(config, alice.Id, "slow", Echo, null, null, Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.True(await store.RemoveAccountCredentialAsync(alice.Id, id, Token));
        var echoes = reference.CalledTools.Count(name => name == "echo");
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token))).Code);
        // Nothing ran for her (the old session is ended at the server, as every closed session is, and that is all).
        Assert.Equal(echoes, reference.CalledTools.Count(name => name == "echo"));
        release.TrySetResult();
        // The call that was in flight ended with its session (its outcome is uncertain, as for any closed connection).
        await Assert.ThrowsAnyAsync<Exception>(() => inFlight);
        Received(reference);
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Empty(Received(reference));

        // Entered again without the close: the refusal remembered for the missing credential does not outlive it.
        await store.SaveAccountCredentialAsync(alice.Id, id, config.Revision, null, "alice-token-0003", Token);
        await CallsAsAsync(alice, "alice-token-0003");
        await CallsAsAsync(bob, "bob-token-0001");
    }

    // A per-account server may advertise differently to each credential, and the registry holds what the testing
    // Administrator's credential saw. Each account is shown and offered only what its own credential lists with exactly
    // that definition: never a tool, a description or a prompt that only another account's credential can see, and
    // nothing at all before it has a credential.
    [PostgreSqlFact]
    public async Task AnAccountIsOfferedOnlyWhatItsOwnCredentialListsNeverWhatOnlyAnAdministratorsDoes()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, bob, carol) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-bob", AccountRoles.User),
            await AccountAsync("pa-carol", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, instructions: "Shared notes.", prompts: true);
        await using var factory = Host(admin, alice, bob, carol);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        using var carolClient = ClientOf(factory, carol);
        var id = await ServerAsync(adminClient, reference.Url, "tenant", "bearer");
        var store = factory.Services.GetRequiredService<McpStore>();

        // The Administrator's credential sees a tool and a prompt of its own beside the common ones.
        reference.Tools = [McpReferenceServer.Tool("echo", description: "Echo for everyone."), McpReferenceServer.Tool("admin_only", description: "Reads the Administrator's private ledger.")];
        reference.Prompts = [McpReferenceServer.Prompt("greet"), McpReferenceServer.Prompt("ledger")];
        await SaveTokenAsync(adminClient, id, "admin-token-0001");
        Assert.Equal(JsonValueKind.Null, (await TestAsync(adminClient, id)).GetProperty("error").ValueKind);
        // Alice's credential sees the common ones only; Bob's sees echo described differently, and the other tool.
        reference.Tools = [McpReferenceServer.Tool("echo", description: "Echo for everyone.")];
        reference.Prompts = [McpReferenceServer.Prompt("greet")];
        await SaveTokenAsync(aliceClient, id, "alice-token-0001");
        reference.Tools = [McpReferenceServer.Tool("echo", description: "Echo, Bob's own variant."), McpReferenceServer.Tool("admin_only", description: "Reads the Administrator's private ledger.")];
        await SaveTokenAsync(bobClient, id, "bob-token-0001");

        var conversations = new Dictionary<Guid, Guid>();
        foreach (var (account, client) in new[] { (admin, adminClient), (alice, aliceClient), (bob, bobClient), (carol, carolClient) })
        {
            conversations[account.Id] = (await PostgresTestSupport.CreateConversation(client)).Id;
            await ExecuteAsync("""
                INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled) VALUES(@c, @owner, @server, TRUE)
                    ON CONFLICT (conversation_id, server_id) DO UPDATE SET enabled=TRUE;
                INSERT INTO mcp_conversation_tools(conversation_id, owner_user_id, server_id, tool_name, enabled)
                    SELECT @c, @owner, @server, name, TRUE FROM unnest(ARRAY['echo','admin_only']) name
                    ON CONFLICT (conversation_id, server_id, tool_name) DO UPDATE SET enabled=TRUE;
                """, ("c", conversations[account.Id]), ("owner", account.Id), ("server", id));
        }
        async Task<(string[] Shown, string Body, string Run, string[] Prompts, string Instructions)> SeenByAsync(CurrentUser account, HttpClient client)
        {
            var conversation = conversations[account.Id];
            var body = await (await client.GetAsync($"/api/conversations/{conversation}/mcp", Token)).Content.ReadAsStringAsync(Token);
            var server = JsonDocument.Parse(body).RootElement.GetProperty("servers").EnumerateArray().Single(item => item.GetProperty("serverId").GetGuid() == id);
            return ([.. server.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).Order()], body,
                await RunToolsAsync(account, conversation),
                [.. (await store.ListConversationPromptsAsync(account.Id, conversation, Token)).Select(item => item.Prompt.Name).Order()],
                await ScalarAsync<string>("SELECT harness_mcp_run_instructions(@owner, @c)::text", ("owner", account.Id), ("c", conversation)));
        }

        // Every tool the selection names is checked for each account, so only the listing decides what is offered.
        var seenByAdmin = await SeenByAsync(admin, adminClient);
        Assert.Equal(["admin_only", "echo"], seenByAdmin.Shown);
        Assert.Contains("tenant__admin_only", seenByAdmin.Run, StringComparison.Ordinal);
        Assert.Equal(["greet", "ledger"], seenByAdmin.Prompts);

        var seenByAlice = await SeenByAsync(alice, aliceClient);
        Assert.Equal(["echo"], seenByAlice.Shown);
        Assert.Contains("tenant__echo", seenByAlice.Run, StringComparison.Ordinal);
        Assert.Equal(["greet"], seenByAlice.Prompts);
        Assert.Contains("Shared notes.", seenByAlice.Instructions, StringComparison.Ordinal);
        foreach (var hidden in new[] { "admin_only", "private ledger" })
            Assert.DoesNotContain(hidden, seenByAlice.Body + seenByAlice.Run, StringComparison.Ordinal);

        // Bob's credential lists echo with another definition: the registry's (the Administrator's) is not his, so it is
        // withheld rather than shown with words his credential never saw. The tool he does list as approved is his.
        var seenByBob = await SeenByAsync(bob, bobClient);
        Assert.Equal(["admin_only"], seenByBob.Shown);
        Assert.DoesNotContain("tenant__echo", seenByBob.Run, StringComparison.Ordinal);
        Assert.DoesNotContain("Echo for everyone", seenByBob.Body, StringComparison.Ordinal);
        Assert.Contains("tenant__admin_only", seenByBob.Run, StringComparison.Ordinal);

        // Without a credential: nothing of the server's listing at all.
        var seenByCarol = await SeenByAsync(carol, carolClient);
        Assert.Empty(seenByCarol.Shown);
        Assert.Equal("[]", seenByCarol.Run);
        Assert.Empty(seenByCarol.Prompts);
        Assert.Equal("[]", seenByCarol.Instructions);
        foreach (var hidden in new[] { "admin_only", "private ledger", "Echo for everyone", "Shared notes" })
            Assert.DoesNotContain(hidden, seenByCarol.Body, StringComparison.Ordinal);

        // Instructions reach an account only when its own session was given the same text.
        await ExecuteAsync("UPDATE mcp_account_credentials SET advertised=jsonb_set(advertised, '{instructions}', '\"other\"') WHERE server_id=@id AND owner_user_id=@owner",
            ("id", id), ("owner", alice.Id));
        Assert.Equal("[]", (await SeenByAsync(alice, aliceClient)).Instructions);

        // A tool the Administrator publishes later reaches an account once its own session has listed it: reading the
        // conversation's view asks for that listing in the background.
        reference.Tools = [McpReferenceServer.Tool("echo", description: "Echo for everyone."), McpReferenceServer.Tool("later", description: "Added later.")];
        var refreshed = await JsonAsync(await adminClient.PostAsJsonAsync($"/api/mcp/servers/{id}/refresh",
            new { expectedRevision = (await ServerViewAsync(adminClient, id)).GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        Assert.Contains(refreshed.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("name").GetString() == "later");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!(await SeenByAsync(alice, aliceClient)).Shown.Contains("later"))
        {
            Assert.True(DateTime.UtcNow < deadline, "Alice's own listing was not refreshed after the Administrator's publication.");
            await Task.Delay(100, Token);
        }
        // The Administrator's own tool is gone from the server now; Bob has not listed since and keeps what he was offered.
        Assert.DoesNotContain("admin_only", (await SeenByAsync(alice, aliceClient)).Body, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task AnOAuthServersModeSwitchOrClientChangeDeletesTheOtherModesTokensAndNothingIsSentWithThem()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, bob) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-bob", AccountRoles.User));
        await using var fixture = await Protected.StartAsync();
        await using var factory = Host(admin, alice, bob);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        Task<long> SharedTokenRowsAsync(Guid server) => ScalarAsync<long>("SELECT count(*) FROM mcp_credentials WHERE server_id=@id AND has_token", ("id", server));
        Task<long> AccountRowsAsync(Guid server) => ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id", ("id", server));
        async Task NothingSentAsync(McpServerConfig server, Guid owner)
        {
            Received(fixture.Server);
            await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(server, owner, "echo", Echo, null, null, Token));
            Assert.Empty(Received(fixture.Server));
        }

        // Shared: an Administrator signs in once and every account's calls carry those tokens.
        var id = await ServerAsync(adminClient, fixture.Server.Url, "calendar", "oauth", "shared");
        var started = await JsonAsync(await adminClient.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/start",
            new { expectedRevision = (await ServerViewAsync(adminClient, id)).GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        var location = await McpOAuthAuthorizationServer.BrowseAsync(new Uri(started.GetProperty("authorizationUrl").GetString()!), Token);
        using (var page = await adminClient.GetAsync("/api/mcp/oauth/callback" + location.Query, Token))
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var sharedTokens = (await store.ReadOAuthAsync(id, null, Token))!.Credential.Tokens!;
        var shared = (await store.GetConfigAsync(id, Token))!;
        Received(fixture.Server);
        Assert.False((await connections.CallAsync(shared, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(fixture.Server, "Bearer " + sharedTokens.AccessToken);
        // An account's own routes do not exist for a shared server.
        Assert.Equal(HttpStatusCode.NotFound, (await aliceClient.PostAsJsonAsync($"{Credentials}/{id}/oauth/start", new { }, Token)).StatusCode);

        // To per-account: the shared sign-in is deleted with the save, and no account (the Administrator who signed in
        // included) is connected with it, by the new configuration or by one read before the switch.
        await UpdateAsync(adminClient, id, new { credentialMode = "per_account" });
        Assert.Equal(0L, await SharedTokenRowsAsync(id));
        Assert.Null((await store.ReadOAuthAsync(id, null, Token))?.Credential.Tokens);
        var perAccount = (await store.GetConfigAsync(id, Token))!;
        Assert.True(perAccount.PerAccount && perAccount.CredentialGeneration > shared.CredentialGeneration);
        await NothingSentAsync(perAccount, alice.Id);
        await NothingSentAsync(perAccount, admin.Id);
        await NothingSentAsync(shared, alice.Id);
        // Nothing can store shared tokens again while it is per-account (a refresh or a sign-in that outlived the switch),
        // and nobody's sign-in is stored as another account's.
        Assert.False(await store.ReplaceOAuthTokensAsync(id, null, perAccount.CredentialGeneration, null, sharedTokens, Token));
        Assert.Null(await store.InstallSignInAsync(id, null, perAccount.Revision, perAccount.CredentialGeneration, admin.Id, sharedTokens, Token));
        Assert.Null(await store.InstallSignInAsync(id, alice.Id, perAccount.Revision, 0, admin.Id, sharedTokens, Token));
        Assert.Equal((0L, 0L), (await SharedTokenRowsAsync(id), await AccountRowsAsync(id)));

        // Alice signs in for herself; another account's removal reaches only its own (absent) credential.
        async Task SignInAsync(HttpClient client)
        {
            var arrived = await StartAsync(client, id);
            using var page = await client.GetAsync("/api/mcp/oauth/callback" + arrived.Query, Token);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }
        await SignInAsync(aliceClient);
        Assert.Equal(HttpStatusCode.NoContent, (await bobClient.DeleteAsync($"{Credentials}/{id}", Token)).StatusCode);
        Assert.Equal(1L, await AccountRowsAsync(id));
        var aliceTokens = (await store.ReadOAuthAsync(id, alice.Id, Token))!.Credential.Tokens!;
        Received(fixture.Server);
        Assert.False((await connections.CallAsync(perAccount, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(fixture.Server, "Bearer " + aliceTokens.AccessToken);

        // While per-account, a new OAuth client deletes every account's tokens: they were issued to another client.
        await UpdateAsync(adminClient, id, new { credential = new { action = "replace", clientId = "pre-registered-client" } });
        Assert.Equal(0L, await AccountRowsAsync(id));
        await NothingSentAsync((await store.GetConfigAsync(id, Token))!, alice.Id);
        await NothingSentAsync(perAccount, alice.Id);
        await UpdateAsync(adminClient, id, new { credential = new { action = "remove" } });

        // Back to shared: each account's own sign-in is deleted and is never used as, or instead of, the shared one.
        await SignInAsync(aliceClient);
        Assert.Equal(1L, await AccountRowsAsync(id));
        var beforeShared = (await store.GetConfigAsync(id, Token))!;
        await UpdateAsync(adminClient, id, new { credentialMode = "shared" });
        Assert.Equal((0L, 0L), (await SharedTokenRowsAsync(id), await AccountRowsAsync(id)));
        Assert.Null(await store.ReadOAuthAsync(id, alice.Id, Token));
        await NothingSentAsync((await store.GetConfigAsync(id, Token))!, alice.Id);
        await NothingSentAsync(beforeShared, alice.Id);
        Assert.Equal("sign_in_required", (await ServerViewAsync(adminClient, id)).GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task EachAccountSignsInForItselfAndItsCallsAndRefreshesUseOnlyItsOwnTokens()
    {
        var admin = await AccountAsync("pa-admin", AccountRoles.Administrator);
        var (alice, bob, carol) = (await AccountAsync("pa-alice", AccountRoles.User), await AccountAsync("pa-bob", AccountRoles.User),
            await AccountAsync("pa-carol", AccountRoles.User));
        await using var fixture = await Protected.StartAsync();
        fixture.Authorization.AccessTokenLifetimeSeconds = 6;
        await using var factory = Host(admin, alice, bob, carol);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        using var carolClient = ClientOf(factory, carol);
        var id = await ServerAsync(adminClient, fixture.Server.Url, "desk", "oauth");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var config = (await store.GetConfigAsync(id, Token))!;

        // The shared sign-in routes are refused: nobody signs in "for the server".
        var revision = (await ServerViewAsync(adminClient, id)).GetProperty("revision").GetInt64();
        var sharedStart = await JsonAsync(await adminClient.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/start", new { expectedRevision = revision }), HttpStatusCode.Conflict);
        Assert.Equal("per_account", sharedStart.GetProperty("code").GetString());
        await JsonAsync(await adminClient.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/sign-out", new { expectedRevision = revision }), HttpStatusCode.Conflict);

        // Alice starts; her flow exists only for her session. Bob (a User with no flow of his own for this state) gets the
        // refusal page, an Administrator's browser is told the sign-in is not theirs, and neither uses the flow up.
        var aliceLocation = await StartAsync(aliceClient, id);
        Assert.NotNull((await OwnAsync(aliceClient, id)).GetProperty("oauth").GetProperty("pendingFlow").GetProperty("flowId").GetString());
        Assert.Equal(JsonValueKind.Null, (await OwnAsync(bobClient, id)).GetProperty("oauth").GetProperty("pendingFlow").ValueKind);
        using (var foreign = await bobClient.GetAsync("/api/mcp/oauth/callback" + aliceLocation.Query, Token))
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using (var foreign = await adminClient.GetAsync("/api/mcp/oauth/callback" + aliceLocation.Query, Token))
            Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM mcp_account_credentials WHERE server_id=@id", ("id", id)));
        using (var page = await aliceClient.GetAsync("/api/mcp/oauth/callback" + aliceLocation.Query, Token))
        {
            var html = await page.Content.ReadAsStringAsync(Token);
            Assert.True(page.StatusCode == HttpStatusCode.OK, html);
            Assert.Contains("Your account is signed in to desk", html, StringComparison.Ordinal);
        }
        // Used once.
        using (var replay = await aliceClient.GetAsync("/api/mcp/oauth/callback" + aliceLocation.Query, Token))
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        // Bob signs in for himself, through the paste route.
        var bobLocation = await StartAsync(bobClient, id);
        McpWireContract.AccountServer((await JsonAsync(await bobClient.PostAsJsonAsync($"{Credentials}/{id}/oauth/complete",
            new { callbackUrl = Redirect + bobLocation.Query }), HttpStatusCode.OK)).GetProperty("server"));

        var aliceTokens = (await store.ReadOAuthAsync(id, alice.Id, Token))!.Credential.Tokens!;
        var bobTokens = (await store.ReadOAuthAsync(id, bob.Id, Token))!.Credential.Tokens!;
        Assert.NotEqual(aliceTokens.AccessToken, bobTokens.AccessToken);
        Assert.Null((await store.ReadOAuthAsync(id, carol.Id, Token))?.Credential.Tokens);
        // Nothing was stored as a shared credential.
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM mcp_credentials WHERE server_id=@id AND has_token", ("id", id)));
        var signedIn = await OwnAsync(aliceClient, id);
        Assert.True(signedIn.GetProperty("oauth").GetProperty("signedIn").GetBoolean());
        Assert.Equal(fixture.Authorization.Issuer, signedIn.GetProperty("oauth").GetProperty("issuer").GetString());
        Assert.Equal(2, (await ServerViewAsync(adminClient, id)).GetProperty("accountCredentials").GetProperty("count").GetInt32());

        // A re-sign-in Alice starts and takes back: the waiting sign-in ends, its link is dead, and the sign-in she has
        // stays hers and in use (only Sign out removes it). With nothing waiting there is nothing to cancel.
        var abandoned = await StartAsync(aliceClient, id);
        Assert.NotEqual(JsonValueKind.Null, (await OwnAsync(aliceClient, id)).GetProperty("oauth").GetProperty("pendingFlow").ValueKind);
        var kept = (await JsonAsync(await aliceClient.PostAsync($"{Credentials}/{id}/oauth/cancel", null, Token), HttpStatusCode.OK)).GetProperty("server");
        McpWireContract.AccountServer(kept);
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("oauth").GetProperty("pendingFlow").ValueKind);
        Assert.True(kept.GetProperty("oauth").GetProperty("signedIn").GetBoolean());
        Assert.Equal(aliceTokens.AccessToken, (await store.ReadOAuthAsync(id, alice.Id, Token))!.Credential.Tokens!.AccessToken);
        using (var late = await aliceClient.GetAsync("/api/mcp/oauth/callback" + abandoned.Query, Token))
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal(aliceTokens.AccessToken, (await store.ReadOAuthAsync(id, alice.Id, Token))!.Credential.Tokens!.AccessToken);
        Assert.Equal("no_pending_sign_in", (await JsonAsync(await aliceClient.PostAsync($"{Credentials}/{id}/oauth/cancel", null, Token),
            HttpStatusCode.Conflict)).GetProperty("code").GetString());
        // The shared route is not this server's.
        Assert.Equal("per_account", (await JsonAsync(await adminClient.PostAsync($"/api/mcp/servers/{id}/oauth/cancel", null, Token),
            HttpStatusCode.Conflict)).GetProperty("code").GetString());

        // Each account's calls carry its own access token; an account that has not signed in sends nothing.
        Received(fixture.Server);
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(fixture.Server, "Bearer " + aliceTokens.AccessToken);
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);
        AssertOnly(fixture.Server, "Bearer " + bobTokens.AccessToken);
        var refused = await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, carol.Id, "echo", Echo, null, null, Token));
        Assert.Equal("needs_auth", refused.Code);
        Assert.Contains("needs your own sign-in (Account → MCP servers)", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Received(fixture.Server));

        // A refresh belongs to one account: Alice's rotates her tokens with her refresh token and leaves Bob's stored tokens as they were.
        await TestWait.UntilAsync(() => McpOAuthTokenCache.Expired(aliceTokens, DateTimeOffset.UtcNow) && McpOAuthTokenCache.Expired(bobTokens, DateTimeOffset.UtcNow));
        fixture.Authorization.AccessTokenLifetimeSeconds = 3600;
        await connections.CloseOwnerServerAsync(alice.Id, id);
        var refreshes = fixture.Authorization.RefreshRequests;
        Received(fixture.Server);
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(refreshes + 1, fixture.Authorization.RefreshRequests);
        Assert.Equal(aliceTokens.RefreshToken, fixture.Authorization.TokenRequests.Last(request => request["grant_type"] == "refresh_token")["refresh_token"]);
        var aliceRefreshed = (await store.ReadOAuthAsync(id, alice.Id, Token))!.Credential.Tokens!;
        Assert.NotEqual(aliceTokens.AccessToken, aliceRefreshed.AccessToken);
        Assert.Equal(bobTokens.AccessToken, (await store.ReadOAuthAsync(id, bob.Id, Token))!.Credential.Tokens!.AccessToken);
        AssertOnly(fixture.Server, "Bearer " + aliceRefreshed.AccessToken);
        await connections.CloseOwnerServerAsync(bob.Id, id);
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(bobTokens.RefreshToken, fixture.Authorization.TokenRequests.Last(request => request["grant_type"] == "refresh_token")["refresh_token"]);
        var bobRefreshed = (await store.ReadOAuthAsync(id, bob.Id, Token))!.Credential.Tokens!;
        AssertOnly(fixture.Server, "Bearer " + bobRefreshed.AccessToken);
        Assert.Equal(aliceRefreshed.AccessToken, (await store.ReadOAuthAsync(id, alice.Id, Token))!.Credential.Tokens!.AccessToken);

        // Signing out is the account's own: Alice's tokens go and her calls stop; Bob's go on.
        Assert.Equal(HttpStatusCode.NoContent, (await aliceClient.DeleteAsync($"{Credentials}/{id}", Token)).StatusCode);
        Assert.Null((await store.ReadOAuthAsync(id, alice.Id, Token))?.Credential.Tokens);
        Received(fixture.Server);
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Empty(Received(fixture.Server));
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);

        // An Administrator's test uses that Administrator's own sign-in, never an account's that happens to be stored.
        Received(fixture.Server);
        var untested = await TestAsync(adminClient, id);
        Assert.Contains("your own", untested.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(Received(fixture.Server));
        var adminLocation = await StartAsync(adminClient, id);
        using (var page = await adminClient.GetAsync("/api/mcp/oauth/callback" + adminLocation.Query, Token))
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var adminTokens = (await store.ReadOAuthAsync(id, admin.Id, Token))!.Credential.Tokens!;
        Received(fixture.Server);
        var tested = await TestAsync(adminClient, id);
        Assert.Equal(JsonValueKind.Null, tested.GetProperty("error").ValueKind);
        AssertOnly(fixture.Server, "Bearer " + adminTokens.AccessToken);
    }
}
