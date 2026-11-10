using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Server.Tests;

// MCP prompts as text commands on a channel (docs/mcp.md#prompts): "/server-prompt args" message text
// expands like a template, and the prompt's media are staged under the channel event and admitted
// with its turn.
public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelMcpPromptPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ChannelMessagesRunMcpPromptsAndAdmitTheirMediaWithTheTurn()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-mcp-{Guid.NewGuid():N}", "Channel MCP"));
            var root = Directory.CreateTempSubdirectory("harness-channel-mcp-").FullName;
            await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026, prompts: true);
            reference.Prompts = [McpReferenceServer.Prompt("pic", ("topic", true))];
            var png = GeneratedImageSanitizerTests.CreatePng(false);
            reference.GetPrompt = (request, _) => ValueTask.FromResult(new GetPromptResult
            {
                Messages =
                [
                    new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = "Describe " + request.Arguments!["topic"].GetString() } },
                    new PromptMessage { Role = Role.User, Content = ImageContentBlock.FromBytes(png, "image/png") }
                ]
            });
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                // The registry is instance-wide and this schema is shared: a name no other class uses.
                await McpTestServices.RemoveServerAsync(connectionString, "chan");
                var created = await client.PostAsJsonAsync("/api/mcp/servers", new { name = "chan", url = reference.Url.AbsoluteUri, allowPrivateNetwork = true });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var serverId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
                Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/mcp/servers/{serverId}/test", new { expectedRevision = 1 })).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/mcp",
                    new { servers = new[] { new { serverId, enabled = true } } })).StatusCode);

                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                async Task<ChannelInboundReceipt> ProcessAsync(ChannelInboundEnvelope envelope)
                {
                    await inbox.ReceiveAsync(account, envelope, CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return receipt;
                }

                var missing = await ProcessAsync(Envelope("missing", "allowed", "/chan-pic"));
                Assert.Equal(("failed", "mcp_prompt_arguments_missing"), (await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_inbound_events WHERE id=@id", missing.Id),
                    await ScalarAsync<string>(connectionString, "SELECT disposition FROM channel_inbound_events WHERE id=@id", missing.Id)));
                Assert.StartsWith("/chan-pic needs the argument topic.", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_outbox WHERE source_event_id=@id", missing.Id), StringComparison.Ordinal);

                var pic = await ProcessAsync(Envelope("pic", "allowed", "/chan-pic the harbour"));
                var run = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", pic.Id);
                var content = await ScalarAsync<string>(connectionString, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run);
                Assert.StartsWith("[Harness command /chan-pic · MCP server 'chan' prompt 'pic']\n", content, StringComparison.Ordinal);
                Assert.Contains("Describe the harbour", content, StringComparison.Ordinal);
                Assert.Contains("[Attached the image as chan-pic-2.png (image/png,", content, StringComparison.Ordinal);
                Assert.Equal("chan-pic-2.png", await ScalarAsync<string>(connectionString, """
                    SELECT a.original_file_name FROM message_attachments a
                    JOIN messages m ON m.id=a.message_id WHERE m.run_id=@id AND a.source_channel_event_id IS NOT NULL
                    """, run));
                Assert.Equal(1L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM message_attachments WHERE source_channel_event_id=@id AND message_id IS NOT NULL", pic.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
