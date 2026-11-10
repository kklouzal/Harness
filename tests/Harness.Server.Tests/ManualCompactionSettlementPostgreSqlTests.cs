using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ManualCompactionSettlementPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RequiredManualSettlementPreservesTheActualRejectedWriteAndPrimaryFailureWithoutReplay(bool cancel)
        {
            var cs = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(cs, "manual-settlement-" + Guid.NewGuid().ToString("N"), "Settlement owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var artifact = "test_compaction_settlement_" + Guid.NewGuid().ToString("N");
            var token = TestContext.Current.CancellationToken;
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000);
                var adapters = new ProviderAdapterCatalog([plugin]); var policy = new CompactionPolicySettings(70, 10, 16);
                var compactor = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy, new StaticRuntimeSettingsAccessor(16),
                    adapters, compactor, broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversation, run) = await InsertConversationHistoryAsync(cs, owner.Id);
                await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(token);
                await using (var complete = new NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run", connection))
                { complete.Parameters.AddWithValue("run", run); Assert.Equal(1, await complete.ExecuteNonQueryAsync(token)); }
                // Unique, synthetic-only identifiers; the trigger affects this owned
                // conversation alone. Sequence increments survive rejected statements
                // and independently prove that required settlement was attempted once.
                await using (var injection = new NpgsqlCommand($$"""
                    CREATE SEQUENCE {{artifact}};
                    GRANT USAGE, SELECT ON SEQUENCE {{artifact}} TO {{TestDatabase.RuntimeRole}};
                    CREATE FUNCTION {{artifact}}() RETURNS trigger LANGUAGE plpgsql AS $fixture$
                    BEGIN
                        IF OLD.owner_user_id='{{owner.Id:D}}'::uuid AND OLD.conversation_id='{{conversation:D}}'::uuid
                            AND NEW.status='failed' THEN
                            PERFORM nextval('{{artifact}}');
                            RAISE EXCEPTION USING ERRCODE='XX000',MESSAGE='Owned synthetic settlement write rejected';
                        END IF;
                        RETURN NEW;
                    END $fixture$;
                    CREATE TRIGGER {{artifact}} BEFORE UPDATE OF status ON conversation_compactions
                        FOR EACH ROW EXECUTE FUNCTION {{artifact}}();
                    """, connection)) await injection.ExecuteNonQueryAsync(token);
                using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
                var primary = new ProviderUnavailableException("Owned synthetic provider failure");
                plugin.BeforeCompletion = cancel
                    ? () => { cancelled.Cancel(); return Task.FromCanceled(cancelled.Token); }
                : () => Task.FromException(primary);
                var failure = await Assert.ThrowsAsync<CompactionFailureSettlementException>(() => maintenance.CompactOrdinaryAsync(
                    owner.Id, conversation, provider, cancelled.Token, requireFailureSettlement: true));
                Assert.Equal(2, failure.InnerExceptions.Count);
                if (cancel)
                {
                    var original = Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerExceptions[0]);
                    Assert.Equal(cancelled.Token, original.CancellationToken);
                }
                else Assert.Same(primary, Assert.IsType<CompactionProviderUnavailableException>(failure.InnerExceptions[0]).InnerException);
                Assert.Equal("XX000", Assert.IsType<PostgresException>(failure.InnerExceptions[1]).SqlState);
                Assert.Single(plugin.CompletionSources);
                await using (var sequence = new NpgsqlCommand($"SELECT last_value,is_called FROM {artifact}", connection))
                await using (var reader = await sequence.ExecuteReaderAsync(token))
                { Assert.True(await reader.ReadAsync(token)); Assert.Equal(1L, reader.GetInt64(0)); Assert.True(reader.GetBoolean(1)); }
                await using var proof = new NpgsqlCommand("""
                    SELECT count(*),count(*) FILTER(WHERE status='pending'),
                        (SELECT active_compaction_id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'),
                        (SELECT count(*) FROM messages WHERE conversation_id=@conversation)
                    FROM conversation_compactions WHERE conversation_id=@conversation AND owner_user_id=@owner;
                    """, connection);
                proof.Parameters.AddWithValue("owner", owner.Id); proof.Parameters.AddWithValue("conversation", conversation);
                await using var state = await proof.ExecuteReaderAsync(token);
                Assert.True(await state.ReadAsync(token)); Assert.Equal(1L, state.GetInt64(0)); Assert.Equal(1L, state.GetInt64(1));
                Assert.True(state.IsDBNull(2)); Assert.Equal(7L, state.GetInt64(3));
            }
            finally
            {
                // Owned fixture artifacts only; no vendor/runtime/production state.
                await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(token);
                await using (var cleanup = new NpgsqlCommand($$"""
                    DROP TRIGGER IF EXISTS {{artifact}} ON conversation_compactions;
                    DROP FUNCTION IF EXISTS {{artifact}}();
                    DROP SEQUENCE IF EXISTS {{artifact}};
                    """, connection)) await cleanup.ExecuteNonQueryAsync(token);
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            }
        }
    }
}
