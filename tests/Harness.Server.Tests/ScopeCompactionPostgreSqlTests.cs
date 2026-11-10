using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ScopeCompactionPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task IsolatedFollowupCompactsOnlyItsOccurrenceAndContextEstimateUsesItsPointer()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"scope-compaction-{Guid.NewGuid():N}", "Scope owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var (conversation, previousRun) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                var root = Guid.NewGuid();
                var followup = Guid.NewGuid();
                var foreignRoot = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@previous;
                        INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                        VALUES (@root,@owner,@conversation,'isolated',@root),
                               (@foreign,@owner,@conversation,'isolated',@foreign);
                        INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,
                            created_at,started_at,completed_at)
                        VALUES (@root,@owner,@conversation,@root,'succeeded',
                                    clock_timestamp()-interval '4 minutes',clock_timestamp()-interval '4 minutes',clock_timestamp()-interval '3 minutes'),
                               (@foreign,@owner,@conversation,@foreign,'succeeded',
                                    clock_timestamp()-interval '2 minutes',clock_timestamp()-interval '2 minutes',clock_timestamp()-interval '1 minute');
                        INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,started_at)
                        VALUES (@followup,@owner,@conversation,@root,'running',clock_timestamp());
                        INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
                        VALUES (gen_random_uuid(),@owner,@conversation,@root,0,'user',
                                  repeat('Occurrence requirement only. ',120),clock_timestamp()-interval '4 minutes'),
                               (gen_random_uuid(),@owner,@conversation,@root,1,'assistant',
                                  repeat('Occurrence evidence only. ',120),clock_timestamp()-interval '3 minutes'),
                               (gen_random_uuid(),@owner,@conversation,@foreign,0,'user',
                                  'FOREIGN OCCURRENCE SECRET',clock_timestamp()-interval '2 minutes'),
                               (gen_random_uuid(),@owner,@conversation,@followup,0,'user',
                                  repeat('Continue the same isolated occurrence. ',4),clock_timestamp());
                        """, connection, transaction);
                    command.Parameters.AddWithValue("previous", previousRun);
                    command.Parameters.AddWithValue("root", root);
                    command.Parameters.AddWithValue("followup", followup);
                    command.Parameters.AddWithValue("foreign", foreignRoot);
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", conversation);
                    await command.ExecuteNonQueryAsync();
                    await transaction.CommitAsync();
                }

                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters,
                    new ProviderCompactionService(policy, registry, adapters),
                    broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
                var result = await maintenance.CompactAsync(owner.Id, conversation, followup, provider, null, CancellationToken.None);
                Assert.Equal("compacted", result.Status);
                Assert.Equal("run", result.CutoffKind);
                Assert.Equal(root, result.CutoffSourceId);
                var source = string.Join('\n', plugin.CompletionSources);
                Assert.Contains("Occurrence requirement only", source, StringComparison.Ordinal);
                Assert.DoesNotContain("FOREIGN OCCURRENCE SECRET", source, StringComparison.Ordinal);
                Assert.DoesNotContain("Preserve this older requirement", source, StringComparison.Ordinal);

                var context = new ConversationContextService(configuration, adapters,
                    new ProviderPluginDescriptorCatalog(adapters));
                Assert.NotNull(await context.EstimateAsync(conversation, owner.Id, null, CancellationToken.None));
                var projected = string.Join('\n', plugin.LastCountedMessages!.Select(message => message.Content));
                Assert.Contains(ExactCompactionPlugin.Summary, projected, StringComparison.Ordinal);
                Assert.Contains("Continue the same isolated occurrence", projected, StringComparison.Ordinal);
                Assert.DoesNotContain("FOREIGN OCCURRENCE SECRET", projected, StringComparison.Ordinal);
                Assert.DoesNotContain("Preserve this older requirement", projected, StringComparison.Ordinal);
                Assert.NotNull(await context.EstimateAsync(conversation, owner.Id, null, CancellationToken.None, foreignRoot));
                var selected = string.Join('\n', plugin.LastCountedMessages!.Select(message => message.Content));
                Assert.Contains("FOREIGN OCCURRENCE SECRET", selected, StringComparison.Ordinal);
                Assert.DoesNotContain(ExactCompactionPlugin.Summary, selected, StringComparison.Ordinal);
                Assert.DoesNotContain("Continue the same isolated occurrence", selected, StringComparison.Ordinal);
                Assert.Null(await context.EstimateAsync(conversation, owner.Id, null, CancellationToken.None, Guid.NewGuid()));
                await using var verifyConnection = new NpgsqlConnection(connectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT count(*) FROM execution_scopes
                    WHERE conversation_id=@conversation AND active_compaction_id IS NOT NULL AND id<>@root;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("conversation", conversation);
                verify.Parameters.AddWithValue("root", root);
                Assert.Equal(0L, await verify.ExecuteScalarAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
