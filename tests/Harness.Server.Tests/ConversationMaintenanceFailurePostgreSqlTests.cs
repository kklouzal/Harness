using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationMaintenanceFailurePostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData("arguments")]
        [InlineData("result")]
        [InlineData("name")]
        [InlineData("status")]
        [InlineData("call")]
        public async Task ToolSummarySourceCompareAndSetRejectsChangedRawEvidence(string field)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(connectionString,
                $"pair-source-fence-{Guid.NewGuid():N}", "Pair source owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var (conversation, tool) = await InsertCompactedToolHistoryAsync(connectionString, owner.Id);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var source = new NpgsqlCommand("""
                    SELECT t.provider_tool_name,t.status,t.provider_arguments_json,t.provider_result_content,
                        t.provider_call_id,t.run_id,r.execution_scope_id
                    FROM tool_executions t JOIN runs r ON r.id=t.run_id WHERE t.id=@tool;
                    """, connection);
                source.Parameters.AddWithValue("tool", tool);
                ToolPairMaintenanceSnapshot expected;
                await using (var row = await source.ExecuteReaderAsync())
                {
                    Assert.True(await row.ReadAsync());
                    expected = new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                        row.GetString(4), row.GetGuid(5), row.GetGuid(6));
                }
                var sql = field switch
                {
                    "arguments" => "UPDATE tool_executions SET provider_arguments_json='{\"changed\":true}' WHERE id=@tool",
                    "result" => "UPDATE tool_executions SET provider_result_content='Changed authoritative result' WHERE id=@tool",
                    "name" => "UPDATE tool_executions SET provider_tool_name='changed-tool' WHERE id=@tool",
                    "status" => "UPDATE tool_executions SET status='failed',exit_code=1 WHERE id=@tool",
                    _ => "UPDATE tool_executions SET provider_call_id='changed-call' WHERE id=@tool"
                };
                await using var mutate = new NpgsqlCommand(sql, connection);
                mutate.Parameters.AddWithValue("tool", tool);
                Assert.Equal(1, await mutate.ExecuteNonQueryAsync());
                Assert.False(await ToolPairCompactionMaintenance.PersistSummaryAndInvalidateContinuationAsync(
                    connectionString, owner.Id, conversation, tool, "Stale summary must not publish", DateTime.UtcNow,
                    expected, CancellationToken.None));
                await using var verify = new NpgsqlCommand("SELECT provider_pair_summary FROM tool_executions WHERE id=@tool", connection);
                verify.Parameters.AddWithValue("tool", tool);
                Assert.Equal(DBNull.Value, await verify.ExecuteScalarAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task PreparationFailureIsDurableBeforeCompactionCandidateAndSuccessResolvesIt()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(connectionString,
                $"maintenance-failure-{Guid.NewGuid():N}", "Maintenance owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000)
                {
                    RequireUser = true,
                    BeforePromptCount = _ => throw new ProviderContextDiagnosticException("private rejected body")
                };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversation, run) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                var outcome = await maintenance.CompactAsync(owner.Id, conversation, run, provider, null, CancellationToken.None);
                Assert.Equal("failed", outcome.Status);
                Assert.Null(outcome.CompactionId);
                Assert.Empty(plugin.CompletionSources);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                var failed = Assert.Single(await ConversationMaintenanceFailures.ReadAsync(
                    connection, null, owner.Id, conversation, run, CancellationToken.None));
                Assert.Equal("failed", failed.State);
                Assert.Equal("measurement", failed.Phase);
                Assert.Equal(1, failed.FailureCount);
                Assert.Equal(provider.Id, failed.ProviderId);
                Assert.DoesNotContain("private", failed.Diagnostic, StringComparison.Ordinal);
                await using var candidates = new NpgsqlCommand(
                    "SELECT count(*) FROM conversation_compactions WHERE conversation_id=@conversation", connection);
                candidates.Parameters.AddWithValue("conversation", conversation);
                Assert.Equal(0L, await candidates.ExecuteScalarAsync());

                plugin.BeforePromptCount = null;
                outcome = await maintenance.CompactAsync(owner.Id, conversation, run, provider, null, CancellationToken.None);
                Assert.Equal("compacted", outcome.Status);
                var resolved = Assert.Single(await ConversationMaintenanceFailures.ReadAsync(
                    connection, null, owner.Id, conversation, run, CancellationToken.None));
                Assert.Equal("resolved", resolved.State);
                Assert.NotNull(resolved.ResolvedAt);
                Assert.True(resolved.ResolvedAt >= resolved.LastFailedAt);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task FailureEpisodesAreBoundedOwnerScopedAndStaleResolutionCannotClearNewFailure()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(connectionString,
                $"maintenance-versions-{Guid.NewGuid():N}", "Maintenance owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var (conversation, run) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var readScope = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
                readScope.Parameters.AddWithValue("run", run);
                var scope = Assert.IsType<Guid>(await readScope.ExecuteScalarAsync());
                var failure = new ProviderContextDiagnosticException("private arbitrary response");
                await ConversationMaintenanceFailures.RecordAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", "measurement", null, failure, CancellationToken.None);
                var old = await ConversationMaintenanceFailures.ReadVersionAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", CancellationToken.None);
                await ConversationMaintenanceFailures.RecordAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", "preparation", null, failure, CancellationToken.None);
                await ConversationMaintenanceFailures.ResolveAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", old, CancellationToken.None);
                await ConversationMaintenanceFailures.RecordAsync(connectionString, owner.Id, conversation, scope,
                    "toolPair", "summarization", null, failure, CancellationToken.None);
                var records = await ConversationMaintenanceFailures.ReadAsync(connection, null, owner.Id,
                    conversation, run, CancellationToken.None);
                Assert.Equal(2, records.Count);
                var latest = Assert.Single(records, record => record.Kind == "conversation");
                Assert.Equal("failed", latest.State);
                Assert.Equal(2, latest.FailureCount);
                Assert.Null(latest.ProviderId);
                Assert.Null(latest.ProviderName);
                Assert.Null(latest.ProviderModel);
                await using (var invalidResolution = new NpgsqlCommand("""
                    UPDATE conversation_maintenance_failures SET state='resolved',resolved_at=NULL
                    WHERE execution_scope_id=@scope AND kind='conversation';
                    """, connection))
                {
                    invalidResolution.Parameters.AddWithValue("scope", scope);
                    var rejected = await Assert.ThrowsAsync<PostgresException>(() => invalidResolution.ExecuteNonQueryAsync());
                    Assert.Equal(PostgresErrorCodes.CheckViolation, rejected.SqlState);
                    // Upgraded databases can retain an equally strict earlier
                    // unnamed check which PostgreSQL evaluates first.
                    Assert.NotNull(rejected.ConstraintName);
                }
                await using (var lifecycle = new NpgsqlCommand("""
                    SELECT count(*) FROM pg_constraint WHERE conrelid='conversation_maintenance_failures'::regclass
                        AND conname='maintenance_failure_lifecycle';
                    """, connection))
                    Assert.Equal(1L, await lifecycle.ExecuteScalarAsync());
                Assert.Empty(await ConversationMaintenanceFailures.ReadAsync(connection, null, Guid.NewGuid(),
                    conversation, run, CancellationToken.None));
                var current = await ConversationMaintenanceFailures.ReadVersionAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", CancellationToken.None);
                var priorNotice = Assert.IsType<Guid>(current);
                await ConversationMaintenanceFailures.ResolveAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", current, CancellationToken.None);
                await ConversationMaintenanceFailures.RecordAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", "measurement", null, failure, CancellationToken.None);
                latest = Assert.Single(await ConversationMaintenanceFailures.ReadAsync(connection, null, owner.Id,
                    conversation, run, CancellationToken.None), record => record.Kind == "conversation");
                Assert.Equal(1, latest.FailureCount);
                Assert.Null(latest.ResolvedAt);
                Assert.NotEqual(priorNotice, latest.FailureId);

                // Only a resolved notice can be dismissed, only by its owner; a later failure starts a new episode.
                Assert.False(await ConversationMaintenanceFailures.DismissResolvedAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", null, CancellationToken.None));
                current = await ConversationMaintenanceFailures.ReadVersionAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", CancellationToken.None);
                Assert.Equal(current, latest.FailureId);
                await ConversationMaintenanceFailures.ResolveAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", current, CancellationToken.None);
                Assert.False(await ConversationMaintenanceFailures.DismissResolvedAsync(connectionString, Guid.NewGuid(),
                    conversation, scope, "conversation", latest.FailureId, CancellationToken.None));
                // A dismissal from a tab still showing the prior resolution arrives after the next resolution.
                Assert.False(await ConversationMaintenanceFailures.DismissResolvedAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", priorNotice, CancellationToken.None));
                var stillShown = Assert.Single(await ConversationMaintenanceFailures.ReadAsync(connection, null, owner.Id,
                    conversation, run, CancellationToken.None), record => record.Kind == "conversation");
                Assert.Equal("resolved", stillShown.State);
                Assert.Equal(latest.FailureId, stillShown.FailureId);
                Assert.True(await ConversationMaintenanceFailures.DismissResolvedAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", stillShown.FailureId, CancellationToken.None));
                records = await ConversationMaintenanceFailures.ReadAsync(connection, null, owner.Id,
                    conversation, run, CancellationToken.None);
                Assert.DoesNotContain(records, record => record.Kind == "conversation");
                Assert.Single(records, record => record.Kind == "toolPair" && record.State == "failed");
                await ConversationMaintenanceFailures.RecordAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", "measurement", null, failure, CancellationToken.None);
                latest = Assert.Single(await ConversationMaintenanceFailures.ReadAsync(connection, null, owner.Id,
                    conversation, run, CancellationToken.None), record => record.Kind == "conversation");
                Assert.Equal("failed", latest.State);
                Assert.Equal(1, latest.FailureCount);
                await ConversationMaintenanceFailures.ResolveAsync(connectionString, owner.Id, conversation, scope,
                    "conversation", latest.FailureId, CancellationToken.None);
                Assert.True(await ConversationMaintenanceFailures.DismissResolvedAsync(connectionString, owner.Id,
                    conversation, scope, "conversation", null, CancellationToken.None));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
