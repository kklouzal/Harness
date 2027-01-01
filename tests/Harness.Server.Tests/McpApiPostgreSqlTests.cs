using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// The MCP API through the real application against in-process MCP servers: registry, write-only
// credentials, pinning and review, selection materialization and locking, /mcp, and every response
// checked against the web's wire contract (McpWireContract).
public sealed class McpApiPostgreSqlTests
{
    private static async Task<(CurrentUser Owner, string ConnectionString)> OwnerAsync(string name)
    {
        var connectionString = InstanceScope.ConnectionString!;
        return (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString,
            $"mcp-{name}-{Guid.NewGuid():N}", "MCP")), connectionString);
    }

    private static JsonElement ToolNamed(JsonElement[] tools, string name) => tools.Single(tool => tool.GetProperty("name").GetString() == name);

    [PostgreSqlFact]
    public async Task RegistryCredentialsPinningAndReviewMatchTheWireContract()
    {
        var (owner, connectionString) = await OwnerAsync("registry");
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, instructions: "Search first.");
        var longName = new string('l', 80);
        reference.Tools =
        [
            McpReferenceServer.Tool("search", readOnly: true),
            McpReferenceServer.Tool("a.b"),
            McpReferenceServer.Tool("a_b"),
            McpReferenceServer.Tool(longName),
            McpReferenceServer.Tool("broken", """{"type":"object","properties":{"x":{"$ref":"https://example.test/s.json"}}}""")
        ];
        const string token = "tok-secret-123456";
        try
        {
            await using var factory = ApiFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var body = new
            {
                name = "ref",
                url = reference.Url.AbsoluteUri,
                transport = "auto",
                authKind = "bearer",
                allowPrivateNetwork = true,
                trustAnnotations = true,
                defaultEnabled = false,
                connectTimeoutSeconds = 10,
                callTimeoutSeconds = 60,
                resultModelBytes = 32_768,
                credential = new { action = "replace", token }
            };
            using var createdResponse = await client.PostAsJsonAsync("/api/mcp/servers", body);
            var createdText = await createdResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
            Assert.DoesNotContain(token, createdText, StringComparison.Ordinal);
            var created = JsonDocument.Parse(createdText).RootElement;
            McpWireContract.Server(created);
            Assert.Equal((true, 0), (created.GetProperty("credential").GetProperty("configured").GetBoolean(),
                created.GetProperty("credential").GetProperty("headerNames").GetArrayLength()));
            Assert.Equal(JsonValueKind.Null, created.GetProperty("status").ValueKind);
            var id = created.GetProperty("id").GetGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT ciphertext FROM mcp_credentials WHERE server_id=@id", connection);
                command.Parameters.AddWithValue("id", id);
                var ciphertext = (byte[])(await command.ExecuteScalarAsync())!;
                Assert.Equal(-1, ciphertext.AsSpan().IndexOf(Encoding.ASCII.GetBytes(token)));
            }

            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", body), HttpStatusCode.Conflict), "name_conflict");
            foreach (var (invalid, field) in new (object Body, string? Field)[]
            {
                (body with { url = reference.Url.AbsoluteUri, allowPrivateNetwork = false, name = "plain" }, "url"),
                (body with { name = "Bad_Name" }, "name"),
                (body with { name = "other", credential = new { action = "replace", token = "has space" } }, "credential.token"),
                (body with { name = "other", callTimeoutSeconds = 901 }, "callTimeoutSeconds"),
                (new { name = "other", url = "https://mcp.example/", bogus = true }, "bogus"),
                (new { name = "other", url = "https://mcp.example/", authKind = "headers", credential = new { action = "replace", headers = new Dictionary<string, string> { ["Host"] = "x" } } }, "credential.headers")
            })
                McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", invalid), HttpStatusCode.BadRequest), field);
            McpWireContract.BadRequest(await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}",
                new { expectedRevision = 1, url = reference.Url.AbsoluteUri }), HttpStatusCode.BadRequest), "credential");
            McpWireContract.Conflict(await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}",
                new { expectedRevision = 7, credential = new { action = "keep" } }), HttpStatusCode.Conflict), "revision_conflict");
            McpWireContract.BadRequest(await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}",
                new { expectedRevision = 1, name = "renamed", credential = new { action = "keep" } }), HttpStatusCode.BadRequest), "name");

            // Test connects now: status, era, server info, instructions and the pinned tools.
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test",
                new { expectedRevision = 9 }), HttpStatusCode.Conflict));
            int Listings() => reference.Methods.Count(method => method == "tools/list");
            var listings = Listings();
            var tested = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }), HttpStatusCode.OK);
            McpWireContract.ConnectionResult(tested, id);
            Assert.Equal(JsonValueKind.Null, tested.GetProperty("error").ValueKind);
            // The new connection lists its five tools once (three pages of two), as it is installed.
            Assert.Equal(3, Listings() - listings);
            var server = tested.GetProperty("server");
            Assert.Equal(("connected", "2025-11-25", "reference-November2025", "Search first."),
                (server.GetProperty("status").GetString(), server.GetProperty("protocolEra").GetString(),
                 server.GetProperty("serverInfo").GetProperty("name").GetString(), server.GetProperty("instructions").GetString()));
            Assert.Contains(reference.RequestHeaders, headers => headers.Authorization.ToString() == "Bearer " + token);
            var tools = tested.GetProperty("tools").EnumerateArray().ToArray();
            Assert.True(ToolNamed(tools, "search").GetProperty("readOnly").GetBoolean()); // trusted readOnlyHint
            var collision = new[] { ToolNamed(tools, "a.b"), ToolNamed(tools, "a_b") };
            Assert.Single(collision, tool => tool.GetProperty("schemaError").ValueKind == JsonValueKind.Null);
            Assert.Contains("Name collision", collision.Single(tool => tool.GetProperty("schemaError").ValueKind != JsonValueKind.Null)
                .GetProperty("schemaError").GetString(), StringComparison.Ordinal);
            var bounded = ToolNamed(tools, longName).GetProperty("harnessName").GetString()!;
            Assert.Equal(50, bounded.Length);
            var broken = ToolNamed(tools, "broken");
            Assert.Contains("remote reference", broken.GetProperty("schemaError").GetString(), StringComparison.Ordinal);
            Assert.Equal("https://example.test/s.json",
                broken.GetProperty("inputSchema").GetProperty("properties").GetProperty("x").GetProperty("$ref").GetString());
            Assert.All(tools, tool => Assert.False(tool.GetProperty("defaultEnabled").GetBoolean()));

            // A changed definition is held for review; the pinned one stays.
            reference.Tools = [McpReferenceServer.Tool("search", description: "Version two.", readOnly: true), .. reference.Tools.Skip(1)];
            var refreshed = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/refresh",
                new { expectedRevision = 1 }), HttpStatusCode.OK);
            McpWireContract.ConnectionResult(refreshed, id);
            var search = ToolNamed(refreshed.GetProperty("tools").EnumerateArray().ToArray(), "search");
            Assert.Equal("Tool search.", search.GetProperty("description").GetString());
            Assert.Equal("Version two.", search.GetProperty("pendingDefinition").GetProperty("description").GetString());
            var reviewed = search.GetProperty("pendingSha256").GetString()!;
            reference.Tools = [McpReferenceServer.Tool("search", description: "Version three.", readOnly: true), .. reference.Tools.Skip(1)];
            await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/refresh", new { expectedRevision = 1 }), HttpStatusCode.OK);
            // The pending definition changed after it was reviewed: the old review cannot approve it.
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/tools/search/approve",
                new { pendingSha256 = reviewed }), HttpStatusCode.Conflict));
            var current = ToolNamed(McpWireContract.ToolList(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/tools"),
                HttpStatusCode.OK)), "search").GetProperty("pendingSha256").GetString();
            var approved = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/tools/search/approve",
                new { pendingSha256 = current }), HttpStatusCode.OK);
            McpWireContract.Tool(approved);
            Assert.Equal(("Version three.", JsonValueKind.Null), (approved.GetProperty("description").GetString(),
                approved.GetProperty("pendingDefinition").ValueKind));
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/tools/search/approve",
                new { pendingSha256 = current }), HttpStatusCode.Conflict));

            // Removed tools stay listed with removedAt; toggles return the tool.
            reference.Tools = reference.Tools.Where(tool => tool.Name != "a_b").ToArray();
            var removed = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/refresh", new { expectedRevision = 1 }), HttpStatusCode.OK);
            Assert.NotEqual(JsonValueKind.Null, ToolNamed(removed.GetProperty("tools").EnumerateArray().ToArray(), "a_b")
                .GetProperty("removedAt").ValueKind);
            var toggled = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}/tools/{Uri.EscapeDataString("a.b")}",
                new { defaultEnabled = true }), HttpStatusCode.OK);
            McpWireContract.Tool(toggled);
            Assert.True(toggled.GetProperty("defaultEnabled").GetBoolean());

            // A legacy session's list-change notification queues the review without a manual refresh.
            reference.Tools = [.. reference.Tools, McpReferenceServer.Tool("added_later")];
            await reference.NotifyToolsChangedAsync();
            await TestWait.UntilAsync(async () => (await client.GetStringAsync($"/api/mcp/servers/{id}/tools")).Contains("added_later"));

            // Credentials change only by action; switching to none removes them.
            var none = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = 1,
                url = reference.Url.AbsoluteUri,
                authKind = "none",
                credential = new { action = "remove" }
            }), HttpStatusCode.OK);
            McpWireContract.Server(none);
            Assert.False(none.GetProperty("credential").GetProperty("configured").GetBoolean());
            var headers = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = 2,
                authKind = "headers",
                credential = new { action = "replace", headers = new Dictionary<string, string> { ["X-Api-Key"] = "header-secret-1" } }
            }), HttpStatusCode.OK);
            McpWireContract.Server(headers);
            Assert.Equal("X-Api-Key", Assert.Single(headers.GetProperty("credential").GetProperty("headerNames").EnumerateArray()).GetString());
            Assert.DoesNotContain("header-secret-1", headers.GetRawText(), StringComparison.Ordinal);
            McpWireContract.ServerList(await JsonAsync(await client.GetAsync("/api/mcp/servers"), HttpStatusCode.OK));

            // An unreachable server reports a failure through the same shape.
            var downBody = new { name = "down", url = "http://127.0.0.1:9/mcp", allowPrivateNetwork = true, connectTimeoutSeconds = 2 };
            var down = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", downBody), HttpStatusCode.Created);
            var failed = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{down.GetProperty("id").GetGuid()}/test",
                new { expectedRevision = 1 }), HttpStatusCode.OK);
            McpWireContract.ConnectionResult(failed, down.GetProperty("id").GetGuid());
            Assert.Equal("failed", failed.GetProperty("server").GetProperty("status").GetString());
            Assert.False(string.IsNullOrEmpty(failed.GetProperty("server").GetProperty("lastError").GetString()));
            // The answer says why the attempt failed, not only the status it left.
            Assert.Contains("down", failed.GetProperty("error").GetString(), StringComparison.Ordinal);
            // A server that is off can still be tested: it stays disabled, and its error is that attempt's failure
            // (not the notice consuming owners get), so the Administrator sees what the test found.
            var downId = down.GetProperty("id").GetGuid();
            var off = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{downId}",
                new { expectedRevision = 1, enabled = false, credential = new { action = "keep" } }), HttpStatusCode.OK);
            Assert.Equal("disabled", off.GetProperty("status").GetString());
            var offTested = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{downId}/test", new { expectedRevision = 2 }), HttpStatusCode.OK);
            McpWireContract.ConnectionResult(offTested, downId);
            Assert.Equal("disabled", offTested.GetProperty("server").GetProperty("status").GetString());
            Assert.Equal(failed.GetProperty("server").GetProperty("lastError").GetString(), offTested.GetProperty("server").GetProperty("lastError").GetString());
            Assert.DoesNotContain("An Administrator switched", offTested.GetProperty("server").GetProperty("lastError").GetString(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(offTested.GetProperty("error").GetString()));
            // The failure was the old address's: another address starts without it.
            var moved = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{downId}",
                new { expectedRevision = 2, url = "http://127.0.0.1:10/mcp", credential = new { action = "keep" } }), HttpStatusCode.OK);
            Assert.Equal(JsonValueKind.Null, moved.GetProperty("lastError").ValueKind);
            using (var halved = new StringContent("""{"name":"\ud83d","url":"https://a.example/"}""", System.Text.Encoding.UTF8, "application/json"))
                McpWireContract.BadRequest(await JsonAsync(await client.PostAsync("/api/mcp/servers", halved), HttpStatusCode.BadRequest), null);

            McpWireContract.Conflict(await JsonAsync(await client.DeleteAsync($"/api/mcp/servers/{id}?expectedRevision=1"), HttpStatusCode.Conflict));
            await JsonAsync(await client.DeleteAsync($"/api/mcp/servers/{id}?expectedRevision=3"), HttpStatusCode.NoContent);
            await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.NotFound);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task SelectionsMaterializeFromDefaultsAtCreationAndLockDuringWork()
    {
        var (owner, connectionString) = await OwnerAsync("selection");
        await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026);
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("other")];
        try
        {
            await using var factory = ApiFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var existing = await PostgresTestSupport.CreateConversation(client);
            var server = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "ref",
                url = reference.Url.AbsoluteUri,
                allowPrivateNetwork = true,
                defaultEnabled = true
            }), HttpStatusCode.Created);
            var id = server.GetProperty("id").GetGuid();
            // Nothing is listed before an Administrator's Test or Refresh, and a consuming reconnect lists nothing (ledger MM3),
            // so /mcp names what does.
            var unlisted = (await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{existing.Id}/commands",
                new { name = "mcp", arguments = "tools ref", requestId = Guid.NewGuid().ToString() }), HttpStatusCode.OK)).GetProperty("message").GetString();
            Assert.Contains("An Administrator lists them with Test or Refresh", unlisted, StringComparison.Ordinal);
            Assert.DoesNotContain("/mcp reconnect", unlisted, StringComparison.Ordinal);
            await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }), HttpStatusCode.OK);
            await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}/tools/echo", new { defaultEnabled = true }), HttpStatusCode.OK);

            async Task<JsonElement> SelectionAsync(Guid conversation)
            {
                var view = await JsonAsync(await client.GetAsync($"/api/conversations/{conversation}/mcp"), HttpStatusCode.OK);
                McpWireContract.Selection(view);
                return view;
            }
            (bool Server, bool Echo, bool Other) Enabled(JsonElement view)
            {
                var entry = Assert.Single(view.GetProperty("servers").EnumerateArray());
                var tools = entry.GetProperty("tools").EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!,
                    tool => tool.GetProperty("enabled").GetBoolean());
                return (entry.GetProperty("enabled").GetBoolean(), tools["echo"], tools["other"]);
            }

            // Web creation path: materialized from the defaults.
            var created = await PostgresTestSupport.CreateConversation(client);
            var createdView = await SelectionAsync(created.Id);
            Assert.Equal((true, true, false), Enabled(createdView));
            Assert.Equal(1, createdView.GetProperty("totals").GetProperty("enabledTools").GetInt32());
            Assert.False(createdView.GetProperty("readOnly").GetBoolean());
            // A conversation that existed before the server: nothing is on.
            Assert.Equal((false, false, false), Enabled(await SelectionAsync(existing.Id)));
            // Any other creation path (channel routing, cron, projects) inserts the row the same way.
            var raw = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO conversations(id, owner_user_id, agent_id, title) VALUES(@id, @owner, @agent, 'Raw')", connection);
                insert.Parameters.AddWithValue("id", raw);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("agent", created.AgentId);
                await insert.ExecuteNonQueryAsync();
            }
            Assert.Equal((true, true, false), Enabled(await SelectionAsync(raw)));
            // The /new command path.
            var fresh = await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{created.Id}/commands",
                new { name = "new", arguments = (string?)null, requestId = Guid.NewGuid().ToString() }), HttpStatusCode.Created);
            Assert.Equal((true, true, false), Enabled(await SelectionAsync(fresh.GetProperty("conversation").GetProperty("id").GetGuid())));
            // Later default changes never touch existing conversations.
            await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = 1,
                defaultEnabled = false,
                credential = new { action = "keep" }
            }), HttpStatusCode.OK);
            Assert.Equal((true, true, false), Enabled(await SelectionAsync(created.Id)));
            Assert.Equal((false, false, false), Enabled(await SelectionAsync((await PostgresTestSupport.CreateConversation(client)).Id)));

            // Partial updates; unknown tools name the field.
            var updated = await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{existing.Id}/mcp", new
            {
                servers = new[] { new { serverId = id, enabled = true, tools = new[] { new { name = "echo", enabled = true } } } }
            }), HttpStatusCode.OK);
            McpWireContract.Selection(updated);
            Assert.Equal((true, true, false), Enabled(updated));
            McpWireContract.BadRequest(await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{existing.Id}/mcp", new
            {
                servers = new[] { new { serverId = id, enabled = true, tools = new[] { new { name = "missing", enabled = true } } } }
            }), HttpStatusCode.BadRequest), "servers");
            McpWireContract.BadRequest(await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{existing.Id}/mcp", new
            {
                servers = new[] { new { serverId = "x" } }
            }), HttpStatusCode.BadRequest), "servers[0].serverId");

            // /mcp: list, switch, reply shape.
            var listed = await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{existing.Id}/commands",
                new { name = "mcp", arguments = (string?)null, requestId = Guid.NewGuid().ToString() }), HttpStatusCode.OK);
            Assert.Equal("mcp", listed.GetProperty("command").GetString());
            Assert.Contains("ref — on", listed.GetProperty("message").GetString(), StringComparison.Ordinal);
            // Token estimates read as in the panel ("~3.1k tokens"), not as a raw count.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var estimate = new NpgsqlCommand("UPDATE mcp_server_tools SET token_estimate=1570 WHERE server_id=@server", connection);
                estimate.Parameters.AddWithValue("server", id);
                await estimate.ExecuteNonQueryAsync();
            }
            var enabledTools = (await SelectionAsync(existing.Id)).GetProperty("totals").GetProperty("enabledTools").GetInt32();
            Assert.True(enabledTools > 0);
            var relisted = (await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{existing.Id}/commands",
                new { name = "mcp", arguments = (string?)null, requestId = Guid.NewGuid().ToString() }), HttpStatusCode.OK)).GetProperty("message").GetString();
            Assert.Contains($", {McpCommands.ApproximateTokens(1570 * enabledTools)}", relisted, StringComparison.Ordinal);
            Assert.DoesNotContain($"~{1570 * enabledTools} tokens", relisted, StringComparison.Ordinal);
            var switched = await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{existing.Id}/commands",
                new { name = "mcp", arguments = "tool ref other on", requestId = Guid.NewGuid().ToString() }), HttpStatusCode.OK);
            Assert.Equal("mcp", switched.GetProperty("command").GetString());
            Assert.Equal((true, true, true), Enabled(await SelectionAsync(existing.Id)));

            // A running agent does not lock the selection, for the API and /mcp alike, and both say when a new tool reaches it.
            Assert.Equal("next_turn", (await SelectionAsync(existing.Id)).GetProperty("newToolsAt").GetString());
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var queue = new NpgsqlCommand(
                    "INSERT INTO runs(id, owner_user_id, conversation_id, status, started_at) VALUES(gen_random_uuid(), @owner, @conversation, 'running', clock_timestamp())", connection);
                queue.Parameters.AddWithValue("owner", owner.Id);
                queue.Parameters.AddWithValue("conversation", existing.Id);
                await queue.ExecuteNonQueryAsync();
            }
            var during = await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{existing.Id}/mcp", new
            {
                servers = new[] { new { serverId = id, enabled = false } }
            }), HttpStatusCode.OK);
            McpWireContract.Selection(during);
            Assert.Equal("next_step", during.GetProperty("newToolsAt").GetString());
            async Task<string> CommandAsync(string arguments) => (await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{existing.Id}/commands",
                new { name = "mcp", arguments, requestId = Guid.NewGuid().ToString() }), HttpStatusCode.OK)).GetProperty("message").GetString()!;
            Assert.Contains("the running agent gets it at its next step", await CommandAsync("on ref"), StringComparison.Ordinal);
            Assert.Contains("calls are refused from now on", await CommandAsync("tool ref other off"), StringComparison.Ordinal);
            Assert.Equal((true, true, false), Enabled(await SelectionAsync(existing.Id)));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    // One switch per server, in a conversation that is older than the server and so has none of its tools on. What the next run is
    // offered is what harness_mcp_run_tools reads when it is claimed, for every provider.
    [PostgreSqlTheory]
    [InlineData("ordinary")]
    [InlineData("project")]
    [InlineData("channel")]
    public async Task ASwitchedOnServerBringsItsToolsAndASwitchedOffOneOffersNothing(string kind)
    {
        var (owner, connectionString) = await OwnerAsync("switch");
        await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026);
        reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("other")];
        try
        {
            await using var factory = ApiFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            async Task<string?> SqlAsync(string sql, Guid? server = null)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                command.Parameters.AddWithValue("agent", conversation.AgentId);
                if (server is { } id) command.Parameters.AddWithValue("server", id);
                return await command.ExecuteScalarAsync() as string;
            }
            if (kind == "project")
                await SqlAsync("""
                    INSERT INTO projects(id,owner_user_id,name,default_branch,state,main_commit)
                        VALUES(gen_random_uuid(),@owner,'Project','main','ready',repeat('a',40));
                    INSERT INTO project_branches(conversation_id,project_id,owner_user_id,agent_id,branch_name,base_commit,worktree_state)
                        SELECT @conversation,id,@owner,@agent,'harness/work-12345678',repeat('a',40),'pending' FROM projects WHERE owner_user_id=@owner;
                    INSERT INTO coding_conversations(conversation_id,owner_user_id,project_id)
                        SELECT @conversation,@owner,id FROM projects WHERE owner_user_id=@owner
                    """);
            if (kind == "channel")
                await SqlAsync("""
                    WITH account AS (INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                        VALUES(gen_random_uuid(),@owner,'Account','cloak','{}','authenticated',TRUE) RETURNING id)
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id)
                        SELECT gen_random_uuid(),@owner,account.id,@agent,@conversation,'Room','group','server','room' FROM account
                    """);
            Task<string?> OfferedAsync() => SqlAsync("""
                SELECT string_agg(tool->>'tool_name', ',' ORDER BY tool->>'tool_name')
                FROM jsonb_array_elements(harness_mcp_run_tools(@owner, @conversation)) tool
                """);

            var added = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers",
                new { name = "ref", url = reference.Url.AbsoluteUri, allowPrivateNetwork = true }), HttpStatusCode.Created);
            var id = added.GetProperty("id").GetGuid();
            await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }), HttpStatusCode.OK);
            Assert.Null(await OfferedAsync());
            async Task SwitchAsync(bool on)
            {
                var view = await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/mcp",
                    new { servers = new[] { new { serverId = id, enabled = on } } }), HttpStatusCode.OK);
                McpWireContract.Selection(view);
                Assert.Equal(on, Assert.Single(view.GetProperty("servers").EnumerateArray()).GetProperty("enabled").GetBoolean());
            }

            // No tool is on by default: all come on with the server.
            await SwitchAsync(true);
            Assert.Equal("echo,other", await OfferedAsync());
            await SwitchAsync(false);
            Assert.Null(await OfferedAsync());
            // What the conversation chose stays through off and on.
            await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/mcp",
                new { servers = new[] { new { serverId = id, tools = new[] { new { name = "echo", enabled = false } } } } }), HttpStatusCode.OK);
            await SwitchAsync(true);
            Assert.Equal("other", await OfferedAsync());
            // A change that names tools, the dialog's, is taken as it is: a server without tools.
            await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/mcp",
                new { servers = new[] { new { serverId = id, enabled = true, tools = new[] { new { name = "other", enabled = false } } } } }), HttpStatusCode.OK);
            Assert.Null(await OfferedAsync());
            // The tools on by default come on, once there are some; /mcp does the same.
            await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}/tools/echo", new { defaultEnabled = true }), HttpStatusCode.OK);
            await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/commands",
                new { name = "mcp", arguments = "on ref", requestId = Guid.NewGuid().ToString() }), HttpStatusCode.OK);
            Assert.Equal("echo", await OfferedAsync());
            // A tool that the server took away is nobody's choice any more: the switch brings what there is.
            reference.Tools = [McpReferenceServer.Tool("other")];
            await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/refresh", new { expectedRevision = 1 }), HttpStatusCode.OK);
            Assert.Null(await OfferedAsync());
            await SwitchAsync(true);
            Assert.Equal("other", await OfferedAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task StalledListingsAndStaleConfigurationsNeitherHoldNorLeakAConnection()
    {
        var (owner, connectionString) = await OwnerAsync("stale");
        var stall = 0;
        var closed = new ConcurrentQueue<string>();
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, configure: app => app.Use(async (context, next) =>
        {
            // The SDK ends a 2025-11-25 session with DELETE when the connection is disposed.
            if (HttpMethods.IsDelete(context.Request.Method)) closed.Enqueue(context.Request.Headers["Mcp-Session-Id"].ToString());
            if (Volatile.Read(ref stall) == 1 && HttpMethods.IsPost(context.Request.Method))
            {
                context.Request.EnableBuffering();
                using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
                var body = await reader.ReadToEndAsync(context.RequestAborted);
                context.Request.Body.Position = 0;
                if (body.Contains("\"tools/list\"", StringComparison.Ordinal))
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(60), context.RequestAborted); }
                    catch (OperationCanceledException) { return; }
                }
            }
            await next(context);
        }));
        reference.Tools = [McpReferenceServer.Tool("one")];
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = ApiFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var created = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
            {
                name = "stale",
                url = reference.Url.AbsoluteUri,
                allowPrivateNetwork = true,
                connectTimeoutSeconds = 2
            }), HttpStatusCode.Created);
            var id = created.GetProperty("id").GetGuid();
            var store = factory.Services.GetRequiredService<McpStore>();
            var connections = factory.Services.GetRequiredService<McpConnectionManager>();
            var first = (await store.GetConfigAsync(id, token))!;

            // A server that answers initialize and then stalls its listing fails within the connect
            // timeout, and the connection it opened is closed.
            Volatile.Write(ref stall, 1);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var stalled = await Assert.ThrowsAsync<McpException>(() => connections.TestAsync(first, Guid.Empty, token));
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(30), $"the listing held the connection for {started.Elapsed}");
            Assert.Contains("within 2 s", stalled.Message, StringComparison.Ordinal);
            await TestWait.UntilAsync(() => !closed.IsEmpty);
            Volatile.Write(ref stall, 0);

            await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = 1,
                url = reference.Url.AbsoluteUri,
                allowPrivateNetwork = true,
                connectTimeoutSeconds = 2,
                callTimeoutSeconds = 30,
                credential = new { action = "keep" }
            }), HttpStatusCode.OK);
            var second = (await store.GetConfigAsync(id, token))!;
            Assert.Equal(2, second.Revision);
            int Initializations() => reference.Methods.Count(method => method == "initialize");
            var before = Initializations();
            // A configuration read before the change is refused before anything is sent: its
            // credential and URL may no longer belong together.
            Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<McpException>(() => connections.TestAsync(first, Guid.Empty, token))).Code);
            Assert.Equal(before, Initializations());
            await connections.RefreshAsync(second, Guid.Empty, token);
            var connected = Initializations();
            // Nor does it replace the newer connection, which keeps serving.
            Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<McpException>(() => connections.RefreshAsync(first, Guid.Empty, token))).Code);
            await connections.RefreshAsync(second, Guid.Empty, token);
            Assert.Equal(connected, Initializations());
            Assert.Equal("connected", (await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK)).GetProperty("status").GetString());

            // A definition PostgreSQL cannot store (a NUL character) is skipped with a diagnostic; the
            // rest of the listing is recorded.
            reference.Tools = [McpReferenceServer.Tool("one"), McpReferenceServer.Tool("nul", description: "Reads\0.")];
            var outcome = await connections.RefreshAsync(second, Guid.Empty, token);
            Assert.Contains(outcome.Diagnostics, diagnostic => diagnostic.Contains("'nul'", StringComparison.Ordinal)
                && diagnostic.Contains("NUL", StringComparison.Ordinal));
            var tools = await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/tools"), HttpStatusCode.OK);
            foreach (var tool in tools.GetProperty("tools").EnumerateArray()) McpWireContract.Tool(tool);
            Assert.Equal(["one"], tools.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task FailedConnectsBackOffAndFiveInTenMinutesPauseTheServerUntilReconnected()
    {
        var (owner, connectionString) = await OwnerAsync("backoff");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var store = new McpStore(PostgresTestSupport.Configuration(connectionString, "unused", "unused"),
                new CredentialProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
            var connections = new McpConnectionManager(store, new McpSdkClientFactory(McpHttp.AddressPolicy.Production), clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<McpConnectionManager>.Instance,
                new McpOAuthSettings(Configuration()), new McpOAuthRefreshGates());
            // Nothing listens on the discard port: every attempt is a quick connection failure.
            var row = await store.CreateServerAsync(owner.Id, new("down", "http://127.0.0.1:9/mcp", null, null, true, false, false,
                null, null, null, null), token);
            var server = row.Config;
            async Task<McpException> RefreshAsync() => await Assert.ThrowsAsync<McpException>(() => connections.RefreshAsync(server, Guid.Empty, token));

            Assert.Equal("connect_failed", (await RefreshAsync()).Code);
            // Within the backoff nothing is attempted.
            Assert.Contains("next connection attempt is in 1 s", (await RefreshAsync()).Message, StringComparison.Ordinal);
            foreach (var wait in new[] { 1, 2, 4 })
            {
                clock.Advance(TimeSpan.FromSeconds(wait));
                Assert.Equal("connect_failed", (await RefreshAsync()).Code);
                Assert.Contains($"next connection attempt is in {wait * 2} s", (await RefreshAsync()).Message, StringComparison.Ordinal);
            }
            clock.Advance(TimeSpan.FromSeconds(8));
            await RefreshAsync();
            // The fifth failure within ten minutes pauses the server: no attempt until it is reconnected.
            clock.Advance(TimeSpan.FromHours(1));
            var paused = await RefreshAsync();
            Assert.Equal("server_failed", paused.Code);
            Assert.Contains("/mcp reconnect down", paused.Message, StringComparison.Ordinal);
            Assert.Equal(McpStatus.Failed, connections.Status((await store.GetServerAsync(server.Id, token))!).Status);
            // Reconnect clears the pause and tries again at once.
            Assert.Equal("connect_failed", (await Assert.ThrowsAsync<McpException>(() => connections.TestAsync(server, Guid.Empty, token))).Code);
            Assert.Equal(McpStatus.Error, connections.Status((await store.GetServerAsync(server.Id, token))!).Status);

            // Failures older than ten minutes no longer count toward the pause.
            clock.Advance(TimeSpan.FromMinutes(11));
            foreach (var wait in new[] { 0, 2, 4, 8 })
            {
                clock.Advance(TimeSpan.FromSeconds(wait));
                Assert.Equal("connect_failed", (await RefreshAsync()).Code);
            }
            Assert.Equal(McpStatus.Error, connections.Status((await store.GetServerAsync(server.Id, token))!).Status);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ConfigurationRefusalsNeitherCountAsFailuresNorBackOff()
    {
        var (owner, connectionString) = await OwnerAsync("refusal");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var store = new McpStore(PostgresTestSupport.Configuration(connectionString, "unused", "unused"),
                new CredentialProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
            var connections = new McpConnectionManager(store, new McpSdkClientFactory(McpHttp.AddressPolicy.Production), clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<McpConnectionManager>.Instance,
                new McpOAuthSettings(Configuration()), new McpOAuthRefreshGates());
            var row = await store.CreateServerAsync(owner.Id, new("keyed", "http://127.0.0.1:9/mcp", null, McpAuthKinds.Headers, true, false,
                false, null, null, null, new("replace", new Dictionary<string, string> { ["X-Api-Key"] = "header-secret-2" }, null)), token);
            // The saved credential disappears (as after a failed write): the server cannot be used as configured.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var delete = new NpgsqlCommand("DELETE FROM mcp_credentials WHERE server_id=@id", connection);
                delete.Parameters.AddWithValue("id", row.Config.Id);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
            }
            // More refusals than the failure limit, with no time passing: each one names the configuration
            // problem; none is a backoff or the paused state.
            for (var attempt = 0; attempt <= McpConnectionManager.FailureLimit; attempt++)
            {
                var refused = await Assert.ThrowsAsync<McpException>(() => connections.RefreshAsync(row.Config, Guid.Empty, token));
                Assert.Equal("invalid_credential", refused.Code);
                Assert.Contains("no saved credential", refused.Message, StringComparison.Ordinal);
            }
            var (status, error) = connections.Status((await store.GetServerAsync(row.Config.Id, token))!);
            Assert.Equal(McpStatus.Error, status);
            Assert.Contains("no saved credential", error, StringComparison.Ordinal);
            Assert.Equal("failed", McpStatus.Wire(status));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
