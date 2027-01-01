using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{
    private static async Task ExecuteMultiUserAsync(string connectionString, string sql, Guid owner, Guid conversation,
        params (string Name, Guid Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationCompactionMultiUserCases
    {
        // Next-turn estimates follow the binding now; maintenance for a run measures that run's
        // frozen prompt (docs/channels.md#multi-user-channels). The binding allows memory lookups, so the
        // catalog lacks only the task ledger; the prompt block is what is measured here.
        [PostgreSqlFact]
        public async Task MultiUserBlockFollowsTheBindingForEstimatesAndTheRunSnapshotForMaintenance()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"conversation-multi-user-{Guid.NewGuid():N}", "Compaction owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var token = TestContext.Current.CancellationToken;
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 100_000, limitedContextMaximum: 100_000) { WithoutLedger = true };
                var counted = new List<bool>();
                plugin.BeforePromptCount = messages => counted.Add(messages.Any(message =>
                    message.Content?.Contains(MultiUserChannel.BlockOpen, StringComparison.Ordinal) == true));
                var adapters = new ProviderAdapterCatalog([plugin]);
                var compactionService = new ProviderCompactionService(
                    new CompactionPolicySettings(30, 10, 16), registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(
                    configuration, new CompactionPolicySettings(30, 10, 16), new StaticRuntimeSettingsAccessor(16),
                    adapters, compactionService, broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
                var contextService = new ConversationContextService(
                    configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                var (conversationId, runId) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                var bindingId = Guid.NewGuid();
                await ExecuteMultiUserAsync(connectionString, """
                    INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Multi-user account','test-managed-channel','{}','authenticated',TRUE);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                        conversation_kind,native_scope_id,native_conversation_id,multi_user,allow_memory_lookups)
                    SELECT @binding,@owner,@account,agent_id,id,'Multi-user room','group','server','room',TRUE,TRUE
                    FROM conversations WHERE id=@conversation;
                    """, owner.Id, conversationId, ("account", Guid.NewGuid()), ("binding", bindingId));

                Assert.NotNull(await contextService.EstimateAsync(conversationId, owner.Id, null, token));
                Assert.Equal([true], counted);
                // The running run was claimed before the binding was multi-user: it has no block,
                // and maintenance on its behalf measures it without one.
                counted.Clear();
                await maintenance.TryMaintainConversationAsync(owner.Id, conversationId, runId, provider, token);
                Assert.NotEmpty(counted);
                Assert.DoesNotContain(true, counted);

                // Its snapshot, not the binding, decides: turned off now, the run keeps the block.
                await ExecuteMultiUserAsync(connectionString, """
                    UPDATE runs SET multi_user_channel=TRUE WHERE id=@run;
                    UPDATE channel_bindings SET multi_user=FALSE, allow_memory_lookups=FALSE WHERE id=@binding;
                    """, owner.Id, conversationId, ("run", runId), ("binding", bindingId));
                counted.Clear();
                await maintenance.TryMaintainConversationAsync(owner.Id, conversationId, runId, provider, token);
                Assert.NotEmpty(counted);
                Assert.DoesNotContain(false, counted);
                counted.Clear();
                Assert.NotNull(await contextService.EstimateAsync(conversationId, owner.Id, null, token));
                Assert.Equal([false], counted);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
