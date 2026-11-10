using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationCompactionStatusFrameCases
    {
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RetainedStatusFramesAreMeasuredButNeverSummarizedAndAdoptionRetiresThem(bool systemRole)
        {
            const string status = "[Harness context status]\nRuntime: retained run-start snapshot.\n[/Harness context status]";
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"conversation-status-frame-{Guid.NewGuid():N}", "Compaction owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(
                    await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                const int historyRepetitions = 4;
                var summaryInput = ProviderCompactionService.BuildRecentConversationMessages(
                    FixtureSummarySource(historyRepetitions),
                    RuntimeSettingsDefaults.DefaultRecentSummaryTargetCharacters);
                var plugin = new ExactCompactionPlugin(provider.Type,
                    summaryContextMaximum: ExactCompactionPlugin.Count(summaryInput) + 16);
                var countedWithStatus = 0;
                plugin.BeforePromptCount = messages =>
                {
                    if (messages.Any(message => message.Content?.Contains(status, StringComparison.Ordinal) == true))
                        countedWithStatus++;
                };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var compactionService = new ProviderCompactionService(
                    new CompactionPolicySettings(30, 10, 16), registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(
                    configuration, new CompactionPolicySettings(30, 10, 16), new StaticRuntimeSettingsAccessor(16),
                    adapters, compactionService, broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversationId, runId) = await InsertConversationHistoryAsync(
                    connectionString, owner.Id, historyRepetitions: historyRepetitions);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runtime_status_frames(scope_id,window_key,anchor_message_id,run_id,system_role,content)
                        SELECT m.execution_scope_id,@window,m.id,m.run_id,@system_role,@content
                        FROM messages m WHERE m.run_id=@run AND m.run_sequence=0;
                        """, connection);
                    command.Parameters.AddWithValue("window", SkillContextSession.WindowKey(null, provider, null));
                    command.Parameters.AddWithValue("run", runId);
                    command.Parameters.AddWithValue("system_role", systemRole);
                    command.Parameters.AddWithValue("content", status);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync());
                }
                var contextService = new ConversationContextService(
                    configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                Assert.NotNull(await contextService.EstimateAsync(conversationId, owner.Id, null, CancellationToken.None));
                Assert.Contains(plugin.LastCountedMessages!, message => message.Content?.Contains(status, StringComparison.Ordinal) == true);
                countedWithStatus = 0;

                await maintenance.TryMaintainConversationAsync(
                    owner.Id, conversationId, runId, provider, CancellationToken.None);

                // The pre-compaction measurement (and its publication fingerprint)
                // includes the retained frame; the summarizer source never does.
                Assert.True(countedWithStatus >= 1, $"Pre-compaction counts with the frame: {countedWithStatus}.");
                Assert.NotEmpty(plugin.CompletionSources);
                Assert.DoesNotContain(plugin.CompletionSources, source => source.Contains("[Harness context status]", StringComparison.Ordinal));
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT cc.status, cc.recent_content FROM conversation_compactions cc
                        JOIN execution_scopes scope ON scope.active_compaction_id=cc.id
                        WHERE cc.conversation_id=@conversation
                        """, connection);
                    command.Parameters.AddWithValue("conversation", conversationId);
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("succeeded", reader.GetString(0));
                    Assert.DoesNotContain("[Harness context status]", reader.GetString(1), StringComparison.Ordinal);
                }
                // Adoption changed the window: the frame no longer renders anywhere.
                Assert.NotNull(await contextService.EstimateAsync(conversationId, owner.Id, null, CancellationToken.None));
                Assert.DoesNotContain(plugin.LastCountedMessages!, message => message.Content?.Contains(status, StringComparison.Ordinal) == true);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
