using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CompactionControlsPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData(false, false, null)]
        [InlineData(false, false, "high")]
        [InlineData(false, true, "high")]
        [InlineData(true, false, null)]
        [InlineData(true, false, "high")]
        [InlineData(true, true, "high")]
        public async Task MaintenanceMeasuresImmutableRunModeOrCurrentIdleMode(
            bool toolPair, bool ordinary, string? runEffort)
        {
            var cs = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(cs, $"controls-{Guid.NewGuid():N}", "Controls owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                Guid conversation;
                Guid run;
                if (toolPair)
                {
                    (conversation, _) = await InsertCompactedToolHistoryAsync(cs, owner.Id);
                    await using var lookup = new NpgsqlConnection(cs);
                    await lookup.OpenAsync();
                    await using var command = new NpgsqlCommand(
                        "SELECT id FROM runs WHERE owner_user_id=@owner AND conversation_id=@conversation AND status='running'", lookup);
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", conversation);
                    run = (Guid)(await command.ExecuteScalarAsync())!;
                }
                else (conversation, run) = await InsertConversationHistoryAsync(cs, owner.Id);
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var update = new NpgsqlCommand("""
                        UPDATE conversations SET reasoning_effort='none' WHERE id=@conversation AND owner_user_id=@owner;
                        UPDATE runs SET provider_reasoning_effort=@effort,
                            status=CASE WHEN @ordinary THEN 'succeeded' ELSE status END,
                            completed_at=CASE WHEN @ordinary THEN clock_timestamp() ELSE completed_at END
                        WHERE id=@run AND owner_user_id=@owner;
                        """, connection);
                    update.Parameters.AddWithValue("owner", owner.Id);
                    update.Parameters.AddWithValue("conversation", conversation);
                    update.Parameters.AddWithValue("run", run);
                    update.Parameters.AddWithValue("ordinary", ordinary);
                    update.Parameters.Add("effort", NpgsqlDbType.Text).Value = (object?)runEffort ?? DBNull.Value;
                    await update.ExecuteNonQueryAsync();
                }
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                if (toolPair)
                    await new ToolPairCompactionMaintenance(configuration, policy, adapters, service,
                        NullLogger<ToolPairCompactionMaintenance>.Instance).MaintainConversationAsync(
                            owner.Id, conversation, provider, DateTime.UtcNow, CancellationToken.None, ordinary ? null : run);
                else
                {
                    var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                        new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                        NullLogger<ConversationCompactionMaintenance>.Instance);
                    var outcome = ordinary
                        ? await maintenance.CompactOrdinaryAsync(owner.Id, conversation, provider, CancellationToken.None)
                        : await maintenance.CompactAsync(owner.Id, conversation, run, provider, null, CancellationToken.None);
                    Assert.Equal("compacted", outcome.Status);
                }
                var measured = plugin.MeasurementOptions.Where(value => value.ProviderId == provider.Id).ToArray();
                Assert.NotEmpty(measured);
                Assert.All(measured, value => Assert.Equal(ordinary ? "none" : runEffort, value.Options.ReasoningEffort));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task OversizedCompletedSummaryLeavesAuthoritativeHistoryAndPreviousProjectionIntact()
        {
            var cs = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(cs, $"spill-{Guid.NewGuid():N}", "Spill owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var (conversation, run) = await InsertConversationHistoryAsync(cs, owner.Id);
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000)
                { SummaryContent = new string('x', ProviderCompactionService.MaxConversationSummaryCharacters) + " Material final constraint." };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters,
                    new ProviderCompactionService(policy, registry, adapters), broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var outcome = await maintenance.CompactAsync(owner.Id, conversation, run, provider, null, CancellationToken.None);
                Assert.Equal("failed", outcome.Status);
                Assert.Contains("exceeded its slot limit", outcome.Reason, StringComparison.Ordinal);
                Assert.DoesNotContain("Material final constraint", outcome.Reason, StringComparison.Ordinal);
                Assert.Equal(2, plugin.CompletionSources.Count); // Asked for once more, and too long again.
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT (SELECT count(*) FROM messages WHERE owner_user_id=@owner AND conversation_id=@conversation),
                        active_compaction_id,
                        (SELECT count(*) FROM conversation_compactions
                         WHERE owner_user_id=@owner AND conversation_id=@conversation AND status='succeeded')
                    FROM execution_scopes WHERE owner_user_id=@owner AND conversation_id=@conversation AND kind='ordinary';
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("conversation", conversation);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(7L, reader.GetInt64(0));
                Assert.True(reader.IsDBNull(1));
                Assert.Equal(0L, reader.GetInt64(2));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
