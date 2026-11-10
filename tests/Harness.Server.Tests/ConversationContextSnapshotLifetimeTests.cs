using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationContextSnapshotLifetimeCases
    {
        // The context estimate reads every durable input in one repeatable-read snapshot. The
        // provider's model-support lookup that follows can be a remote request: it must not run
        // while that snapshot's transaction (and its pooled connection) is still held open.
        [PostgreSqlFact]
        public async Task ContextEstimateEndsItsSnapshotBeforeTheProviderModelSupportLookup()
        {
            var application = $"harness-context-snapshot-{Guid.NewGuid():N}"[..40];
            var connectionString = new NpgsqlConnectionStringBuilder(InstanceScope.ConnectionString!)
            {
                ApplicationName = application
            }.ConnectionString;
            var configuration = CompactionConfiguration(
                connectionString, $"conversation-snapshot-{Guid.NewGuid():N}", "Snapshot owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var token = TestContext.Current.CancellationToken;
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 100_000, limitedContextMaximum: 100_000);
                var lookups = new List<long>();
                plugin.DuringModelSupport = async () =>
                {
                    // An observer outside the probed application name.
                    await using var observer = new NpgsqlConnection(InstanceScope.ConnectionString);
                    await observer.OpenAsync(token);
                    await using var command = new NpgsqlCommand("""
                        SELECT count(*) FROM pg_stat_activity
                        WHERE datname = current_database() AND application_name = @application
                          AND xact_start IS NOT NULL;
                        """, observer);
                    command.Parameters.AddWithValue("application", application);
                    lookups.Add((long)(await command.ExecuteScalarAsync(token))!);
                };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var contextService = new ConversationContextService(
                    configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                var (conversationId, _) = await InsertConversationHistoryAsync(connectionString, owner.Id);

                Assert.NotNull(await contextService.EstimateAsync(conversationId, owner.Id, "A candidate question.", token));
                // The lookup happened, and no connection of this service held a transaction during it.
                Assert.Equal([0L], lookups);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
