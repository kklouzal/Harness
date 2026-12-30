using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// Spec 9.3, 9.4; AC11, AC22, AC23, AC98, AC99: shared MCP configuration and private consuming sessions. One real host
// serves two or more real accounts over the restricted database role against in-process MCP and authorization servers.
public sealed class McpMultiUserPostgreSqlTests
{
    private const string Redirect = "https://harness.test/api/mcp/oauth/callback";
    private const string AccountHeader = "X-Test-Account";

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

    // One host, as production has: a request's account comes from a header here, from its session there.
    private static DatabaseApplicationFactory Host(CurrentUser[] accounts, Action<IServiceCollection>? configure = null) =>
        ApiFactory(Cs, accounts[0], configureServices: services =>
        {
            var byId = accounts.ToDictionary(account => account.Id);
            services.RemoveAll<CurrentIdentity>();
            services.AddScoped(provider =>
                Guid.TryParse(provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers[AccountHeader].ToString(), out var id)
                && byId.TryGetValue(id, out var account) ? new CurrentIdentity(account) : new CurrentIdentity());
            services.RemoveAll<McpOAuthSettings>();
            services.AddSingleton(new McpOAuthSettings(Configuration((McpOAuthSettings.RedirectUriSetting, Redirect))));
            configure?.Invoke(services);
        });

