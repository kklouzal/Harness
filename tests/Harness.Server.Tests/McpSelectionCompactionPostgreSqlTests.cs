using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{
    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class McpSelectionCompactionCases
    {
        // The compaction belongs to the run's snapshot: saves while its summary is written and published neither discard it nor fail it.
        [PostgreSqlFact]
        public async Task SavesOfTheMcpSelectionDuringACompactionLeaveItValid()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(cs, $"mcp-compaction-{Guid.NewGuid():N}", "MCP selection owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var store = new McpStore(configuration, new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
            await McpTestServices.RemoveServerAsync(cs, "compaction-ref");
            try
            {
                var (conversation, run) = await InsertConversationHistoryAsync(cs, owner.Id);
                var server = await store.CreateServerAsync(owner.Id, new("compaction-ref", "https://mcp.example/mcp", null, null, null, null, false,
                    null, null, null, null), token);
                var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } });
                await store.ReconcileToolsAsync(server.Config.Id, server.Config.Revision,
                    [new McpAdvertisedTool("echo", null, "Echo.", schema, null, null), new McpAdvertisedTool("slow", null, "Slow.", schema, null, null)], token);
                var selections = new McpSelectionStore(store);
                async Task SaveAsync(bool echo, bool slow) => Assert.NotNull(await selections.UpdateAsync(owner.Id, conversation,
                    [new(server.Config.Id, true, [new("echo", echo), new("slow", slow)])], (_, _) => (McpStatus.Unknown, null), token));
                await SaveAsync(true, false);
                await ExecuteAsync(cs, """
                    UPDATE runs SET mcp_tools=harness_mcp_run_tools(owner_user_id, conversation_id),
                        mcp_instructions=harness_mcp_run_instructions(owner_user_id, conversation_id),
                        mcp_selection_revision=harness_mcp_selection_revision(conversation_id) WHERE id=@run
                    """, ("run", run));

                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000) { McpTools = ["compaction-ref__echo"] };
                using var published = CancellationTokenSource.CreateLinkedTokenSource(token);
                var saves = Task.CompletedTask;
                plugin.BeforeCompletion = async () =>
                {
                    await SaveAsync(false, true);
                    saves = Task.Run(async () => { for (var on = true; !published.IsCancellationRequested; on = !on) await SaveAsync(on, true); }, token);
                };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var outcome = await new ConversationCompactionMaintenance(configuration, policy, new StaticRuntimeSettingsAccessor(16), adapters,
                    new ProviderCompactionService(policy, registry, adapters), broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance)
                    .CompactAsync(owner.Id, conversation, run, provider, null, token);
                await published.CancelAsync();
                await saves;
                Assert.True(outcome.Status == "compacted", outcome.Reason);
                Assert.Single(plugin.CompletionSources);
                Assert.True(await ScalarAsync<bool>(cs, """
                    SELECT mcp_tools->0->>'tool_name'='echo' AND mcp_selection_revision<harness_mcp_selection_revision(conversation_id) FROM runs WHERE id=@run
                    """, ("run", run)));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
                await McpTestServices.RemoveServerAsync(cs, "compaction-ref");
            }
        }
    }
}
