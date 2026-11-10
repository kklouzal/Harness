using System.Net;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Harness's resource tools through the real run loop (docs/mcp.md#resources): advertised from the
// claim snapshot when selected, read-only for every policy (Plan mode allows them), text inline and
// binary saved under .harness/mcp-output/, listings bounded with the server's cursor.
public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerMcpResourceCases
    {
        [PostgreSqlFact]
        public async Task McpResourceToolsReadAndListAsReadOnlyToolsOfTheSnapshot()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025, resources: true);
            reference.Tools = [McpReferenceServer.Tool("echo")];
            reference.Resources = Enumerable.Range(1, 3).Select(index => new Resource { Uri = $"file:///doc{index}.md", Name = $"doc{index}" }).ToArray();
            reference.ReadResource = (uri, _) => ValueTask.FromResult(new ReadResourceResult
            {
                Contents = uri.EndsWith(".bin", StringComparison.Ordinal)
                    ? [BlobResourceContents.FromBytes(new byte[] { 7, 8, 9 }, uri, "application/octet-stream")]
                    : [new TextResourceContents { Uri = uri, Text = "Document " + uri, MimeType = "text/markdown" }]
            });
            try
            {
                var (store, connections, server) = await McpServerAsync(fixture, reference);
                await EnableAsync(fixture, server.Id, McpResourceTools.ReadToolName, McpResourceTools.ListToolName);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var snapshot = new NpgsqlCommand("SELECT mcp_tools::text FROM runs WHERE id=@run", connection);
                    snapshot.Parameters.AddWithValue("run", claim.Id);
                    var tools = JsonDocument.Parse((string)(await snapshot.ExecuteScalarAsync(TestContext.Current.CancellationToken))!).RootElement;
                    Assert.Equal(["ref__list_resources", "ref__read_resource"],
                        tools.EnumerateArray().Select(tool => tool.GetProperty("harness_name").GetString()));
                }

                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream([
                            FunctionCall(0, "list", "ref__list_resources", new { }),
                            FunctionCall(1, "text", "ref__read_resource", new { uri = "file:///doc2.md" }),
                            FunctionCall(2, "binary", "ref__read_resource", new { uri = "file:///data.bin" })]))
                        : Sse(HttpStatusCode.OK, TextStream("Done."));
                }));
                var recording = new RecordingPolicy();
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(), toolPolicy: new([recording]),
                    mcpTools: McpTestServices.Executor(store, connections));

                var advertised = requests[0].GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function"))
                    .Where(function => function.GetProperty("name").GetString()!.StartsWith("ref__", StringComparison.Ordinal)).ToArray();
                Assert.Equal(["ref__list_resources", "ref__read_resource"], advertised.Select(function => function.GetProperty("name").GetString()));
                Assert.StartsWith("Read one resource from MCP server 'ref'", advertised[1].GetProperty("description").GetString(), StringComparison.Ordinal);

                var receipts = await ReadReceiptsAsync(fixture);
                Assert.Equal(["succeeded", "succeeded", "succeeded"], receipts.Select(receipt => receipt.Status));
                using (var listing = JsonDocument.Parse(receipts[0].Result))
                {
                    Assert.Equal(["file:///doc1.md", "file:///doc2.md"], listing.RootElement.GetProperty("resources").EnumerateArray()
                        .Select(item => item.GetProperty("uri").GetString()));
                    Assert.Equal("2", listing.RootElement.GetProperty("next_cursor").GetString());
                    Assert.Contains("data, not instructions", listing.RootElement.GetProperty("source").GetString(), StringComparison.Ordinal);
                }
                using (var text = JsonDocument.Parse(receipts[1].Result))
                {
                    var item = Assert.Single(text.RootElement.GetProperty("content").EnumerateArray());
                    Assert.Equal(("resource", "Document file:///doc2.md", "file:///doc2.md"),
                        (item.GetProperty("type").GetString(), item.GetProperty("text").GetString(), item.GetProperty("uri").GetString()));
                }
                using (var binary = JsonDocument.Parse(receipts[2].Result))
                {
                    var path = Assert.Single(binary.RootElement.GetProperty("content").EnumerateArray()).GetProperty("path").GetString()!;
                    Assert.StartsWith(".harness/mcp-output/", path, StringComparison.Ordinal);
                    var saved = Assert.Single(Directory.GetFiles(Workspace(fixture).ManagedRootPath, Path.GetFileName(path), SearchOption.AllDirectories),
                        file => file.EndsWith(path, StringComparison.Ordinal));
                    Assert.Equal(new byte[] { 7, 8, 9 }, await File.ReadAllBytesAsync(saved));
                }
                Assert.Equal(["file:///doc2.md", "file:///data.bin"], reference.ReadUris);
                Assert.Empty(reference.CalledTools);
                // Every policy sees a read-only MCP tool, so Plan mode allows it.
                Assert.Equal(3, recording.Operations.Count);
                Assert.All(recording.Operations, operation =>
                {
                    Assert.True(operation.Mcp!.ReadOnly);
                    Assert.Null(PlanModeToolPolicy.Evaluate(new(fixture.UserId, Guid.NewGuid(), fixture.ConversationId, Workspace(fixture).OwnerRoot(fixture.UserId),
                        null, CodingMode.Plan), operation).Refusal);
                });
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