    private static HttpClient ClientOf(DatabaseApplicationFactory factory, CurrentUser account)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(AccountHeader, account.Id.ToString("D"));
        return client;
    }

    private static async Task<Guid> ServerAsync(HttpClient admin, Uri url, string name = "shared", object? credential = null, string authKind = "none",
        bool defaultEnabled = false)
    {
        var created = await JsonAsync(await admin.PostAsJsonAsync("/api/mcp/servers", new
        {
            name,
            url = url.AbsoluteUri,
            authKind,
            allowPrivateNetwork = true,
            connectTimeoutSeconds = 10,
            defaultEnabled,
            credential
        }), HttpStatusCode.Created);
        McpWireContract.Server(created);
        return created.GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> TestAsync(HttpClient admin, Guid id)
    {
        var tested = await JsonAsync(await admin.PostAsJsonAsync($"/api/mcp/servers/{id}/test",
            new { expectedRevision = (await JsonAsync(await admin.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK)).GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        McpWireContract.ConnectionResult(tested, id);
        return tested;
    }

    private static async Task<JsonElement> SelectionAsync(HttpClient client, Guid conversation)
    {
        var view = await JsonAsync(await client.GetAsync($"/api/conversations/{conversation}/mcp"), HttpStatusCode.OK);
        McpWireContract.Selection(view);
        return view;
    }

    private static async Task SelectAsync(HttpClient client, Guid conversation, Guid server, params string[] tools) =>
        McpWireContract.Selection(await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation}/mcp", new
        {
            servers = new[] { new { serverId = server, enabled = true, tools = tools.Select(tool => new { name = tool, enabled = true }).ToArray() } }
        }), HttpStatusCode.OK));

    private static Task<HttpResponseMessage> CommandAsync(HttpClient client, Guid conversation, string name, string? arguments = null) =>
        client.PostAsJsonAsync($"/api/conversations/{conversation}/commands", new { name, arguments, requestId = Guid.NewGuid().ToString() });

    private static CallToolResult SessionResult(RequestContext<CallToolRequestParams> context) =>
        new() { Content = [new TextContentBlock { Text = "session:" + context.Server.SessionId }] };

    [PostgreSqlFact]
    public async Task AUserConsumesThroughTheSafeViewAndReachesNoConfiguration()
    {
        var (admin, user) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-user", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, instructions: "Search first.");
        reference.Tools = [McpReferenceServer.Tool("echo")];
        await using var factory = Host([admin, user]);
        using var adminClient = ClientOf(factory, admin);
        using var userClient = ClientOf(factory, user);
        const string token = "shared-token-1234567890";
        var id = await ServerAsync(adminClient, reference.Url, authKind: "bearer", credential: new { action = "replace", token });
        await TestAsync(adminClient, id);
        var conversation = await PostgresTestSupport.CreateConversation(userClient);

        // Agent tool selection works for a User from the projection, which holds nothing of the configuration.
        await SelectAsync(userClient, conversation.Id, id, "echo");
        var view = await SelectionAsync(userClient, conversation.Id);
        var server = view.GetProperty("servers").EnumerateArray().Single();
        Assert.Equal(("shared", true, true), (server.GetProperty("name").GetString(), server.GetProperty("enabled").GetBoolean(),
            server.GetProperty("tools").EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "echo").GetProperty("enabled").GetBoolean()));
        var text = view.GetRawText();
        foreach (var forbidden in new[] { reference.Url.Authority, reference.Url.AbsoluteUri, token, "\"credential\"", "ciphertext", "\"url\"", "authKind", "headerNames", "trustAnnotations", "allowPrivateNetwork" })
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        var status = await JsonAsync(await CommandAsync(userClient, conversation.Id, "mcp", "status shared"), HttpStatusCode.OK);
        Assert.DoesNotContain(reference.Url.Authority, status.GetRawText(), StringComparison.Ordinal);

        // Every managing route refuses a User before a handler runs, including what would widen trust or change a credential.
        foreach (var (method, path, body) in new (string, string, object?)[]
        {
            ("GET", "/api/mcp/servers", null),
            ("GET", $"/api/mcp/servers/{id}", null),
            ("GET", $"/api/mcp/servers/{id}/tools", null),
            ("POST", "/api/mcp/servers", new { name = "mine", url = "https://mine.example/" }),
            ("PUT", $"/api/mcp/servers/{id}", new { expectedRevision = 1, trustAnnotations = true, credential = new { action = "replace", token = "stolen" } }),
            ("DELETE", $"/api/mcp/servers/{id}", null),
            ("POST", $"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }),
            ("POST", $"/api/mcp/servers/{id}/refresh", new { expectedRevision = 1 }),
            ("PUT", $"/api/mcp/servers/{id}/tools/echo", new { readOnly = true }),
            ("POST", $"/api/mcp/servers/{id}/tools/echo/approve", new { pendingSha256 = new string('a', 64) }),
            ("POST", $"/api/mcp/servers/{id}/oauth/start", new { expectedRevision = 1 }),
            ("POST", $"/api/mcp/servers/{id}/oauth/complete", new { code = "c", state = "s" }),
            ("POST", $"/api/mcp/servers/{id}/oauth/sign-out", new { expectedRevision = 1 }),
            ("GET", "/api/mcp/oauth/callback?state=s&code=c", null),
        })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var refused = await userClient.SendAsync(request, Token);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{method} {path}: {refused.StatusCode}");
        }

        // The authorization server fetches the client metadata with no session at all; the configuration stays closed.
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/mcp/servers", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(McpOAuthSettings.ClientMetadataPath, Token)).StatusCode);
    }

    [PostgreSqlFact]
    public async Task EachOwnerHasItsOwnSessionAndNothingItSeesReachesTheRegistryOrAnotherOwner()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, resources: true, completions: true);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        reference.Call = (_, context, _) => ValueTask.FromResult(SessionResult(context));
        reference.ResourcesForSession = session => session is null ? [] : [new Resource { Uri = $"private://{session}", Name = "mine" }];
        reference.ReadResource = (uri, _) => ValueTask.FromResult(new ReadResourceResult
        {
            Contents = [new TextResourceContents { Uri = uri, MimeType = "text/plain", Text = "read in " + reference.ServingSession }]
        });
        reference.Complete = (_, _) => ValueTask.FromResult(new CompleteResult { Completion = new() { Values = ["completed in " + reference.ServingSession] } });
        await using var factory = Host([admin, alice, bob]);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var (aliceConversation, bobConversation) = (await PostgresTestSupport.CreateConversation(aliceClient), await PostgresTestSupport.CreateConversation(bobClient));
        await SelectAsync(aliceClient, aliceConversation.Id, id, "echo");
        await SelectAsync(bobClient, bobConversation.Id, id, "echo");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var config = (await store.GetConfigAsync(id, Token))!;

        // A wire session per consuming owner, kept across calls; never shared.
        async Task<string> SessionOfAsync(CurrentUser owner) =>
            (await connections.CallAsync(config, owner.Id, "echo", Echo, null, null, Token)).Content.Single().Text!["session:".Length..];
        var aliceSession = await SessionOfAsync(alice);
        var bobSession = await SessionOfAsync(bob);
        Assert.NotEqual(aliceSession, bobSession);
        Assert.Equal(aliceSession, await SessionOfAsync(alice));

        // Resource listings, URIs, contents and completions are each owner's.
        async Task<string[]> ResourcesAsync(HttpClient client, Guid conversation) =>
            (await JsonAsync(await client.GetAsync($"/api/conversations/{conversation}/mcp/resources?serverId={id}"), HttpStatusCode.OK))
                .GetProperty("resources").EnumerateArray().Select(item => item.GetProperty("uri").GetString()!).ToArray();
        Assert.Equal([$"private://{aliceSession}"], await ResourcesAsync(aliceClient, aliceConversation.Id));
        Assert.Equal([$"private://{bobSession}"], await ResourcesAsync(bobClient, bobConversation.Id));
        var read = await connections.RequestAsync(config, bob.Id, (session, linked) => session.ReadResourceAsync($"private://{bobSession}", linked), TimeSpan.FromSeconds(10), Token);
        Assert.Equal("read in " + bobSession, read.Single().Text);
        var completed = await JsonAsync(await bobClient.PostAsJsonAsync($"/api/conversations/{bobConversation.Id}/mcp/complete", new
        {
            serverId = id,
            @ref = new { type = "resource_template", uri = "x://{a}" },
            argument = "a",
            value = "v",
            context = (object?)null
        }), HttpStatusCode.OK);
        Assert.Equal("completed in " + bobSession, completed.GetProperty("values").EnumerateArray().Single().GetString());

        // None of it reached the instance's view or row, and an owner's listing is not a discovery: nothing was listed on either session.
        var registry = (await JsonAsync(await adminClient.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK)).GetRawText()
            + await ScalarAsync<string>("SELECT row_to_json(s)::text FROM mcp_servers s WHERE id=@id", ("id", id));
        foreach (var secret in new[] { aliceSession, bobSession, "private://" })
            Assert.DoesNotContain(secret, registry, StringComparison.Ordinal);

        // A list change on an owner's session publishes nothing.
        reference.Tools = [McpReferenceServer.Tool("echo", description: "Changed."), McpReferenceServer.Tool("added")];
        await reference.NotifyToolsChangedAsync(aliceSession);
        await Task.Delay(TimeSpan.FromSeconds(1), Token);
        async Task<JsonElement[]> ToolsAsync() =>
            McpWireContract.ToolList(await JsonAsync(await adminClient.GetAsync($"/api/mcp/servers/{id}/tools"), HttpStatusCode.OK));
        Assert.Equal(JsonValueKind.Null, (await ToolsAsync()).Single(tool => tool.GetProperty("name").GetString() == "echo").GetProperty("pendingSha256").ValueKind);
        Assert.DoesNotContain(await ToolsAsync(), tool => tool.GetProperty("name").GetString() == "added");

        // On the discovery session it reaches review: the change waits, and a new tool is held back from every conversation.
        var discovery = reference.Sessions.Select(session => session.SessionId!).Distinct().Except([aliceSession, bobSession]).Single();
        await reference.NotifyToolsChangedAsync(discovery);
        await TestWait.UntilAsync(async () => (await ToolsAsync()).Any(tool => tool.GetProperty("name").GetString() == "added"));
        var tools = await ToolsAsync();
        var added = tools.Single(tool => tool.GetProperty("name").GetString() == "added");
        Assert.True(added.GetProperty("awaitingApproval").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, tools.Single(tool => tool.GetProperty("name").GetString() == "echo").GetProperty("pendingSha256").ValueKind);
        var seen = (await SelectionAsync(aliceClient, aliceConversation.Id)).GetProperty("servers").EnumerateArray().Single().GetProperty("tools").EnumerateArray().ToArray();
        Assert.DoesNotContain(seen, tool => tool.GetProperty("name").GetString() == "added");
        Assert.True(seen.Single(tool => tool.GetProperty("name").GetString() == "echo").GetProperty("pending").GetBoolean());
        McpWireContract.BadRequest(await JsonAsync(await aliceClient.PutAsJsonAsync($"/api/conversations/{aliceConversation.Id}/mcp", new
        {
            servers = new[] { new { serverId = id, tools = new[] { new { name = "added", enabled = true } } } }
        }), HttpStatusCode.BadRequest), "servers");
        Assert.DoesNotContain("added", await ScalarAsync<string>("SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", alice.Id), ("c", aliceConversation.Id)), StringComparison.Ordinal);

        // An Administrator approves what was reviewed: then it can be chosen, by its current definition only.
        var approved = await JsonAsync(await adminClient.PostAsJsonAsync($"/api/mcp/servers/{id}/tools/added/approve",
            new { pendingSha256 = added.GetProperty("definitionSha256").GetString() }), HttpStatusCode.OK);
        Assert.False(approved.GetProperty("awaitingApproval").GetBoolean());
        await SelectAsync(aliceClient, aliceConversation.Id, id, "added");
        Assert.Contains("shared__added", await ScalarAsync<string>("SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", alice.Id), ("c", aliceConversation.Id)), StringComparison.Ordinal);
        Assert.DoesNotContain("shared__added", await ScalarAsync<string>("SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", bob.Id), ("c", bobConversation.Id)), StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task AnswerStatusReadsReturnOnlyTheStoredOutcomeInTheOwningConversation()
    {
        var owner = await AccountAsync("status-owner", AccountRoles.User);
        var other = await AccountAsync("status-other", AccountRoles.User);
        var admin = await AccountAsync("status-admin", AccountRoles.Administrator);
        await using var factory = Host([admin, owner, other]);
        using var client = ClientOf(factory, owner);
        using var otherClient = ClientOf(factory, other);
        using var adminClient = ClientOf(factory, admin);
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var run = Guid.NewGuid();
        var elicitation = Guid.NewGuid();
        var confirmation = Guid.NewGuid();
        // There is no live waiter, and both deadlines have elapsed. The GET must neither infer
        // expiry nor attempt to resolve, answer or re-create anything.
        await ExecuteAsync("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'running');
            INSERT INTO mcp_servers (id, name, url) VALUES (@server, 'status-test', 'https://example.invalid/mcp');
            INSERT INTO mcp_elicitations (id, owner_user_id, conversation_id, run_id, tool_execution_id, server_id,
                tool_name, mode, message, url, expires_at)
            VALUES (@elicitation, @owner, @conversation, @run, gen_random_uuid(), @server, 'echo', 'url',
                'Private question', 'https://example.invalid/consent', clock_timestamp() - interval '1 minute');
            INSERT INTO companion_devices (id, owner_user_id, state, hostname, platform, public_key_spki, spki_sha256, registered_at)
            VALUES (@device, @owner, 'active', 'dev-01', 'linux', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp());
            INSERT INTO device_action_confirmations (id, owner_user_id, conversation_id, run_conversation_id, run_id, tool_execution_id, device_id,
                node, tool_name, summary, findings, once_only, expires_at)
            VALUES (@confirmation, @owner, @conversation, @conversation, @run, gen_random_uuid(), @device, 'dev-01', 'exec',
                'Private operation', '[]', false, clock_timestamp() - interval '1 minute');
            """, ("run", run), ("owner", owner.Id), ("conversation", conversation.Id), ("server", Guid.NewGuid()),
            ("device", Guid.NewGuid()), ("elicitation", elicitation), ("confirmation", confirmation));

        string PathFor(Guid conversationId, Guid id) => id == elicitation
            ? $"/api/conversations/{conversationId}/mcp/elicitations/{id}"
            : $"/api/conversations/{conversationId}/device-confirmations/{id}";

        async Task CheckAsync(Guid id, string expected)
        {
            using var response = await client.GetAsync(PathFor(conversation.Id, id), Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(["id", "status"], body.EnumerateObject().Select(property => property.Name));
            Assert.Equal(id, body.GetProperty("id").GetGuid());
            Assert.Equal(expected, body.GetProperty("status").GetString());
        }

        async Task<string> MissingAsync(HttpClient caller, string path)
        {
            using var response = await caller.GetAsync(path, Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadAsStringAsync(Token);
        }

        foreach (var id in new[] { elicitation, confirmation })
        {
            await CheckAsync(id, "pending");
            var path = PathFor(conversation.Id, id);
            var unknown = await MissingAsync(client, path.Replace(id.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal));
            Assert.Equal(unknown, await MissingAsync(client, PathFor(Guid.NewGuid(), id)));
            Assert.Equal(unknown, await MissingAsync(otherClient, path));
            Assert.Equal(unknown, await MissingAsync(adminClient, path));
            await CheckAsync(id, "pending");
        }
        foreach (var status in new[] { "accepted", "declined", "expired", "cancelled" })
        {
            await ExecuteAsync("UPDATE mcp_elicitations SET status=@status, resolved_at=clock_timestamp() WHERE id=@id",
                ("status", status), ("id", elicitation));
            await CheckAsync(elicitation, status);
        }
        foreach (var status in new[] { "approved_once", "approved_conversation", "approved_folder", "declined", "expired", "cancelled" })
        {
            await ExecuteAsync("""
                UPDATE device_action_confirmations SET status=@status, resolved_at=clock_timestamp(),
                    answered_by=CASE WHEN @status NOT IN ('expired','cancelled') THEN 'web' END,
                    granted_folders=CASE WHEN @status IN ('approved_conversation','approved_folder') THEN ARRAY['/work'] END
                WHERE id=@id
                """, ("status", status), ("id", confirmation));
            await CheckAsync(confirmation, status);
        }
    }

    [PostgreSqlFact]
    public async Task SelectionsAndElicitationsStayWithTheirOwnerOverRowLevelSecurity()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        await using var factory = Host([admin, alice, bob]);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var conversation = await PostgresTestSupport.CreateConversation(aliceClient);
        await SelectAsync(aliceClient, conversation.Id, id, "echo");
        var (run, elicitation) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'running');
            INSERT INTO mcp_elicitations (id, owner_user_id, conversation_id, run_id, tool_execution_id, server_id, tool_name, mode, message, fields, expires_at)
            VALUES (@elicitation, @owner, @conversation, @run, gen_random_uuid(), @server, 'echo', 'form', 'Asked of Alice', '[]', clock_timestamp() + interval '5 minutes');
            """, ("run", run), ("owner", alice.Id), ("conversation", conversation.Id), ("elicitation", elicitation), ("server", id));

        // The conversation itself reads as absent to another owner, an Administrator included.
        foreach (var other in new[] { bobClient, adminClient })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/conversations/{conversation.Id}/mcp", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/conversations/{conversation.Id}/mcp/resources?serverId={id}", Token)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await bobClient.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/elicitations/{elicitation}",
            new { action = "decline" }, Token)).StatusCode);

        async Task<long[]> VisibleAsync(Guid owner)
        {
            await using var scope = await OwnerDb.ScopeAsync(Cs, owner, Token);
            await using var command = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM mcp_conversation_servers), (SELECT count(*) FROM mcp_conversation_tools), (SELECT count(*) FROM mcp_elicitations),
                    (SELECT count(*) FROM mcp_servers)
                """, scope.Connection, scope.Transaction);
            await using var reader = await command.ExecuteReaderAsync(Token);
            await reader.ReadAsync(Token);
            return [reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)];
        }
        // Alice's own rows; Bob sees none of them, while both read the shared definition.
        Assert.Equal(new[] { 1L, 1L, 1L, 1L }, await VisibleAsync(alice.Id));
        Assert.Equal(new[] { 0L, 0L, 0L, 1L }, await VisibleAsync(bob.Id));
        await using (var scope = await OwnerDb.ScopeAsync(Cs, bob.Id, Token))
            Assert.Empty(await McpElicitationService.ListPendingAsync(scope.Connection, scope.Transaction, bob.Id, conversation.Id, Token));
        await using (var scope = await OwnerDb.ScopeAsync(Cs, alice.Id, Token))
            Assert.Equal("Asked of Alice", Assert.Single(await McpElicitationService.ListPendingAsync(scope.Connection, scope.Transaction, alice.Id, conversation.Id, Token)).Message);

        // A selection row's owner is tied to its parent's by the database, not by the writer's care.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("""
            INSERT INTO mcp_conversation_tools (conversation_id, owner_user_id, server_id, tool_name, enabled)
            VALUES (@conversation, @owner, @server, 'harness:list_resources', TRUE)
            """, ("conversation", conversation.Id), ("owner", bob.Id), ("server", id)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
    }

    /// <summary>Connects through the real adapter unless told to fail, with text that names the address.</summary>
    private sealed class SwitchableFactory(IMcpClientFactory inner) : IMcpClientFactory
    {
        internal volatile bool Failing;
        internal Action? Connecting { get; set; }
        /// <summary>The protocol version each connection pinned (null: it probed).</summary>
        internal System.Collections.Concurrent.ConcurrentQueue<string?> Pins { get; } = new();
        /// <summary>Whether each connection was handed a list-change handler.</summary>
        internal System.Collections.Concurrent.ConcurrentQueue<bool> Handlers { get; } = new();

        public Task<IMcpSession> ConnectAsync(McpConnectRequest request, CancellationToken token)
        {
            Pins.Enqueue(request.PinnedProtocolVersion);
            Handlers.Enqueue(request.ListsChanged is not null);
            Connecting?.Invoke();
            return Failing
                ? throw new InvalidOperationException($"could not reach {request.Server.Url.AbsoluteUri} for this owner")
                : inner.ConnectAsync(request, token);
        }
    }

    [PostgreSqlFact]
    public async Task AUserReconnectsOnlyItsOwnFailedSession()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
        SwitchableFactory? connector = null;
        await using var factory = Host([admin, alice, bob], services =>
        {
            services.RemoveAll<McpConnectionManager>();
            services.AddSingleton(provider => new McpConnectionManager(provider.GetRequiredService<McpStore>(),
                connector = new SwitchableFactory(provider.GetRequiredService<IMcpClientFactory>()), clock, NullLogger<McpConnectionManager>.Instance,
                provider.GetRequiredService<McpOAuthSettings>(), provider.GetRequiredService<McpOAuthRefreshGates>()));
        });
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var conversation = await PostgresTestSupport.CreateConversation(aliceClient);
        await SelectAsync(aliceClient, conversation.Id, id, "echo");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var config = (await store.GetConfigAsync(id, Token))!;
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);
        int Initializations() => reference.Methods.Count(method => method == "initialize");
        int Listings() => reference.Methods.Count(method => method == "tools/list");

        // Alice's connects fail up to the limit: her session pauses. Bob's established session is not touched.
        // Each attempt takes longer than the pause after it, which starts when the attempt failed.
        connector!.Failing = true;
        connector.Connecting = () => clock.Advance(TimeSpan.FromSeconds(30));
        McpException? last = null;
        foreach (var wait in new[] { 0, 1, 2, 4, 8 })
        {
            clock.Advance(TimeSpan.FromSeconds(wait));
            last = await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token));
            Assert.Equal("connect_failed", last.Code);
            if (wait == 8) break;
            var paused = await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token));
            Assert.Contains($"next connection attempt is in {Math.Max(1, wait * 2)} s", paused.Message, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(reference.Url.Authority, last!.Message, StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("server_failed", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token))).Code);
        connector.Failing = false;
        connector.Connecting = null;
        Assert.False((await connections.CallAsync(config, bob.Id, "echo", Echo, null, null, Token)).IsError);

        // Each owner sees its own state; the instance's status and row carry none of hers.
        var row = (await store.GetServerAsync(id, Token))!;
        Assert.Equal(McpStatus.Failed, connections.ConsumerStatus(row, alice.Id).Status);
        Assert.DoesNotContain(reference.Url.Authority, connections.ConsumerStatus(row, alice.Id).Error, StringComparison.Ordinal);
        Assert.Equal((McpStatus.Connected, null), connections.ConsumerStatus(row, bob.Id));
        Assert.Equal((McpStatus.Connected, null), connections.Status(row));
        Assert.Equal((McpStatus.Connected, null), (row.LastStatus, row.LastError));

        // Her reconnect recovers her session past the limit with one new connection: no listing, no other owner's reconnect.
        var (initializations, listings) = (Initializations(), Listings());
        var reconnected = await JsonAsync(await CommandAsync(aliceClient, conversation.Id, "mcp", "reconnect Shared"), HttpStatusCode.OK);
        Assert.Contains("is connected", reconnected.GetRawText(), StringComparison.Ordinal);
        Assert.Equal((initializations + 1, listings), (Initializations(), Listings()));
        Assert.Equal(McpStatus.Connected, connections.ConsumerStatus(row, alice.Id).Status);
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(row.Config.Revision, (await store.GetConfigAsync(id, Token))!.Revision);
        Assert.Equal(row.Config.CredentialGeneration, (await store.GetConfigAsync(id, Token))!.CredentialGeneration);
        var unknown = await JsonAsync(await CommandAsync(aliceClient, conversation.Id, "mcp", "reconnect absent"), HttpStatusCode.OK);
        Assert.Equal("mcp_server_not_found", unknown.GetProperty("disposition").GetString());

        // Reconnecting works only under the currently enabled configuration.
        await JsonAsync(await adminClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new { expectedRevision = 1, enabled = false, credential = new { action = "keep" } }), HttpStatusCode.OK);
        var off = await JsonAsync(await CommandAsync(aliceClient, conversation.Id, "mcp", "reconnect shared"), HttpStatusCode.OK);
        Assert.Equal("mcp_server_disabled", off.GetProperty("disposition").GetString());
    }

    // A call that waits for a free slot has sent nothing: when the session closes meanwhile, it runs on the next one.
    [PostgreSqlFact]
    public async Task ACallWaitingForItsTurnUsesTheSessionThatIsOpenThen()
    {
        var (admin, alice) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("hold")];
        reference.Call = async (request, _, token) =>
        {
            if (request.Name == "hold") await Task.Delay(Timeout.Infinite, token);
            return new CallToolResult { Content = [new TextContentBlock { Text = "answered" }] };
        };
        await using var factory = Host([admin, alice]);
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var config = (await factory.Services.GetRequiredService<McpStore>().GetConfigAsync(id, Token))!;
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        var held = Enumerable.Range(0, McpConnectionManager.MaxConcurrentCalls)
            .Select(_ => connections.CallAsync(config, alice.Id, "hold", Echo, null, null, Token)).ToArray();
        await TestWait.UntilAsync(() => reference.CalledTools.Count(name => name == "hold") == held.Length);
        // The session is open, so this call reaches its wait for a slot before it returns.
        var waiting = connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token);
        await connections.ReconnectAsync(config, alice.Id, Token);
        foreach (var call in held) await Assert.ThrowsAsync<McpCallInterruptedException>(() => call);
        Assert.Equal("answered", Assert.Single((await waiting).Content).Text);
    }

    // The server has acted by then: the receipt must not read as a call that never ran.
    [PostgreSqlFact]
    public async Task AResultThatCannotBeSavedSaysThatTheToolRan()
    {
        var (admin, alice) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("render")];
        reference.Call = (_, _, _) => ValueTask.FromResult(new CallToolResult { Content = [AudioContentBlock.FromBytes(new byte[] { 1, 2, 3 }, "audio/wav")] });
        await using var factory = Host([admin, alice]);
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var store = factory.Services.GetRequiredService<McpStore>();
        var executor = Executor(store, factory.Services.GetRequiredService<McpConnectionManager>());
        var binding = new McpToolBinding(id, "shared", "render", new string('a', 64));
        var workspace = Directory.CreateTempSubdirectory("harness-mcp-unsaved-");
        try
        {
            // The output directory's place is taken by a file.
            await File.WriteAllTextAsync(Path.Combine(workspace.FullName, ".harness"), "", Token);
            var result = await executor.ExecuteAsync(new(alice.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), workspace.FullName, binding,
                Echo.GetRawText(), false, false), await executor.SwitchedOnTargetAsync(alice.Id, binding, Token), Token);
            Assert.False(result.Success);
            using var receipt = JsonDocument.Parse(result.Content);
            Assert.Equal(("failed", "result_not_saved"), (receipt.RootElement.GetProperty("status").GetString(), receipt.RootElement.GetProperty("code").GetString()));
            Assert.Contains("The tool ran", receipt.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Equal("render", Assert.Single(reference.CalledTools));
        }
        finally { workspace.Delete(recursive: true); }
    }

    // docs/mcp.md: a server on an older revision is reconnected with its negotiated version pinned, and only a Test, a
    // Reconnect or a failed pinned attempt probes again, so a server that changed its protocol is learned again.
    [PostgreSqlFact]
    public async Task OwnersPinTheLearnedEraAndATestProbesAgain()
    {
        var (admin, alice) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        SwitchableFactory? connector = null;
        await using var factory = Host([admin, alice], services =>
        {
            services.RemoveAll<McpConnectionManager>();
            services.AddSingleton(provider => new McpConnectionManager(provider.GetRequiredService<McpStore>(),
                connector = new SwitchableFactory(provider.GetRequiredService<IMcpClientFactory>()), TimeProvider.System,
                NullLogger<McpConnectionManager>.Instance, provider.GetRequiredService<McpOAuthSettings>(),
                provider.GetRequiredService<McpOAuthRefreshGates>()));
        });
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var store = factory.Services.GetRequiredService<McpStore>();
        var config = (await store.GetConfigAsync(id, Token))!;
        Assert.NotNull(config.ProtocolEra);
        Assert.NotEqual("2026-07-28", config.ProtocolEra);
        Assert.All(connector!.Pins, Assert.Null);

        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        connector.Pins.Clear();
        Assert.False((await connections.CallAsync(config, alice.Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(new[] { config.ProtocolEra }, connector.Pins);

        connector.Pins.Clear();
        await TestAsync(adminClient, id);
        Assert.NotEmpty(connector.Pins);
        Assert.All(connector.Pins, Assert.Null);
    }

    // Only the instance's discovery session acts on list changes. An owner's consuming session is handed no list-change
    // handler, so the adapter registers none and opens no 2026-07-28 subscriptions/listen stream: each would hold one more
    // connection to the server per owner for the session's lifetime. (The default reference server, stateless on 2026-07-28,
    // announces no listChanged; McpClientIntegrationTests.July2026ListChangeNotificationsReachTheAdapterOverTheListenStream
    // checks the stream at the wire.)
    [PostgreSqlFact]
    public async Task OwnersSessionsTakeNoListChangeHandler()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        SwitchableFactory? connector = null;
        await using var factory = Host([admin, alice, bob], services =>
        {
            services.RemoveAll<McpConnectionManager>();
            services.AddSingleton(provider => new McpConnectionManager(provider.GetRequiredService<McpStore>(),
                connector = new SwitchableFactory(provider.GetRequiredService<IMcpClientFactory>()), TimeProvider.System,
                NullLogger<McpConnectionManager>.Instance, provider.GetRequiredService<McpOAuthSettings>(),
                provider.GetRequiredService<McpOAuthRefreshGates>()));
        });
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        Assert.NotEmpty(connector!.Handlers);
        Assert.All(connector.Handlers, Assert.True); // the discovery session's

        connector.Handlers.Clear();
        var config = (await factory.Services.GetRequiredService<McpStore>().GetConfigAsync(id, Token))!;
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        foreach (var owner in new[] { alice, bob })
            Assert.False((await connections.CallAsync(config, owner.Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(new[] { false, false }, connector.Handlers);
    }

    // Spec 16.3 through the lifecycle's own settlement, so a missing call fails here. An account without authority opens no session; once
    // active again, a session closed is one its next call has to open again.
    [PostgreSqlFact]
    public async Task AnAccountThatLosesAuthorityLosesOnlyItsOwnSessions()
    {
        var (admin, alice, bob, carol) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User), await AccountAsync("mcp-carol", AccountRoles.Administrator));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo")];
        await using var factory = Host([admin, alice, bob, carol], services =>
            services.AddSingleton(new WorkspaceSettings(Path.Combine(Path.GetTempPath(), "harness-mcp-tests-unused"))));
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, reference.Url);
        await TestAsync(adminClient, id);
        var config = (await factory.Services.GetRequiredService<McpStore>().GetConfigAsync(id, Token))!;
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var lifecycle = factory.Services.GetRequiredService<AccountLifecycle>();
        async Task CallAsync(CurrentUser owner) => Assert.False((await connections.CallAsync(config, owner.Id, "echo", Echo, null, null, Token)).IsError);
        async Task RefusedAsync(CurrentUser owner) => Assert.Equal("account_inactive",
            (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, owner.Id, "echo", Echo, null, null, Token))).Code);
        int Initializations() => reference.Methods.Count(method => method == "initialize");
        foreach (var owner in new[] { alice, bob, carol }) await CallAsync(owner);
        var opened = Initializations();

        // A demoted Administrator still consumes shared servers as a User, so nothing of its closes.
        await ExecuteAsync("UPDATE users SET role='User' WHERE id=@id", ("id", carol.Id));
        await lifecycle.AfterRoleChangedAsync(carol.Id, AccountRoles.User);
        await CallAsync(carol);
        Assert.Equal(opened, Initializations());

        await ExecuteAsync("UPDATE users SET state='disabled' WHERE id=@id", ("id", alice.Id));
        await lifecycle.AfterDisabledAsync(alice.Id);
        await CallAsync(bob);
        await CallAsync(carol);
        Assert.Equal(opened, Initializations());
        await RefusedAsync(alice);
        Assert.Equal(opened, Initializations());
        await ExecuteAsync("UPDATE users SET state='active' WHERE id=@id", ("id", alice.Id));
        await CallAsync(alice);
        Assert.Equal(opened + 1, Initializations());

        // A deleting account's settlement, as the worker runs it before the purge.
        await ExecuteAsync("UPDATE users SET state='deleting' WHERE id=@id", ("id", bob.Id));
        await lifecycle.SettleOnceAsync(bob.Id, deleting: true, Token);
        await CallAsync(carol);
        Assert.Equal(opened + 1, Initializations());
        await RefusedAsync(bob);
        Assert.Equal(opened + 1, Initializations());
        await ExecuteAsync("UPDATE users SET state='active' WHERE id=@id", ("id", bob.Id));
        await CallAsync(bob);
        Assert.Equal(opened + 2, Initializations());
    }

    [PostgreSqlFact]
    public async Task ACredentialChangeInvalidatesEveryOwnersSessionByGeneration()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("slow")];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reference.Call = async (request, context, _) =>
        {
            if (request.Name == "slow")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return SessionResult(context);
        };
        await using var factory = Host([admin, alice, bob]);
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, reference.Url, authKind: "bearer", credential: new { action = "replace", token = "first-token" });
        await TestAsync(adminClient, id);
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var before = (await store.GetConfigAsync(id, Token))!;
        Assert.Equal(1, before.CredentialGeneration);
        var aliceSession = (await connections.CallAsync(before, alice.Id, "echo", Echo, null, null, Token)).Content.Single().Text;
        var bobSession = (await connections.CallAsync(before, bob.Id, "echo", Echo, null, null, Token)).Content.Single().Text;
        var inFlight = connections.CallAsync(before, alice.Id, "slow", Echo, null, null, Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        await JsonAsync(await adminClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new
        {
            expectedRevision = before.Revision,
            credential = new { action = "replace", token = "second-token" }
        }), HttpStatusCode.OK);
        var after = (await store.GetConfigAsync(id, Token))!;
        Assert.Equal(2, after.CredentialGeneration);
        // What was running has an uncertain outcome; it is reported so, never retried.
        await Assert.ThrowsAsync<McpCallInterruptedException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(10), Token));
        release.TrySetResult();

        // Dispatch under the old generation is refused with nothing sent.
        var called = reference.CalledTools.Count;
        Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(before, bob.Id, "echo", Echo, null, null, Token))).Code);
        Assert.Equal(called, reference.CalledTools.Count);

        // Every owner gets a new session under the new credential.
        var headers = reference.RequestHeaders.Count;
        Assert.NotEqual(aliceSession, (await connections.CallAsync(after, alice.Id, "echo", Echo, null, null, Token)).Content.Single().Text);
        Assert.NotEqual(bobSession, (await connections.CallAsync(after, bob.Id, "echo", Echo, null, null, Token)).Content.Single().Text);
        Assert.All(reference.RequestHeaders.Skip(headers), request => Assert.Equal("Bearer second-token", request["Authorization"].ToString()));

        // A change that leaves the credential alone keeps its generation.
        await JsonAsync(await adminClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new
        {
            expectedRevision = after.Revision,
            callTimeoutSeconds = 60,
            credential = new { action = "keep" }
        }), HttpStatusCode.OK);
        Assert.Equal(2, (await store.GetConfigAsync(id, Token))!.CredentialGeneration);
    }

    private sealed class Protected : IAsyncDisposable
    {
        internal required McpReferenceServer Server { get; init; }
        internal required McpOAuthAuthorizationServer Authorization { get; init; }

        internal static async Task<Protected> StartAsync(IReadOnlyDictionary<string, string>? scopes = null)
        {
            var authorization = await McpOAuthAuthorizationServer.StartAsync();
            McpReferenceServer? server = null;
            server = await McpReferenceServer.StartAsync(McpEra.July2026, configure: app => authorization.Protect(app, () => server!.Url, scopes));
            server.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("write")];
            return new() { Server = server, Authorization = authorization };
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Authorization.DisposeAsync();
        }
    }

    private static async Task SignInAsync(HttpClient admin, Guid id)
    {
        var revision = (await JsonAsync(await admin.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK)).GetProperty("revision").GetInt64();
        var started = await JsonAsync(await admin.PostAsJsonAsync($"/api/mcp/servers/{id}/oauth/start", new { expectedRevision = revision }), HttpStatusCode.OK);
        var location = await McpOAuthAuthorizationServer.BrowseAsync(new Uri(started.GetProperty("authorizationUrl").GetString()!), Token);
        using var page = await admin.GetAsync("/api/mcp/oauth/callback" + location.Query, Token);
        Assert.True(page.StatusCode == HttpStatusCode.OK, await page.Content.ReadAsStringAsync(Token));
    }

    [PostgreSqlFact]
    public async Task ConcurrentOwnersRefreshASharedTokenOncePerGenerationAndEachKeepsItsOwnResults()
    {
        var admin = await AccountAsync("mcp-admin", AccountRoles.Administrator);
        var owners = new List<CurrentUser>();
        for (var index = 0; index < 6; index++) owners.Add(await AccountAsync($"mcp-owner-{index}", AccountRoles.User));
        await using var fixture = await Protected.StartAsync();
        fixture.Authorization.AccessTokenLifetimeSeconds = 4;
        fixture.Authorization.RefreshDelay = TimeSpan.FromMilliseconds(300);
        await using var factory = Host([admin, .. owners]);
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, fixture.Server.Url, authKind: "oauth");
        await SignInAsync(adminClient, id);
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var config = (await store.GetConfigAsync(id, Token))!;
        Assert.Equal(2, config.CredentialGeneration);
        var signedIn = (await store.ReadOAuthAsync(id, null, Token))!;
        // Each result is the owner's own: the server echoes the arguments it was called with.
        fixture.Server.Call = (request, _, _) => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = request.Arguments!["text"].GetString()! }] });
        await TestWait.UntilAsync(() => McpOAuthTokenCache.Expired(signedIn.Credential.Tokens!, DateTimeOffset.UtcNow));
        fixture.Authorization.AccessTokenLifetimeSeconds = 3600;
        var refreshes = fixture.Authorization.RefreshRequests;

        // All at once, all on new sessions with an expired token: one spends the rotating refresh token, the rest use its result.
        var results = await Task.WhenAll(owners.Select(owner => connections.CallAsync(config, owner.Id, "echo",
            JsonSerializer.SerializeToElement(new { text = owner.Id.ToString("D") }), null, null, Token)));
        for (var index = 0; index < owners.Count; index++)
            Assert.Equal(owners[index].Id.ToString("D"), results[index].Content.Single().Text);
        Assert.Equal(1, fixture.Authorization.RefreshRequests - refreshes);
        Assert.Equal(0, Volatile.Read(ref fixture.Authorization.RefreshReuses));
        var refreshed = (await store.ReadOAuthAsync(id, null, Token))!;
        Assert.NotEqual(signedIn.Credential.Tokens!.RefreshToken, refreshed.Credential.Tokens!.RefreshToken);
        // A refresh is not a credential change: no session is invalidated and no status is recorded for an owner.
        Assert.Equal(2, refreshed.Generation);
        Assert.Equal(config.Revision, (await store.GetConfigAsync(id, Token))!.Revision);

        // Another sign-in starts the next generation and closes every owner's session of the last one.
        await SignInAsync(adminClient, id);
        var next = (await store.GetConfigAsync(id, Token))!;
        Assert.Equal(3, next.CredentialGeneration);
        Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<McpException>(() => connections.CallAsync(config, owners[0].Id, "echo", Echo, null, null, Token))).Code);
        Assert.False((await connections.CallAsync(next, owners[0].Id, "echo", Echo, null, null, Token)).IsError);
        Assert.Equal(0, Volatile.Read(ref fixture.Authorization.RefreshReuses));

        // A User's refused refresh ends in an administrator-action state for everyone, with no way to sign in from there.
        fixture.Authorization.AccessTokenLifetimeSeconds = 4;
        await SignInAsync(adminClient, id);
        var last = (await store.GetConfigAsync(id, Token))!;
        Assert.False((await connections.CallAsync(last, owners[0].Id, "echo", Echo, null, null, Token)).IsError);
        fixture.Authorization.RevokeRefreshTokens();
        await TestWait.UntilAsync(async () => McpOAuthTokenCache.Expired((await store.ReadOAuthAsync(id, null, Token))!.Credential.Tokens!, DateTimeOffset.UtcNow));
        var refused = await Assert.ThrowsAsync<McpCallRefusedException>(() => connections.CallAsync(last, owners[0].Id, "echo", Echo, null, null, Token));
        Assert.Equal("needs_auth", refused.Code);
        Assert.Contains("Administrator", refused.Message, StringComparison.Ordinal);
        var row = (await store.GetServerAsync(id, Token))!;
        foreach (var owner in owners)
        {
            var (status, error) = connections.ConsumerStatus(row, owner.Id);
            Assert.Equal(McpStatus.NeedsAuth, status);
            Assert.Contains("Administrator", error, StringComparison.Ordinal);
        }
    }

    [PostgreSqlFact]
    public async Task AStepUpIsTheRefusedOwnersStateAndAnAdministratorsSignInGrantsIt()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var fixture = await Protected.StartAsync(new Dictionary<string, string> { ["write"] = "mcp:write" });
        await using var factory = Host([admin, alice, bob]);
        using var adminClient = ClientOf(factory, admin);
        var id = await ServerAsync(adminClient, fixture.Server.Url, authKind: "oauth");
        await SignInAsync(adminClient, id);
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var config = (await store.GetConfigAsync(id, Token))!;
        Assert.Equal("needs_auth", (await Assert.ThrowsAsync<McpCallRefusedException>(() => connections.CallAsync(config, alice.Id, "write", Echo, null, null, Token))).Code);

        var row = (await store.GetServerAsync(id, Token))!;
        Assert.Equal(McpStatus.NeedsAuth, connections.ConsumerStatus(row, alice.Id).Status);
        Assert.Contains("An Administrator can sign in", connections.ConsumerStatus(row, alice.Id).Error, StringComparison.Ordinal);
        Assert.NotEqual(McpStatus.NeedsAuth, connections.ConsumerStatus(row, bob.Id).Status);
        // Alice's call outcome is not on the instance's status.
        var adminView = await JsonAsync(await adminClient.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
        Assert.Equal("connected", adminView.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, adminView.GetProperty("oauth").GetProperty("stepUpScope").ValueKind);
        Assert.Equal(McpStatus.Connected, (await store.GetServerAsync(id, Token))!.LastStatus);
        Assert.Null((await store.GetServerAsync(id, Token))!.LastError);
    }

    [PostgreSqlFact]
    public async Task ASignInBelongsToTheSessionAndConfigurationThatStartedItAndDemotionStopsIt()
    {
        var (admin, other) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-admin-2", AccountRoles.Administrator));
        var user = await AccountAsync("mcp-user", AccountRoles.User);
        await using var fixture = await Protected.StartAsync();
        await using var factory = Host([admin, other, user]);
        using var adminClient = ClientOf(factory, admin);
        using var otherClient = ClientOf(factory, other);
        using var userClient = ClientOf(factory, user);
        using var signedOut = factory.CreateClient();
        var id = await ServerAsync(adminClient, fixture.Server.Url, authKind: "oauth");
        var store = factory.Services.GetRequiredService<McpStore>();
        var oauth = factory.Services.GetRequiredService<McpOAuthService>();
        var session = Guid.NewGuid();
        var initiator = new McpOAuthService.Initiator(admin.Id, session);

        async Task<(string State, string Code, string? Issuer)> StartAndBrowseAsync()
        {
            var started = await oauth.StartAsync((await store.GetConfigAsync(id, Token))!, initiator, Token);
            var location = McpOAuthAuthorizationServer.Query(await McpOAuthAuthorizationServer.BrowseAsync(started.AuthorizationUrl!, Token));
            return (location["state"]!, location["code"]!, location["iss"]);
        }
        async Task<McpException> RefusedAsync(McpOAuthService.Initiator who, (string State, string Code, string? Issuer) response) =>
            await Assert.ThrowsAsync<McpException>(() => oauth.CompleteAsync(who, id, response.State, response.Code, response.Issuer, null, null, Token));

        // An unrelated browser, or another Administrator's, neither completes a flow nor uses it up.
        var first = await StartAndBrowseAsync();
        Assert.Equal("sign_in_stale", (await RefusedAsync(new(admin.Id, Guid.NewGuid()), first)).Code);
        Assert.Equal("sign_in_stale", (await RefusedAsync(new(other.Id, session), first)).Code);
        // The same through the callback the authorization server redirects to. Whatever browser arrives gets a page that
        // says what happened and how to go on, never the API's JSON, and nothing of the authorization response.
        foreach (var (browser, status, title, advice) in new[]
        {
            (signedOut, HttpStatusCode.Unauthorized, "Not signed in to Harness", "Otherwise sign in to Harness in this browser and start the sign-in again"),
            (userClient, HttpStatusCode.Forbidden, "Return to the session that started sign-in", "start the sign-in again in this browser"),
            (otherClient, HttpStatusCode.Conflict, "Sign-in failed", "otherwise start the sign-in again"),
        })
        {
            using var page = await browser.GetAsync($"{McpOAuthSettings.CallbackPath}?state={Uri.EscapeDataString(first.State)}&code={Uri.EscapeDataString(first.Code)}"
                + (first.Issuer is null ? "" : $"&iss={Uri.EscapeDataString(first.Issuer)}"), Token);
            var html = await page.Content.ReadAsStringAsync(Token);
            Assert.True(page.StatusCode == status, $"{title}: {page.StatusCode} {html}");
            Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
            Assert.Contains($"<h1>{title}</h1>", html, StringComparison.Ordinal);
            Assert.Contains("Paste the address instead", html, StringComparison.Ordinal);
            Assert.Contains(advice, html, StringComparison.Ordinal);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Assert.Contains("For your own sign-in, open Account", html, StringComparison.Ordinal);
                Assert.Contains("An Administrator manages shared sign-ins under Settings", html, StringComparison.Ordinal);
                Assert.Contains("Keep the address private.", html, StringComparison.Ordinal);
            }
            Assert.Contains("<main>", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(first.State, html, StringComparison.Ordinal);
            Assert.DoesNotContain(first.Code, html, StringComparison.Ordinal);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.True(page.Headers.CacheControl?.NoStore);
            Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
            Assert.StartsWith("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }
        // Only the callback answers with a page: the API's own refusals stay JSON.
        using (var api = await signedOut.GetAsync("/api/mcp/servers", Token))
            Assert.Equal((HttpStatusCode.Unauthorized, "application/json"), (api.StatusCode, api.Content.Headers.ContentType?.MediaType));
        Assert.Null((await store.ReadOAuthAsync(id, null, Token))?.Credential.Tokens);
        Assert.Equal(0, fixture.Authorization.CodeExchanges);
        Assert.Equal(id, await oauth.CompleteAsync(initiator, id, first.State, first.Code, first.Issuer, null, null, Token));
        var signedIn = (await store.ReadOAuthAsync(id, null, Token))!;
        Assert.Equal(2, signedIn.Generation);
        Assert.Equal("sign_in_stale", (await RefusedAsync(initiator, first)).Code);

        // A callback for a server that was replaced meanwhile stores nothing.
        var stale = await StartAndBrowseAsync();
        var current = (await store.GetConfigAsync(id, Token))!;
        await JsonAsync(await otherClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new
        {
            expectedRevision = current.Revision,
            url = new Uri(fixture.Server.BaseAddress, "mcp?moved=1").AbsoluteUri,
            credential = new { action = "keep" }
        }), HttpStatusCode.OK);
        Assert.Equal("sign_in_stale", (await RefusedAsync(initiator, stale)).Code);
        Assert.Null((await store.ReadOAuthAsync(id, null, Token))?.Credential.Tokens);
        current = (await store.GetConfigAsync(id, Token))!;
        await JsonAsync(await otherClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new
        {
            expectedRevision = current.Revision,
            url = fixture.Server.Url.AbsoluteUri,
            credential = new { action = "keep" }
        }), HttpStatusCode.OK);

        // A demotion during the flow: the exchange may finish, but its tokens are not stored and the generation stays.
        var demoted = await StartAndBrowseAsync();
        var generation = (await store.GetConfigAsync(id, Token))!.CredentialGeneration;
        await ExecuteAsync("UPDATE users SET role='User' WHERE id=@id", ("id", admin.Id));
        await Assert.ThrowsAnyAsync<McpException>(() => oauth.CompleteAsync(initiator, id, demoted.State, demoted.Code, demoted.Issuer, null, null, Token));
        Assert.Null((await store.ReadOAuthAsync(id, null, Token))?.Credential.Tokens);
        Assert.Equal(generation, (await store.GetConfigAsync(id, Token))!.CredentialGeneration);
    }

    [PostgreSqlFact]
    public async Task DisablingAndRemovingFenceEveryOwnerAndKeepPrivateHistory()
    {
        var (admin, alice, bob) = (await AccountAsync("mcp-admin", AccountRoles.Administrator), await AccountAsync("mcp-alice", AccountRoles.User),
            await AccountAsync("mcp-bob", AccountRoles.User));
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, resources: true, instructions: "Secret-free text.");
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("slow")];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reference.Call = async (request, context, _) =>
        {
            if (request.Name == "slow")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return SessionResult(context);
        };
        await using var factory = Host([admin, alice, bob]);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        using var bobClient = ClientOf(factory, bob);
        var id = await ServerAsync(adminClient, reference.Url, authKind: "bearer", credential: new { action = "replace", token = "shared-token" }, defaultEnabled: true);
        await TestAsync(adminClient, id);
        var conversation = await PostgresTestSupport.CreateConversation(aliceClient);
        var bobConversation = await PostgresTestSupport.CreateConversation(bobClient);
        await SelectAsync(aliceClient, conversation.Id, id, "echo");
        var store = factory.Services.GetRequiredService<McpStore>();
        var connections = factory.Services.GetRequiredService<McpConnectionManager>();
        var executor = factory.Services.GetRequiredService<McpToolExecutor>();
        var config = (await store.GetConfigAsync(id, Token))!;

        // Private history that names the server: a run with its catalogue, and an answered elicitation.
        var run = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at, mcp_tools, mcp_instructions)
            VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), harness_mcp_run_tools(@owner, @conversation), harness_mcp_run_instructions(@owner, @conversation));
            INSERT INTO mcp_elicitations (id, owner_user_id, conversation_id, run_id, tool_execution_id, server_id, tool_name, mode, message, fields, status, resolved_at, expires_at)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, gen_random_uuid(), @server, 'echo', 'form', 'Asked', '[]', 'declined', clock_timestamp(), clock_timestamp());
            """, ("run", run), ("owner", alice.Id), ("conversation", conversation.Id), ("server", id));
        async Task<long> PrivateRowsAsync() => await ScalarAsync<long>("""
            SELECT (SELECT count(*) FROM mcp_conversation_servers WHERE conversation_id=@c) + (SELECT count(*) FROM mcp_conversation_tools WHERE conversation_id=@c)
                + (SELECT count(*) FROM mcp_elicitations WHERE conversation_id=@c)
            """, ("c", conversation.Id));
        var privateRows = await PrivateRowsAsync();
        Assert.Equal(3L, privateRows);
        McpToolExecutor.Request Request(CurrentUser owner) => new(owner.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/nonexistent",
            new(id, "shared", "echo", new string('a', 64)), """{"text":"x"}""", false, false);
        async Task<string> ExecuteToolAsync(CurrentUser owner)
        {
            var binding = Request(owner);
            return (await executor.ExecuteAsync(binding, await executor.SwitchedOnTargetAsync(owner.Id, binding.Binding, Token), Token)).Content;
        }
        async Task<string> RunToolsAsync() => await ScalarAsync<string>("SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", alice.Id), ("c", conversation.Id));
        Assert.Contains("shared__echo", await RunToolsAsync(), StringComparison.Ordinal);

        // Off: what was running ends as it would have, and every owner is fenced with its selection intact.
        var inFlight = connections.CallAsync(config, alice.Id, "slow", Echo, null, null, Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await JsonAsync(await adminClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new { expectedRevision = config.Revision, enabled = false, credential = new { action = "keep" } }), HttpStatusCode.OK);
        // Its session closes behind it: a call with the configuration of before starts nothing.
        await Assert.ThrowsAsync<McpException>(async () => await connections.CallAsync((await store.GetConfigAsync(id, Token))!, alice.Id, "echo", Echo, null, null, Token));
        Assert.False(inFlight.IsCompleted);
        release.TrySetResult();
        Assert.False((await inFlight.WaitAsync(TimeSpan.FromSeconds(10), Token)).IsError);
        var called = reference.CalledTools.Count;
        Assert.Contains("nothing was sent", await ExecuteToolAsync(bob), StringComparison.Ordinal);
        Assert.Equal(called, reference.CalledTools.Count);
        Assert.Equal("[]", await RunToolsAsync());
        var view = await SelectionAsync(aliceClient, conversation.Id);
        var shown = view.GetProperty("servers").EnumerateArray().Single();
        Assert.Equal(("disabled", true), (shown.GetProperty("status").GetString(), shown.GetProperty("enabled").GetBoolean()));
        Assert.False(shown.GetProperty("removed").GetBoolean());
        Assert.Contains("switched this MCP server off", shown.GetProperty("tools").EnumerateArray().First(tool => tool.GetProperty("name").GetString() == "echo").GetProperty("unavailableReason").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, view.GetProperty("totals").GetProperty("enabledTools").GetInt32());
        McpWireContract.Conflict(await JsonAsync(await bobClient.PutAsJsonAsync($"/api/conversations/{bobConversation.Id}/mcp",
            new { servers = new[] { new { serverId = id, enabled = true } } }, Token), HttpStatusCode.Conflict), "server_disabled");
        // The Administrator's view of a server that is off: disabled, with no failure, because its last discovery connected.
        var offView = await JsonAsync(await adminClient.GetAsync($"/api/mcp/servers/{id}", Token), HttpStatusCode.OK);
        Assert.Equal(("disabled", JsonValueKind.Null), (offView.GetProperty("status").GetString(), offView.GetProperty("lastError").ValueKind));
        // Switching off always works. A conversation started meanwhile has the server by default, as any other, and nothing of it.
        Assert.Equal(HttpStatusCode.OK, (await bobClient.PutAsJsonAsync($"/api/conversations/{bobConversation.Id}/mcp",
            new { servers = new[] { new { serverId = id, enabled = false } } }, Token)).StatusCode);
        var created = await PostgresTestSupport.CreateConversation(bobClient);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM mcp_conversation_servers WHERE conversation_id=@c", ("c", created.Id)));
        Assert.Equal("[]", await ScalarAsync<string>("SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", bob.Id), ("c", created.Id)));
        Assert.Equal(HttpStatusCode.Conflict, (await aliceClient.GetAsync($"/api/conversations/{conversation.Id}/mcp/resources?serverId={id}", Token)).StatusCode);
        Assert.Equal(privateRows, await PrivateRowsAsync());

        // Enabling again restores it as selected.
        config = (await store.GetConfigAsync(id, Token))!;
        await JsonAsync(await adminClient.PutAsJsonAsync($"/api/mcp/servers/{id}", new { expectedRevision = config.Revision, enabled = true, credential = new { action = "keep" } }), HttpStatusCode.OK);
        Assert.Contains("shared__echo", await RunToolsAsync(), StringComparison.Ordinal);
        config = (await store.GetConfigAsync(id, Token))!;

        // Remove: the same fence, the credential and configuration gone, a tombstone left, and no private row touched.
        await JsonAsync(await adminClient.DeleteAsync($"/api/mcp/servers/{id}?expectedRevision={config.Revision}", Token), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync($"/api/mcp/servers/{id}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.DeleteAsync($"/api/mcp/servers/{id}", Token)).StatusCode);
        var listed = await JsonAsync(await adminClient.GetAsync("/api/mcp/servers", Token), HttpStatusCode.OK);
        McpWireContract.ServerList(listed);
        Assert.Empty(listed.GetProperty("servers").EnumerateArray());
        Assert.Equal(privateRows, await PrivateRowsAsync());
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM mcp_credentials WHERE server_id=@id", ("id", id)));
        Assert.DoesNotContain(reference.Url.Authority, await ScalarAsync<string>("SELECT row_to_json(s)::text FROM mcp_servers s WHERE id=@id", ("id", id)), StringComparison.Ordinal);
        Assert.Contains("was removed", await ExecuteToolAsync(alice), StringComparison.Ordinal);
        Assert.Equal("[]", await RunToolsAsync());
        // A conversation that has it on says so; one that does not never hears of it.
        var stranded = (await SelectionAsync(aliceClient, conversation.Id)).GetProperty("servers").EnumerateArray().Single();
        Assert.Equal(("shared", "disabled", true, true), (stranded.GetProperty("name").GetString(), stranded.GetProperty("status").GetString(),
            stranded.GetProperty("enabled").GetBoolean(), stranded.GetProperty("removed").GetBoolean()));
        Assert.Contains("removed", stranded.GetProperty("lastError").GetString(), StringComparison.Ordinal);
        Assert.Empty((await SelectionAsync(bobClient, bobConversation.Id)).GetProperty("servers").EnumerateArray());
        Assert.Equal(HttpStatusCode.Conflict, (await aliceClient.PutAsJsonAsync($"/api/conversations/{conversation.Id}/mcp",
            new { servers = new[] { new { serverId = id, tools = new[] { new { name = "echo", enabled = true } } } } }, Token)).StatusCode);
        // The run's catalogue still rebuilds from the immutable definitions.
        await using (var scope = await OwnerDb.ScopeAsync(Cs, alice.Id, Token))
            Assert.Contains((await McpRunCatalog.LoadAsync(scope.Connection, scope.Transaction, alice.Id, conversation.Id, run, Token)).Tools,
                tool => tool.Name == "shared__echo");

        // The name is free for a new server, a different identity: old selections do not attach to it.
        var replacement = await ServerAsync(adminClient, reference.Url);
        Assert.NotEqual(id, replacement);
        await TestAsync(adminClient, replacement);
        Assert.Equal("[]", await RunToolsAsync());

        // Alice's removal is her private rows alone; a shared server outlives its creator too.
        await PostgresTestSupport.DeleteUsers(Cs, admin.Id);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM mcp_servers WHERE id=@id", ("id", replacement)));
    }

    // A per-account server (docs/mcp.md#per-account-credentials): the account signing in for itself is a consuming owner,
    // who is never given the server's address. A sign-in that fails must not name it either, in the answer to the
    // start or in the account's own view afterwards. (The protected-resource document here names another resource,
    // which the client refuses with a message that quotes both addresses.)
    [PostgreSqlFact]
    public async Task AnAccountsOwnSignInFailureNeverNamesTheServersAddress()
    {
        var admin = await AccountAsync("signin-admin", AccountRoles.Administrator);
        var alice = await AccountAsync("signin-alice", AccountRoles.User);
        await using var authorization = await McpOAuthAuthorizationServer.StartAsync();
        await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026,
            configure: app => authorization.Protect(app, () => new Uri("https://another-resource.example/mcp"), null));
        await using var factory = Host([admin, alice]);
        using var adminClient = ClientOf(factory, admin);
        using var aliceClient = ClientOf(factory, alice);
        var created = await JsonAsync(await adminClient.PostAsJsonAsync("/api/mcp/servers", new
        {
            name = "wrongresource",
            url = reference.Url.AbsoluteUri,
            authKind = "oauth",
            credentialMode = "per_account",
            allowPrivateNetwork = true,
            connectTimeoutSeconds = 10
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();

        using var started = await aliceClient.PostAsJsonAsync($"/api/account/mcp-credentials/{id}/oauth/start", new { }, Token);
        var answer = await started.Content.ReadAsStringAsync(Token);
        // The connection ended before the browser step: the answer is the connection's failure, not an unexpected error.
        Assert.True(started.StatusCode == HttpStatusCode.BadGateway, $"{(int)started.StatusCode} {answer}");
        Assert.DoesNotContain(reference.Url.Authority, answer, StringComparison.OrdinalIgnoreCase);
        var own = await (await aliceClient.GetAsync("/api/account/mcp-credentials", Token)).Content.ReadAsStringAsync(Token);
        Assert.Contains("wrongresource", own, StringComparison.Ordinal);
        Assert.DoesNotContain(reference.Url.Authority, own, StringComparison.OrdinalIgnoreCase);
        // The failure itself is still told (what happened, without where).
        Assert.Contains("[redacted]", answer + own, StringComparison.Ordinal);
    }
}
