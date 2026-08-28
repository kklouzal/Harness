using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationCompactionMaintenancePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task StartupRecoveryFailsPendingCompactionAndRetainsVerbatimContext()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"compaction-recovery-{Guid.NewGuid():N}", "Recovery owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var (conversationId, runId) = await InsertConversationHistoryAsync(
                connectionString, owner.Id);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO conversation_compactions (
                        id, owner_user_id, conversation_id, trigger_run_id, status,
                        cutoff_kind, cutoff_source_id, cutoff_created_at,
                        source_unit_count, source_rendered_tokens, source_digest, model,
                        context_tokens_before, context_maximum_tokens, context_usage_unit)
                    VALUES (
                        @id, @owner, @conversation, @run, 'pending',
                        'run', @run, clock_timestamp(), 1, 100,
                        repeat('b', 64), 'summary-model', 150, 200, 'tokens');
                    """, connection);
                insert.Parameters.AddWithValue("id", Guid.NewGuid());
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversationId);
                insert.Parameters.AddWithValue("run", runId);
                await insert.ExecuteNonQueryAsync();
            }

            await RunWorker.FailInterruptedRunsAsync(connectionString);

            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT cc.status, cc.content, cc.error, cc.completed_at IS NOT NULL,
                       c.active_compaction_id
                FROM conversation_compactions cc
                INNER JOIN conversations c ON c.id = cc.conversation_id
                WHERE cc.owner_user_id = @owner AND cc.conversation_id = @conversation;
                """, verifyConnection);
            verify.Parameters.AddWithValue("owner", owner.Id);
            verify.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("failed", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Contains("verbatim context was retained", reader.GetString(2),
                StringComparison.Ordinal);
            Assert.True(reader.GetBoolean(3));
            Assert.True(reader.IsDBNull(4));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task MaintenancePublishesAnInspectableCompactionAndInvalidatesContinuationAtomically()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"conversation-maintenance-{Guid.NewGuid():N}", "Compaction owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);

        try
        {
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(
                await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new ExactCompactionPlugin(provider.Type);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var compactionService = new ProviderCompactionService(
                new CompactionPolicySettings(30, 10, 16),
                registry,
                new CurrentIdentity(owner),
                adapters);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = new ConversationCompactionMaintenance(
                configuration,
                new CompactionPolicySettings(30, 10, 16),
                adapters,
                compactionService,
                broadcaster,
                NullLogger<ConversationCompactionMaintenance>.Instance);

            var (conversationId, runId) = await InsertConversationHistoryAsync(
                connectionString, owner.Id);

            await maintenance.TryMaintainConversationAsync(
                owner.Id, conversationId, runId, provider, CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT cc.status, cc.content, cc.context_tokens_before,
                       cc.context_tokens_after, cc.context_maximum_tokens,
                       cc.context_usage_unit, cc.source_unit_count,
                       cc.completed_at IS NOT NULL,
                       c.active_compaction_id = cc.id,
                       c.provider_continuation_id, c.provider_continuation_fingerprint
                FROM conversation_compactions cc
                INNER JOIN conversations c ON c.id = cc.conversation_id
                WHERE cc.owner_user_id = @owner AND cc.conversation_id = @conversation
                """, connection);
            command.Parameters.AddWithValue("owner", owner.Id);
            command.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("succeeded", reader.GetString(0));
            Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(1));
            Assert.True(reader.GetInt64(2) > reader.GetInt64(3));
            Assert.Equal(ExactCompactionPlugin.ContextMaximum, reader.GetInt64(4));
            Assert.Equal("tokens", reader.GetString(5));
            Assert.True(reader.GetInt64(6) >= 1);
            Assert.True(reader.GetBoolean(7));
            Assert.True(reader.GetBoolean(8));
            Assert.True(reader.IsDBNull(9));
            Assert.True(reader.IsDBNull(10));
            await reader.DisposeAsync();

            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(
                $"/api/conversations/{conversationId}/compactions");
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());
            var item = Assert.Single(document.RootElement.EnumerateArray());
            Assert.Equal("succeeded", item.GetProperty("status").GetString());
            Assert.Equal("tokens", item.GetProperty("contextUsageUnit").GetString());
            Assert.True(item.GetProperty("contextUsageBefore").GetInt64()
                        > item.GetProperty("contextUsageAfter").GetInt64());
            Assert.Equal(ExactCompactionPlugin.Summary,
                item.GetProperty("content").GetString());
            Assert.True(item.GetProperty("active").GetBoolean());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task<(Guid ConversationId, Guid RunId)> InsertConversationHistoryAsync(
        string connectionString,
        Guid ownerId)
    {
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        const string oldContent =
            "Preserve this older requirement and its material implementation decision across compaction. ";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent, @owner, 'Compaction agent', 'Follow the durable requirements.');
            INSERT INTO conversations (
                id, owner_user_id, agent_id, title,
                provider_continuation_id, provider_continuation_fingerprint)
            VALUES (@conversation, @owner, @agent, 'Compaction history',
                    'old-thread', repeat('a', 64));
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            VALUES
                (gen_random_uuid(), @owner, @conversation, 'user', @old || 'one', clock_timestamp() - interval '6 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'assistant', @old || 'answer one', clock_timestamp() - interval '5 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'user', @old || 'two', clock_timestamp() - interval '4 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'assistant', @old || 'answer two', clock_timestamp() - interval '3 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'user', @old || 'three', clock_timestamp() - interval '2 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'assistant', @old || 'answer three', clock_timestamp() - interval '1 second');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
            VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user',
                    'Continue with the newest verbatim request.');
            """, connection);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("old", oldContent);
        await command.ExecuteNonQueryAsync();
        return (conversationId, runId);
    }

    private sealed class ExactCompactionPlugin(string providerType) :
        IProviderPlugin,
        IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability
    {
        internal const int ContextMaximum = 200;
        internal const string Summary = "Older requirements and implementation decisions were preserved.";

        public ProviderPluginDescriptor Descriptor { get; } = new(
            providerType,
            "Exact test provider",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion,
            []);

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(
                new ProviderContextCapability(ProviderContextState.Available, ContextMaximum),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => GetMetadataAsync(provider, cancellationToken);

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(Count(messages));

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(Count(messages));

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken)
        {
            var prompt = Count(messages);
            const int completion = 6;
            return Task.FromResult(new HarnessTextCompletion(
                Summary,
                HarnessFinishReason.Completed,
                new HarnessTextUsage(prompt, completion, prompt + completion)));
        }

        private static int Count(IReadOnlyList<HarnessMessage> messages)
        {
            var bytes = messages.Sum(message =>
                Encoding.UTF8.GetByteCount(message.Content ?? "")
                + Encoding.UTF8.GetByteCount(message.ToolCallId ?? "")
                + message.ToolCalls.Sum(call => Encoding.UTF8.GetByteCount(
                    call.CallId + call.Name + call.ArgumentsJson)));
            return 1 + (bytes + 9) / 10;
        }
    }
}
