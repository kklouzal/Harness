using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// MCP tools through the real run loop (docs/mcp.md): the claim-time snapshot is the run's
// catalogue at generation, admission, counting and maintenance; calls reach the reference server
// only after admission and policies; results and failures become receipts.
public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed class RecordingPolicy : IToolCallPolicy
    {
        internal List<ToolPolicyOperation> Operations { get; } = [];
        public string Name => "recording";
        public ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
            CancellationToken cancellationToken)
        {
            Operations.Add(operation);
            return ValueTask.FromResult(ToolPolicyDecision.Allowed);
        }
    }

    private static async Task<(McpStore Store, McpConnectionManager Connections, McpServerConfig Server)> McpServerAsync(
        Fixture fixture, McpReferenceServer reference, int callTimeoutSeconds = 120, string? name = "ref")
    {
        var store = new McpStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
            new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
        var connections = McpTestServices.Connections(store, new McpSdkClientFactory(McpHttp.AddressPolicy.Production));
        // The registry outlives the fixture's accounts, and this class's servers share one name.
        await McpTestServices.RemoveServerAsync(fixture.ConnectionString, name!);
        var row = await store.CreateServerAsync(fixture.UserId, new(name, reference.Url.AbsoluteUri, null, null, true, false, false,
            null, callTimeoutSeconds, null, null), TestContext.Current.CancellationToken);
        await connections.TestAsync(row.Config, Guid.Empty, TestContext.Current.CancellationToken);
        return (store, connections, (await store.GetConfigAsync(row.Config.Id, TestContext.Current.CancellationToken))!);
    }

    // Selection rows written directly, as a save wrote them before schema 63 (no revision).
    private static async Task EnableAsync(Fixture fixture, Guid serverId, params string[] tools)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled)
            VALUES(@conversation, @owner, @server, TRUE) ON CONFLICT (conversation_id, server_id) DO UPDATE SET enabled=TRUE;
            INSERT INTO mcp_conversation_tools(conversation_id, owner_user_id, server_id, tool_name, enabled)
            SELECT @conversation, @owner, @server, unnest(@tools), TRUE
            ON CONFLICT (conversation_id, server_id, tool_name) DO UPDATE SET enabled=TRUE;
            """, connection);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("tools", tools);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static IEnumerable<string> MessagesText(JsonElement request) =>
        request.GetProperty("messages").EnumerateArray().Select(message => message.TryGetProperty("content", out var content)
            ? content.ValueKind == JsonValueKind.String ? content.GetString()! : content.GetRawText() : "");

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerMcpCases
    {
        [PostgreSqlFact]
        public async Task McpToolsRunFromTheClaimSnapshotWithAdmissionPoliciesAndReceipts()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, instructions: "Prefer echo.");
            reference.Tools = [McpReferenceServer.Tool("echo"), McpReferenceServer.Tool("slow"), McpReferenceServer.Tool("unselected")];
            reference.Call = async (request, _, token) =>
            {
                if (request.Name == "slow") await Task.Delay(TimeSpan.FromSeconds(30), token);
                return new CallToolResult { Content = [new TextContentBlock { Text = "echo:" + request.Arguments!["text"].GetString() }] };
            };
            try
            {
                var (store, connections, server) = await McpServerAsync(fixture, reference, callTimeoutSeconds: 1);
                var selections = new McpSelectionStore(store);
                // Queued work does not lock the selection: its run takes the snapshot at its claim, and a running one takes a change in
                // as docs/mcp.md#changes-during-a-run says (RunWorkerMcpChangeCases).
                Assert.NotNull(await selections.UpdateAsync(fixture.UserId, fixture.ConversationId,
                    [new(server.Id, true, [new("echo", true), new("slow", true)])], (_, _) => (McpStatus.Unknown, null),
                    TestContext.Current.CancellationToken));

                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(fixture.RunId, claim.Id);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var snapshot = new NpgsqlCommand("SELECT mcp_tools::text, mcp_instructions::text FROM runs WHERE id=@run", connection);
                    snapshot.Parameters.AddWithValue("run", claim.Id);
                    await using var reader = await snapshot.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                    Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                    var tools = JsonDocument.Parse(reader.GetString(0)).RootElement;
                    Assert.Equal(["ref__echo", "ref__slow"], tools.EnumerateArray().Select(tool => tool.GetProperty("harness_name").GetString()));
                    Assert.Contains("Prefer echo.", reader.GetString(1), StringComparison.Ordinal);
                }

                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream([
                            FunctionCall(0, "ok", "ref__echo", new { text = "hi" }),
                            FunctionCall(1, "invalid", "ref__echo", new { text = 5 }),
                            FunctionCall(2, "timeout", "ref__slow", new { text = "wait" }),
                            FunctionCall(3, "absent", "ref__unselected", new { text = "x" })]))
                        : Sse(HttpStatusCode.OK, TextStream("Done."));
                }));
                var recording = new RecordingPolicy();
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(), toolPolicy: new([recording]),
                    mcpTools: McpTestServices.Executor(store, connections));

                var advertised = requests[0].GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("function")).Where(function => function.GetProperty("name").GetString()!.StartsWith("ref__"))
                    .ToArray();
                Assert.Equal(["ref__echo", "ref__slow"], advertised.Select(function => function.GetProperty("name").GetString()));
                Assert.StartsWith("[MCP server 'ref'; third-party description]", advertised[0].GetProperty("description").GetString());
                Assert.Contains(MessagesText(requests[0]), text => text.Contains("[MCP server instructions", StringComparison.Ordinal)
                    && text.Contains("<mcp_server name=\"ref\">\nPrefer echo.", StringComparison.Ordinal));
                // Both requests carry the identical catalogue: the run's snapshot.
                Assert.Equal(requests[0].GetProperty("tools").GetRawText(), requests[1].GetProperty("tools").GetRawText());

                var receipts = await ReadReceiptsAsync(fixture);
                Assert.Equal(4, receipts.Length);
                Assert.Equal("succeeded", receipts[0].Status);
                Assert.Contains("echo:hi", receipts[0].Result, StringComparison.Ordinal);
                Assert.Equal("malformed_arguments", receipts[1].Status); // Refused at admission.
                Assert.Contains("Nothing was sent", receipts[1].Result, StringComparison.Ordinal);
                Assert.Equal("execution_failed", receipts[2].Status);
                Assert.Contains("a remote request may have occurred", receipts[2].Result, StringComparison.Ordinal);
                Assert.Contains("\"status\":\"uncertain\"", receipts[2].Result, StringComparison.Ordinal);
                Assert.Equal("malformed_arguments", receipts[3].Status);
                Assert.Contains("unknown tool", receipts[3].Result, StringComparison.Ordinal);
                Assert.Equal(["echo", "slow"], reference.CalledTools);
                // Policies see the MCP identity and the live read-only flag.
                Assert.All(recording.Operations, operation => Assert.Equal(("ref", false), (operation.Mcp!.ServerName, operation.Mcp.ReadOnly)));
                Assert.Equal(2, recording.Operations.Count);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CountingMaintenanceAndFingerprintsReadTheRunSnapshotNotTheLiveSelection()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026, instructions: "Server notes.");
            reference.Tools = [McpReferenceServer.Tool("echo")];
            try
            {
                var token = TestContext.Current.CancellationToken;
                var before = await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, Guid.Empty, token);
                var (store, connections, server) = await McpServerAsync(fixture, reference);
                await EnableAsync(fixture, server.Id, "echo");
                // Without a claimed snapshot the selection has no effect on counting or fingerprints.
                Assert.Equal(before.Fingerprint, (await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, Guid.Empty, token)).Fingerprint);
                Assert.Same(HarnessToolCatalog.All, await ConversationToolCatalog.ResolveAsync(false, fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, token));

                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                McpRunCatalog runCatalog;
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    // A definition stays as the release that pinned it wrote it; the run gets it without what vLLM refuses.
                    await using (var older = new NpgsqlCommand("""
                        UPDATE mcp_tool_definitions SET input_schema='{"type":"object","properties":{"text":
                            {"type":"string","format":"uri","maxLength":2083}}}' WHERE server_id=@server
                        """, connection))
                    {
                        older.Parameters.AddWithValue("server", server.Id);
                        Assert.Equal(1, await older.ExecuteNonQueryAsync(token));
                    }
                    runCatalog = await McpRunCatalog.LoadAsync(connection, null, fixture.UserId, fixture.ConversationId, claim.Id, token);
                    Assert.Contains("Server notes.", await McpRunCatalog.LoadInstructionsAsync(connection, null, fixture.UserId,
                        fixture.ConversationId, null, token), StringComparison.Ordinal);
                }
                var runTools = ConversationToolCatalog.WithMcp(HarnessToolCatalog.ForConversation(false, false), runCatalog);
                Assert.Equal("ref__echo", runTools[^1].Name);
                var text = runTools[^1].InputSchema.GetProperty("properties").GetProperty("text");
                Assert.False(text.TryGetProperty("maxLength", out _));
                Assert.Equal("At most 2083 Unicode characters.", text.GetProperty("description").GetString());
                var counted = await ConversationToolCatalog.ResolveAsync(false, fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, token, claim.Id);
                var latest = await ConversationToolCatalog.ResolveAsync(false, fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, token);
                Assert.True(HarnessToolCatalog.StructurallyEqual(runTools, counted));
                Assert.True(HarnessToolCatalog.StructurallyEqual(runTools, latest));
                var withMcp = await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, Guid.Empty, token, runId: claim.Id);
                Assert.NotEqual(before.Fingerprint, withMcp.Fingerprint);
                Assert.Equal(withMcp.Fingerprint, (await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, Guid.Empty, token, runId: claim.Id)).Fingerprint);
                var provider = new ProviderConfig(claim.ProviderId, claim.OwnerUserId, claim.ProviderName, claim.ProviderType,
                    claim.ProviderBaseUrl, claim.ProviderModel, claim.ProviderRequestTimeout, true, 0);
                var fingerprint = HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "prompt", runTools);

                // A definition change approved mid-run, and a selection change: the run keeps its catalogue.
                reference.Tools = [McpReferenceServer.Tool("echo", description: "Changed description.")];
                var refreshed = await connections.RefreshAsync(server, Guid.Empty, token);
                Assert.Equal(1, refreshed.Changed);
                var pendingSha = (await store.ListToolsAsync(server.Id, token))!.Single(tool => tool.Name == "echo").PendingSha256!;
                await store.ApproveToolAsync(server.Id, "echo", pendingSha, token);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using (var off = new NpgsqlCommand("UPDATE mcp_conversation_servers SET enabled=FALSE WHERE conversation_id=@c", connection))
                    {
                        off.Parameters.AddWithValue("c", fixture.ConversationId);
                        await off.ExecuteNonQueryAsync(token);
                    }
                    var again = await McpRunCatalog.LoadAsync(connection, null, fixture.UserId, fixture.ConversationId, claim.Id, token);
                    Assert.Equal(fingerprint, HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "prompt",
                        ConversationToolCatalog.WithMcp(HarnessToolCatalog.ForConversation(false, false), again)));
                    // The next run's snapshot follows the live selection.
                    await using var next = new NpgsqlCommand("SELECT jsonb_array_length(harness_mcp_run_tools(@o, @c))", connection);
                    next.Parameters.AddWithValue("o", fixture.UserId);
                    next.Parameters.AddWithValue("c", fixture.ConversationId);
                    Assert.Equal(0, (int)(await next.ExecuteScalarAsync(token))!);
                }
                Assert.Equal(withMcp.Fingerprint, (await CompactionPublicationGuard.ConfigurationAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, Guid.Empty, token, runId: claim.Id)).Fingerprint);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A per-account server through the real claim and run loop (docs/mcp.md#per-account-credentials). The claim's
        // snapshot is taken in the run owner's own transaction (ClaimForOwnerAsync), where row-level security shows only
        // that owner's credential row: a run whose owner has none gets none of the server's tools although another
        // account has one, and a run's call carries its owner's token and nobody else's. Every kind of run (web turn,
        // channel message, Cron occurrence, wake, subagent child) is claimed and executed here with runs.owner_user_id.
        [PostgreSqlFact]
        public async Task ARunOnAPerAccountServerIsOfferedItsToolsAndCallsThemOnlyWithItsOwnersOwnCredential()
        {
            var token = TestContext.Current.CancellationToken;
            var (with, without) = (await CreateFixture(), await CreateFixture());
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            reference.Tools = [McpReferenceServer.Tool("echo")];
            reference.Call = (request, _, _) => ValueTask.FromResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = "echo:" + request.Arguments!["text"].GetString() }]
            });
            await McpTestServices.RemoveServerAsync(with.ConnectionString, "own");
            try
            {
                var store = new McpStore(PostgresTestSupport.Configuration(with.ConnectionString, "unused", "unused"),
                    new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
                var connections = McpTestServices.Connections(store, new McpSdkClientFactory(McpHttp.AddressPolicy.Production));
                var row = await store.CreateServerAsync(with.UserId, new("own", reference.Url.AbsoluteUri, null, McpAuthKinds.Bearer, true, false, false,
                    null, null, null, null, CredentialMode: McpCredentialModes.PerAccount), token);
                var id = row.Config.Id;
                await store.SaveAccountCredentialAsync(with.UserId, id, (await store.GetConfigAsync(id, token))!.Revision, null, "with-token-0001", token);
                // Listing and publishing uses the acting account's own credential too, and records that account's own listing.
                await connections.TestAsync(row.Config, with.UserId, token);
                var server = (await store.GetConfigAsync(id, token))!;
                await EnableAsync(with, id, "echo");
                await EnableAsync(without, id, "echo");

                async Task<string> SnapshotAsync(Guid run)
                {
                    await using var connection = new NpgsqlConnection(with.ConnectionString);
                    await connection.OpenAsync(token);
                    await using var snapshot = new NpgsqlCommand("SELECT mcp_tools::text FROM runs WHERE id=@run", connection);
                    snapshot.Parameters.AddWithValue("run", run);
                    return (string)(await snapshot.ExecuteScalarAsync(token))!;
                }

                // No credential of its own: nothing of the server is in the run, whoever else has one.
                var bare = (await RunWorker.ClaimForOwnerAsync(without.ConnectionString, without.UserId, token, null, null, null))!;
                Assert.Equal(without.RunId, bare.Id);
                Assert.Equal("[]", await SnapshotAsync(bare.Id));
                // The other account enters one afterwards: the claimed run keeps its snapshot, and that token must never
                // appear on the first account's calls below.
                await store.SaveAccountCredentialAsync(without.UserId, id, (await store.GetConfigAsync(id, token))!.Revision, null, "without-token-0001", token);
                await connections.ReconnectAsync((await store.GetConfigAsync(id, token))!, without.UserId, token);

                var claim = (await RunWorker.ClaimForOwnerAsync(with.ConnectionString, with.UserId, token, null, null, null))!;
                Assert.Equal(with.RunId, claim.Id);
                Assert.Contains("own__echo", await SnapshotAsync(claim.Id), StringComparison.Ordinal);
                while (reference.RequestHeaders.TryDequeue(out _)) { }
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++requests == 1
                    ? Sse(HttpStatusCode.OK, ToolCallsStream([FunctionCall(0, "call", "own__echo", new { text = "hi" })]))
                    : Sse(HttpStatusCode.OK, TextStream("Done.")))));
                await ExecuteClaimedRunAsync(with.ConnectionString, null, Workspace(with), client, claim,
                    providerContextService: CreateProviderContextService(), mcpTools: McpTestServices.Executor(store, connections));
                var receipt = Assert.Single(await ReadReceiptsAsync(with));
                Assert.Equal("succeeded", receipt.Status);
                Assert.Contains("echo:hi", receipt.Result, StringComparison.Ordinal);
                var carried = new List<string>();
                while (reference.RequestHeaders.TryDequeue(out var headers)) carried.Add(headers.Authorization.ToString());
                Assert.NotEmpty(carried);
                Assert.All(carried, header => Assert.Equal("Bearer with-token-0001", header));
                Assert.True(server.PerAccount);
            }
            finally
            {
                await McpTestServices.RemoveServerAsync(with.ConnectionString, "own");
                await PostgresTestSupport.DeleteUsers(with.ConnectionString, with.UserId, without.UserId);
            }
        }
    }
}
