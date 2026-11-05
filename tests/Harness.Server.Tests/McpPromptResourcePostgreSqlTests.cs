using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// MCP prompts as commands and resources through the real application against in-process reference
// servers (docs/mcp.md#prompts, #resources): listing and collisions, availability by conversation
// selection, registry precedence, expansion and its media, resource tools, the picker listing, attach
// staging and completion, each response checked against the web's wire contract (McpWireContract).
[Collection(InstanceScope.Name)]
public sealed class McpPromptResourcePostgreSqlTests
{
    private static async Task<(CurrentUser Owner, string ConnectionString, string Root)> OwnerAsync(string name)
    {
        var connectionString = InstanceScope.ConnectionString!;
        return (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString,
            $"mcp-m3-{name}-{Guid.NewGuid():N}", "MCP M3")), connectionString,
            Directory.CreateTempSubdirectory("harness-mcp-m3-").FullName);
    }

    private static async Task<Guid> ServerAsync(HttpClient client, string name, McpReferenceServer reference)
    {
        var created = await JsonAsync(await client.PostAsJsonAsync("/api/mcp/servers", new
        {
            name,
            url = reference.Url.AbsoluteUri,
            allowPrivateNetwork = true,
            defaultEnabled = false
        }), HttpStatusCode.Created);
        McpWireContract.Server(created);
        var id = created.GetProperty("id").GetGuid();
        var tested = await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/test", new { expectedRevision = 1 }),
            HttpStatusCode.OK);
        McpWireContract.ConnectionResult(tested, id);
        Assert.Equal("connected", tested.GetProperty("server").GetProperty("status").GetString());
        return id;
    }

    private static async Task SelectAsync(HttpClient client, Guid conversation, Guid server, bool enabled, params string[] tools) =>
        McpWireContract.Selection(await JsonAsync(await client.PutAsJsonAsync($"/api/conversations/{conversation}/mcp", new
        {
            servers = new[] { new { serverId = server, enabled, tools = tools.Select(tool => new { name = tool, enabled = true }).ToArray() } }
        }), HttpStatusCode.OK));

    private static async Task<JsonElement[]> CommandsAsync(HttpClient client, Guid conversation, string source = "mcp")
    {
        var listing = await JsonAsync(await client.GetAsync($"/api/commands?conversation_id={conversation}"), HttpStatusCode.OK);
        var commands = listing.GetProperty("commands").EnumerateArray().ToArray();
        foreach (var command in commands) McpWireContract.CommandMcp(command);
        return commands.Where(command => command.GetProperty("source").GetString() == source).ToArray();
    }

    private static Task<HttpResponseMessage> CommandAsync(HttpClient client, Guid conversation, string name, string? arguments = null) =>
        client.PostAsJsonAsync($"/api/conversations/{conversation}/commands", new { name, arguments, requestId = Guid.NewGuid().ToString() });

    private static async Task FinishRunsAsync(string connectionString, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE conversation_id=@conversation AND status IN ('queued','running')",
            connection);
        command.Parameters.AddWithValue("conversation", conversation);
        await command.ExecuteNonQueryAsync();
    }

    // Templates belong to the instance and outlive the account that made one, so the test removes what it adds.
    private static async Task DeleteRefPlainTemplateAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM command_templates WHERE name='ref-plain'", connection);
        await command.ExecuteNonQueryAsync();
    }

    [PostgreSqlFact]
    public async Task PromptsAreCommandsWhereTheirServerIsOnWithPrecedenceCollisionsAndMedia()
    {
        var (owner, connectionString, root) = await OwnerAsync("prompts");
        await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, prompts: true, completions: true);
        await using var rival = await McpReferenceServer.StartAsync(McpEra.July2026, prompts: true);
        reference.Prompts =
        [
            McpReferenceServer.Prompt("review", ("repo", true), ("focus", false)),
            McpReferenceServer.Prompt("plain"),
            McpReferenceServer.Prompt("pic"),
            McpReferenceServer.Prompt("c-d"),
            McpReferenceServer.Prompt("bad", ("has space", true)),
        ];
        rival.Prompts = [McpReferenceServer.Prompt("d")];
        var png = GeneratedImageSanitizerTests.CreatePng(false);
        reference.GetPrompt = (request, _) => ValueTask.FromResult(new GetPromptResult
        {
            Messages = request.Name == "pic"
                ? [new PromptMessage { Role = Role.User, Content = ImageContentBlock.FromBytes(png, "image/png") },
                   new PromptMessage { Role = Role.Assistant, Content = new TextContentBlock { Text = "Described." } }]
                : [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = "Args " + JsonSerializer.Serialize(request.Arguments) } }]
        });
        try
        {
            await using var factory = ApiFactory(connectionString, owner, root);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            // "ref-c" + "d" and "ref" + "c-d" both become /ref-c-d: the first seen keeps it.
            var id = await ServerAsync(client, "ref", reference);
            var rivalId = await ServerAsync(client, "ref-c", rival);

            var server = await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
            McpWireContract.Server(server);
            Assert.Equal((5, true, true, false), (server.GetProperty("promptCount").GetInt32(), server.GetProperty("offerPrompts").GetBoolean(),
                server.GetProperty("capabilities").GetProperty("prompts").GetBoolean(),
                server.GetProperty("capabilities").GetProperty("resources").GetBoolean()));
            Assert.Equal(JsonValueKind.Null, server.GetProperty("resources").ValueKind);
            var prompts = McpWireContract.Prompts(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/prompts"), HttpStatusCode.OK));
            var byName = prompts.ToDictionary(prompt => prompt.GetProperty("name").GetString()!);
            Assert.Equal("ref-review", byName["review"].GetProperty("commandName").GetString());
            Assert.Equal(JsonValueKind.Null, byName["bad"].GetProperty("commandName").ValueKind);
            Assert.Contains("cannot be typed as name=value", byName["bad"].GetProperty("commandError").GetString(), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, byName["c-d"].GetProperty("commandError").ValueKind);
            var rivalPrompt = Assert.Single(McpWireContract.Prompts(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{rivalId}/prompts"),
                HttpStatusCode.OK)));
            Assert.Equal("ref-c-d", rivalPrompt.GetProperty("commandName").GetString());
            Assert.StartsWith("Command name collision: /ref-c-d", rivalPrompt.GetProperty("commandError").GetString(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/mcp/servers/{Guid.NewGuid()}/prompts")).StatusCode);

            // Off in this conversation: no prompt commands, and invoking one is not a command.
            Assert.Empty(await CommandsAsync(client, conversation.Id));
            Assert.Equal("unknown_command", (await JsonAsync(await CommandAsync(client, conversation.Id, "ref-review", "acme"),
                HttpStatusCode.NotFound)).GetProperty("code").GetString());

            await SelectAsync(client, conversation.Id, id, true);
            await SelectAsync(client, conversation.Id, rivalId, true);
            // A global template outranks a prompt; a prompt outranks a workspace file.
            await DeleteRefPlainTemplateAsync(connectionString);
            await JsonAsync(await client.PostAsJsonAsync("/api/command-templates", new { name = "ref-plain", content = "Global plain" }),
                HttpStatusCode.Created);
            var workspace = Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), conversation.AgentId.ToString("D"), ".harness/commands");
            Directory.CreateDirectory(workspace);
            await File.WriteAllTextAsync(Path.Combine(workspace, "ref-pic.md"), "Workspace pic");
            var listing = await JsonAsync(await client.GetAsync($"/api/commands?conversation_id={conversation.Id}"), HttpStatusCode.OK);
            var mcp = (await CommandsAsync(client, conversation.Id)).ToDictionary(command => command.GetProperty("name").GetString()!);
            Assert.Equal(["ref-c-d", "ref-pic", "ref-review"], mcp.Keys.Order(StringComparer.Ordinal));
            var review = mcp["ref-review"];
            Assert.Equal(("ref: Prompt review.", "repo=<…> [focus=<…>]"), (review.GetProperty("description").GetString(),
                review.GetProperty("argumentHint").GetString()));
            Assert.Equal((id, "ref", "review", true), (review.GetProperty("mcp").GetProperty("serverId").GetGuid(),
                review.GetProperty("mcp").GetProperty("serverName").GetString(), review.GetProperty("mcp").GetProperty("prompt").GetString(),
                review.GetProperty("mcp").GetProperty("completions").GetBoolean()));
            Assert.Equal("global", listing.GetProperty("commands").EnumerateArray()
                .Single(command => command.GetProperty("name").GetString() == "ref-plain").GetProperty("source").GetString());
            var diagnostics = listing.GetProperty("diagnostics").EnumerateArray()
                .Select(item => (item.GetProperty("source").GetString(), item.GetProperty("message").GetString()!)).ToArray();
            Assert.Contains(diagnostics, item => item.Item1 == "mcp" && item.Item2.StartsWith("Shadowed by /ref-plain from the global templates", StringComparison.Ordinal));
            Assert.Contains(diagnostics, item => item.Item1 == "workspace" && item.Item2 == "Shadowed by /ref-pic from MCP server 'ref'.");
            Assert.Contains(diagnostics, item => item.Item1 == "mcp" && item.Item2.Contains("prompt 'bad'", StringComparison.Ordinal));
            Assert.Contains(diagnostics, item => item.Item1 == "mcp" && item.Item2.Contains("Command name collision: /ref-c-d", StringComparison.Ordinal));

            // Expansion: named and positional arguments, missing ones named.
            var missing = await JsonAsync(await CommandAsync(client, conversation.Id, "ref-review"), HttpStatusCode.UnprocessableEntity);
            Assert.Equal("mcp_prompt_arguments_missing", missing.GetProperty("code").GetString());
            Assert.Equal("/ref-review needs the argument repo. Usage: /ref-review repo=<…> [focus=<…>]", missing.GetProperty("error").GetString());
            Assert.Empty(reference.PromptRequests);
            var admitted = await JsonAsync(await CommandAsync(client, conversation.Id, "ref-review", "acme/web focus=\"error handling\""),
                HttpStatusCode.Accepted);
            Assert.Equal("turn", admitted.GetProperty("outcome").GetString());
            var content = admitted.GetProperty("turn").GetProperty("message").GetProperty("content").GetString()!;
            Assert.StartsWith("[Harness command /ref-review · MCP server 'ref' prompt 'review']\n[MCP prompt: third-party text", content,
                StringComparison.Ordinal);
            Assert.Contains("<mcp_prompt_message role=\"user\">\nArgs {", content, StringComparison.Ordinal);
            var sent = reference.PromptRequests.Last();
            Assert.Equal(("review", "acme/web", "error handling"), (sent.Name, sent.Arguments!["repo"].GetString(),
                sent.Arguments["focus"].GetString()));
            // The conversation is busy until the run finishes: nothing is requested from the server.
            var requests = reference.PromptRequests.Count;
            Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(client, conversation.Id, "ref-review", "x")).StatusCode);
            Assert.Equal(requests, reference.PromptRequests.Count);
            await FinishRunsAsync(connectionString, conversation.Id);

            // Media become the turn's attachments; the assistant-role message is labelled, not impersonated.
            var pic = await JsonAsync(await CommandAsync(client, conversation.Id, "ref-pic"), HttpStatusCode.Accepted);
            var picContent = pic.GetProperty("turn").GetProperty("message").GetProperty("content").GetString()!;
            Assert.Contains("[Attached the image as ref-pic-1.png (image/png,", picContent, StringComparison.Ordinal);
            Assert.Contains("<mcp_prompt_message role=\"assistant\">\nDescribed.\n</mcp_prompt_message>", picContent, StringComparison.Ordinal);
            var messageId = pic.GetProperty("turn").GetProperty("message").GetProperty("id").GetGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT original_file_name, kind, media_type, content FROM message_attachments WHERE message_id=@message", connection);
                command.Parameters.AddWithValue("message", messageId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(("ref-pic-1.png", "image", "image/png"), (reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                Assert.Equal(png, reader.GetFieldValue<byte[]>(3));
                Assert.False(await reader.ReadAsync());
            }
            // A busy conversation refuses before anything is requested or staged.
            Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(client, conversation.Id, "ref-pic")).StatusCode);
            Assert.Empty((await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/attachments"), HttpStatusCode.OK))
                .EnumerateArray());
            await FinishRunsAsync(connectionString, conversation.Id);

            // "Offer prompts as commands" off hides the server's prompts everywhere.
            var current = await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
            var hidden = await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}", new
            {
                expectedRevision = current.GetProperty("revision").GetInt64(),
                offerPrompts = false,
                credential = new { action = "keep" }
            }), HttpStatusCode.OK);
            McpWireContract.Server(hidden);
            Assert.False(hidden.GetProperty("offerPrompts").GetBoolean());
            Assert.DoesNotContain(await CommandsAsync(client, conversation.Id), command => command.GetProperty("mcp").GetProperty("serverId").GetGuid() == id);
            // The server off: its prompts go too.
            await SelectAsync(client, conversation.Id, rivalId, false);
            Assert.Empty(await CommandsAsync(client, conversation.Id));

            // A prompt the server stops listing is removed at the next refresh.
            reference.Prompts = [McpReferenceServer.Prompt("review", ("repo", true))];
            var refreshed = await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
            await JsonAsync(await client.PostAsJsonAsync($"/api/mcp/servers/{id}/refresh",
                new { expectedRevision = refreshed.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
            var after = McpWireContract.Prompts(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/prompts"), HttpStatusCode.OK));
            Assert.Equal(["review"], after.Where(prompt => prompt.GetProperty("removedAt").ValueKind == JsonValueKind.Null)
                .Select(prompt => prompt.GetProperty("name").GetString()));
            Assert.Equal(1, (await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK)).GetProperty("promptCount").GetInt32());
        }
        finally
        {
            await DeleteRefPlainTemplateAsync(connectionString);
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task ResourcesAreListedAttachedCompletedAndOfferedAsReadOnlyTools()
    {
        var (owner, connectionString, root) = await OwnerAsync("resources");
        await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026, resources: true, completions: true);
        var png = GeneratedImageSanitizerTests.CreatePng(false);
        reference.Resources = Enumerable.Range(1, 3).Select(index => new Resource
        {
            Uri = $"file:///docs/doc{index}.md",
            Name = $"doc{index}",
            MimeType = "text/markdown",
            Size = 10 * index
        }).Append(new Resource { Uri = "file:///img/photo.png", Name = "photo", MimeType = "image/png" }).ToArray();
        reference.ResourceTemplates = [new ResourceTemplate { UriTemplate = "repo://{owner}/{name}{?ref}", Name = "repo" }];
        reference.ReadResource = (uri, _) => ValueTask.FromResult(new ReadResourceResult
        {
            Contents = uri.EndsWith(".png", StringComparison.Ordinal)
                ? [BlobResourceContents.FromBytes(png, uri, "image/png")]
                : [new TextResourceContents { Uri = uri, Text = "# " + uri, MimeType = "text/markdown" }]
        });
        await using var plain = await McpReferenceServer.StartAsync(McpEra.November2025);
        try
        {
            await using var factory = ApiFactory(connectionString, owner, root);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var id = await ServerAsync(client, "res", reference);
            var plainId = await ServerAsync(client, "plain", plain);

            var server = await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}"), HttpStatusCode.OK);
            McpWireContract.Server(server);
            Assert.Equal((4, 1, true), (server.GetProperty("resources").GetProperty("count").GetInt32(),
                server.GetProperty("resources").GetProperty("templateCount").GetInt32(),
                server.GetProperty("resources").GetProperty("complete").GetBoolean()));

            // Harness's resource tools: present while the server offers resources, read-only, off by default.
            var tools = McpWireContract.ToolList(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/tools"), HttpStatusCode.OK));
            var resourceTools = tools.Where(tool => tool.GetProperty("kind").GetString() != "tool")
                .Select(tool => (tool.GetProperty("name").GetString(), tool.GetProperty("harnessName").GetString(),
                    tool.GetProperty("kind").GetString(), tool.GetProperty("readOnly").GetBoolean(), tool.GetProperty("defaultEnabled").GetBoolean()))
                .ToArray();
            Assert.Equal([("harness:list_resources", "res__list_resources", "resource_list", true, false),
                ("harness:read_resource", "res__read_resource", "resource_read", true, false)], resourceTools);
            Assert.DoesNotContain(McpWireContract.ToolList(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{plainId}/tools"),
                HttpStatusCode.OK)), tool => tool.GetProperty("kind").GetString() != "tool");
            McpWireContract.BadRequest(await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}/tools/harness%3Aread_resource",
                new { readOnly = false }), HttpStatusCode.BadRequest), "readOnly");
            await JsonAsync(await client.PutAsJsonAsync($"/api/mcp/servers/{id}/tools/harness%3Aread_resource", new { defaultEnabled = true }),
                HttpStatusCode.OK);

            // The picker needs the server on in this conversation.
            McpWireContract.Conflict(await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/mcp/resources?serverId={id}"),
                HttpStatusCode.Conflict));
            Assert.Equal(HttpStatusCode.NotFound,
                (await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/mcp/resources?serverId={id}")).StatusCode);
            await SelectAsync(client, conversation.Id, id, true, "harness:read_resource");
            await SelectAsync(client, conversation.Id, plainId, true);
            var selection = await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/mcp"), HttpStatusCode.OK);
            McpWireContract.Selection(selection);
            var selected = selection.GetProperty("servers").EnumerateArray().Single(entry => entry.GetProperty("serverId").GetGuid() == id);
            Assert.True(selected.GetProperty("capabilities").GetProperty("resources").GetBoolean());
            Assert.Equal(("resource_read", true), selected.GetProperty("tools").EnumerateArray()
                .Where(tool => tool.GetProperty("name").GetString() == "harness:read_resource")
                .Select(tool => (tool.GetProperty("kind").GetString(), tool.GetProperty("enabled").GetBoolean())).Single());
            McpWireContract.Conflict(await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/mcp/resources?serverId={plainId}"),
                HttpStatusCode.Conflict));

            // Pages of resources and templates, followed by cursor.
            var resources = new List<string>();
            var templates = new List<string>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/mcp/resources?serverId={id}" +
                    (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))), HttpStatusCode.OK);
                McpWireContract.ResourcePage(page, id);
                resources.AddRange(page.GetProperty("resources").EnumerateArray().Select(item => item.GetProperty("uri").GetString()!));
                templates.AddRange(page.GetProperty("templates").EnumerateArray().Select(item =>
                    item.GetProperty("uriTemplate").GetString() + " " + string.Join(",", item.GetProperty("variables").EnumerateArray().Select(name => name.GetString()))));
                cursor = page.GetProperty("nextCursor").GetString();
                pages++;
            } while (cursor is not null && pages < 10);
            Assert.Equal(2, pages);
            Assert.Equal(["file:///docs/doc1.md", "file:///docs/doc2.md", "file:///docs/doc3.md", "file:///img/photo.png"], resources);
            Assert.Equal(["repo://{owner}/{name}{?ref} owner,name,ref"], templates);
            McpWireContract.BadRequest(await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/mcp/resources?serverId={id}&cursor=%25bad"),
                HttpStatusCode.BadRequest), "cursor");

            // Attach: a resource, a filled-in template; each is staged for the next turn like an upload.
            var attached = McpWireContract.Attached(await JsonAsync(await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/mcp/resources/attach", new { serverId = id, uri = "file:///img/photo.png" }),
                HttpStatusCode.Created));
            Assert.Equal(("photo.png", "image", "image/png", (long)png.Length), (attached[0].GetProperty("fileName").GetString(),
                attached[0].GetProperty("kind").GetString(), attached[0].GetProperty("mediaType").GetString(), attached[0].GetProperty("byteLength").GetInt64()));
            var fromTemplate = McpWireContract.Attached(await JsonAsync(await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/mcp/resources/attach",
                new { serverId = id, template = "repo://{owner}/{name}{?ref}", arguments = new Dictionary<string, string> { ["owner"] = "acme", ["name"] = "web app" } }),
                HttpStatusCode.Created));
            Assert.Equal("repo://acme/web%20app", reference.ReadUris.Last());
            Assert.Equal(("web app.md", "text/markdown"), (fromTemplate[0].GetProperty("fileName").GetString(), fromTemplate[0].GetProperty("mediaType").GetString()));
            var staged = (await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/attachments"), HttpStatusCode.OK))
                .EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal([attached[0].GetProperty("id").GetGuid(), fromTemplate[0].GetProperty("id").GetGuid()], staged);
            var stagedPath = Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), conversation.AgentId.ToString("D"),
                attached[0].GetProperty("workspacePath").GetString()!);
            Assert.Equal(png, await File.ReadAllBytesAsync(stagedPath));
            foreach (var (body, field) in new (object Body, string? Field)[]
            {
                (new { serverId = id }, "uri"),
                (new { serverId = id, uri = "x", template = "y" }, "uri"),
                (new { serverId = id, uri = "relative/path" }, "uri"),
                (new { serverId = id, template = "repo://{owner}", arguments = new Dictionary<string, string> { ["other"] = "x" } }, "arguments"),
                (new { serverId = id, template = "repo://{owner" }, "template"),
                (new { serverId = "nope", uri = "file:///a" }, "serverId"),
            })
                McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/mcp/resources/attach", body), HttpStatusCode.BadRequest), field);
            // The per-turn staging limit holds; nothing partial is left behind.
            for (var index = 0; index < 4; index++)
                await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/resources/attach",
                    new { serverId = id, uri = $"file:///docs/doc{index}.md" }), HttpStatusCode.Created);
            Assert.Contains("at most 6 files", (await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/resources/attach",
                new { serverId = id, uri = "file:///docs/more.md" }), HttpStatusCode.RequestEntityTooLarge)).GetProperty("error").GetString(),
                StringComparison.Ordinal);
            Assert.Equal(6, (await JsonAsync(await client.GetAsync($"/api/conversations/{conversation.Id}/attachments"), HttpStatusCode.OK)).GetArrayLength());

            // Completion of template variables and its preconditions.
            var completion = McpWireContract.Completion(await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/complete",
                new
                {
                    serverId = id,
                    @ref = new { type = "resource_template", uri = "repo://{owner}/{name}{?ref}" },
                    argument = "name",
                    value = "we",
                    context = new Dictionary<string, string> { ["owner"] = "acme" }
                }), HttpStatusCode.OK));
            Assert.Equal(["we1", "we2", "we3"], completion);
            Assert.Equal("acme", reference.CompleteRequests.Last().Context!.Arguments!["owner"]);
            McpWireContract.Conflict(await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/complete",
                new { serverId = plainId, @ref = new { type = "prompt", name = "x" }, argument = "a", value = "" }), HttpStatusCode.Conflict));
            McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/complete",
                new { serverId = id, @ref = new { type = "tool", name = "x" }, argument = "a", value = "" }), HttpStatusCode.BadRequest), "ref.type");
            McpWireContract.BadRequest(await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/mcp/complete",
                new { serverId = id, @ref = new { type = "prompt", name = "x" }, value = "" }), HttpStatusCode.BadRequest), "argument");

            // A server that stops offering resources loses its resource tools (they stay listed as removed).
            reference.Resources = [];
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT revision FROM mcp_servers WHERE id=@id", connection);
                command.Parameters.AddWithValue("id", id);
                var revision = (long)(await command.ExecuteScalarAsync())!;
                var store = factory.Services.GetRequiredService<McpStore>();
                await store.ReconcileToolsAsync(id, revision, [], TestContext.Current.CancellationToken, McpServerFeatures.None);
            }
            Assert.All(McpWireContract.ToolList(await JsonAsync(await client.GetAsync($"/api/mcp/servers/{id}/tools"), HttpStatusCode.OK))
                .Where(tool => tool.GetProperty("kind").GetString() != "tool"),
                tool => Assert.NotEqual(JsonValueKind.Null, tool.GetProperty("removedAt").ValueKind));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }
}
