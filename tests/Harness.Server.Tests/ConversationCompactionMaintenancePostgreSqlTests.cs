using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{
    private sealed class ChunkRegistry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
    }

    private static async Task VerifyManualCompactionAsync(bool changeSource, bool cancelDuringSummary = false,
        bool ordinaryScope = false, bool requireUser = false, string? mutation = null)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = CompactionConfiguration(
            connectionString, $"manual-compaction-{Guid.NewGuid():N}", "Manual owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var changedSettings = false;
        try
        {
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000) { RequireUser = requireUser };
            var adapters = new ProviderAdapterCatalog([plugin]);
            var policy = new CompactionPolicySettings(70, 10, 16);
            var service = new ProviderCompactionService(policy, registry, adapters);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                NullLogger<ConversationCompactionMaintenance>.Instance);
            var (conversationId, runId) = await InsertConversationHistoryAsync(connectionString, owner.Id);
            await maintenance.TryMaintainConversationAsync(owner.Id, conversationId, runId, provider, CancellationToken.None);
            Assert.Empty(plugin.CompletionSources);
            await Assert.ThrowsAsync<ArgumentException>(() => maintenance.CompactAsync(
                owner.Id, conversationId, runId, provider, new string('x', 1025), CancellationToken.None));
            if (ordinaryScope)
            {
                await using var ordinaryConnection = new NpgsqlConnection(connectionString);
                await ordinaryConnection.OpenAsync();
                await using var completeRun = new NpgsqlCommand(
                    "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ordinaryConnection);
                completeRun.Parameters.AddWithValue("run", runId);
                Assert.Equal(1, await completeRun.ExecuteNonQueryAsync());
            }
            if (changeSource)
            {
                plugin.BeforeCompletion = async () =>
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    var sql = mutation switch
                    {
                        "system" => "UPDATE agents SET system_prompt='Changed counted instruction' WHERE id=(SELECT agent_id FROM conversations WHERE id=@conversation)",
                        "steering" => "UPDATE messages SET content=content || ' New steering requirement' WHERE conversation_id=@conversation AND run_id IS NOT NULL AND run_sequence=0",
                        "provider" => "UPDATE providers SET model='changed-model' WHERE id=@provider",
                        "settings" => "UPDATE runtime_settings SET reserved_completion_tokens=reserved_completion_tokens+1,revision=revision+1 WHERE singleton",
                        _ => "UPDATE messages SET content='Changed requirement' WHERE conversation_id=@conversation AND run_id IS NULL"
                    };
                    await using var command = new NpgsqlCommand(sql, connection);
                    command.Parameters.AddWithValue("conversation", conversationId);
                    command.Parameters.AddWithValue("provider", provider.Id);
                    Assert.True(await command.ExecuteNonQueryAsync() > 0);
                    changedSettings = mutation == "settings";
                };
            }
            using var cancellation = new CancellationTokenSource();
            if (cancelDuringSummary)
                plugin.BeforeCompletion = () =>
                {
                    cancellation.Cancel();
                    return Task.FromCanceled(cancellation.Token);
                };
            var operation = ordinaryScope
                ? maintenance.CompactOrdinaryAsync(owner.Id, conversationId, provider, cancellation.Token)
                : maintenance.CompactAsync(owner.Id, conversationId, runId, provider,
                    "Preserve the older requirement.", cancellation.Token);
            ConversationCompactionOutcome? result = null;
            if (cancelDuringSummary) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            else
            {
                result = await operation;
                Assert.Equal(changeSource ? "failed" : "compacted", result.Status);
                Assert.NotNull(result.CompactionId);
            }
            if (!ordinaryScope)
                Assert.Contains("Preserve the older requirement.", Assert.Single(plugin.CompletionSources), StringComparison.Ordinal);
            if (!changeSource && !cancelDuringSummary)
            {
                Assert.NotNull(result);
                Assert.Equal("tokens", result.UsageUnit);
                Assert.True(result.UsageAfter < result.UsageBefore);
                Assert.Equal("ordinary_turn", result.CutoffKind);
                Assert.NotNull(result.CutoffSourceId);
                Assert.True(result.ProtectedSuffixUsage > 0);
                Assert.Equal(0, result.RemainingOlderCandidateGroups);
            }
            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("SELECT active_compaction_id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", verifyConnection);
            verify.Parameters.AddWithValue("conversation", conversationId);
            var active = await verify.ExecuteScalarAsync();
            if (changeSource || cancelDuringSummary)
            {
                Assert.Equal(DBNull.Value, active);
                await using var failed = new NpgsqlCommand("SELECT status FROM conversation_compactions WHERE conversation_id=@conversation", verifyConnection);
                failed.Parameters.AddWithValue("conversation", conversationId);
                Assert.Equal("failed", await failed.ExecuteScalarAsync());
            }
            else Assert.Equal(result!.CompactionId, active);
            if (ordinaryScope)
            {
                await using var trigger = new NpgsqlCommand(
                    "SELECT trigger_run_id FROM conversation_compactions WHERE id=@id", verifyConnection);
                trigger.Parameters.AddWithValue("id", result!.CompactionId!.Value);
                Assert.Equal(DBNull.Value, await trigger.ExecuteScalarAsync());
            }
        }
        finally
        {
            if (changedSettings)
            {
                await using var restore = new NpgsqlConnection(connectionString);
                await restore.OpenAsync();
                await using var reset = new NpgsqlCommand("UPDATE runtime_settings SET reserved_completion_tokens=reserved_completion_tokens-1,revision=revision+1 WHERE singleton", restore);
                await reset.ExecuteNonQueryAsync();
            }
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task VerifyAdmissiblePrefixAsync(bool insufficientSavings, bool measurementOverflow = false, bool oversizedRun = false)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = CompactionConfiguration(
            connectionString, $"conversation-capacity-{Guid.NewGuid():N}", "Capacity owner");
        var owner = await TestDatabase.InitializeAsync(configuration);

        try
        {
            var registry = new ProviderRegistryStore(configuration);
            var contextProvider = Assert.IsType<ProviderConfig>(
                await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var compactionProviderId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var configure = new NpgsqlCommand("""
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, configuration)
                    VALUES (
                        @id, NULL, 'Capacity-limited compactor', @type, @base_url,
                        'small-summary-model', 120, TRUE, 100, @configuration::jsonb);
                    UPDATE provider_defaults
                    SET default_compaction_provider_id = @id
                    WHERE owner_user_id IS NULL;
                    """, connection);
                configure.Parameters.AddWithValue("id", compactionProviderId);
                configure.Parameters.AddWithValue("owner", owner.Id);
                configure.Parameters.AddWithValue("type", contextProvider.Type);
                configure.Parameters.AddWithValue(
                    "base_url", (object?)contextProvider.BaseUrl?.AbsoluteUri ?? DBNull.Value);
                configure.Parameters.AddWithValue(
                    "configuration", contextProvider.ConfigurationJson);
                await configure.ExecuteNonQueryAsync();
            }

            var plugin = new ExactCompactionPlugin(
                contextProvider.Type,
                compactionProviderId,
                // Receipt savings is the boundary in this branch, not summarizer
                // admission. Leave room for the real prompt as its instructions evolve.
                limitedContextMaximum: insufficientSavings ? 16_384 : 210 + DefaultSummaryReserveIncrease,
                contextMaximum: 400) { WithoutLedger = insufficientSavings };
            var adapters = new ProviderAdapterCatalog([plugin]);
            var policy = new CompactionPolicySettings(30, 10, 16);
            var compactionService = new ProviderCompactionService(
                policy, registry, adapters);
            if (!insufficientSavings)
            {
                var compactionProvider = Assert.IsType<ProviderConfig>(
                    await registry.GetDefaultCompactionAsync(owner.Id, CancellationToken.None));
                // Admit a representative bounded fragment through the production
                // translator and exact counter. A former magic 194-token room
                // no longer fits the fragment's evolving fixed instructions.
                var calibration = await compactionService.TryPrepareChunkedRecentConversationAsync(
                    compactionProvider,
                    new RecentConversationSummarySource([HarnessMessage.User(new string('x', 1_024))]),
                    new ConversationSummaryAdmission(int.MaxValue),
                    RuntimeSettingsDefaults.DefaultRecentSummaryTargetCharacters,
                    CancellationToken.None);
                Assert.NotNull(calibration);
                Assert.Null(calibration.Chunks);
                plugin.LimitedContextMaximum = checked(calibration.PromptTokens + calibration.RequestedCompletionTokens);
                if (measurementOverflow) plugin.MeasurementLimit = calibration.PromptTokens;
            }
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = new ConversationCompactionMaintenance(
                configuration, policy, new StaticRuntimeSettingsAccessor(16),
                adapters, compactionService, broadcaster,
                NullLogger<ConversationCompactionMaintenance>.Instance);
            var (conversationId, runId) = await InsertConversationHistoryAsync(
                connectionString, owner.Id, new string('s', 1_600), historyRepetitions: insufficientSavings ? 1 : 20);
            if (oversizedRun)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var enlarge = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                    VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp() - interval '4 seconds', clock_timestamp() - interval '3 seconds');
                    UPDATE messages SET content=CASE WHEN role='user' THEN 'one' ELSE 'answer one' END
                    WHERE conversation_id=@conversation AND content LIKE '%one';
                    UPDATE messages SET run_id=@run, run_sequence=CASE WHEN role='user' THEN 0 ELSE 1 END,
                        content=content || repeat(' material detail', 500)
                    WHERE conversation_id=@conversation AND content LIKE '%two';
                    """, connection);
                enlarge.Parameters.AddWithValue("run", Guid.NewGuid());
                enlarge.Parameters.AddWithValue("owner", owner.Id);
                enlarge.Parameters.AddWithValue("conversation", conversationId);
                await enlarge.ExecuteNonQueryAsync();
            }
            if (insufficientSavings)
            {
                // Leave one tiny eligible group plus protected history, so even
                // full-prefix processing cannot amortize the receipt.
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var remove = new NpgsqlCommand("""
                    UPDATE messages SET content=replace(content,@evidence,'') WHERE conversation_id=@id;
                    DELETE FROM messages WHERE conversation_id=@id AND content LIKE '%two';
                    """, connection);
                remove.Parameters.AddWithValue("id", conversationId);
                remove.Parameters.AddWithValue("evidence", CheckedEvidence);
                await remove.ExecuteNonQueryAsync();
                await WithoutLedgerAsync(connectionString, conversationId);
            }

            await maintenance.TryMaintainConversationAsync(
                owner.Id, conversationId, runId, contextProvider, CancellationToken.None);

            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT status, source_unit_count, provider_id,
                       source_rendered_tokens, output_rendered_tokens,
                       context_tokens_before, context_tokens_after, error,
                       (SELECT active_compaction_id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary')
                FROM conversation_compactions
                WHERE owner_user_id = @owner AND conversation_id = @conversation;
                """, verifyConnection);
            verify.Parameters.AddWithValue("owner", owner.Id);
            verify.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "An admitted full-prefix candidate must be retained for inspection.");
            if (insufficientSavings)
            {
                Assert.Equal("failed", reader.GetString(0));
                Assert.Contains("including its receipt", reader.GetString(7), StringComparison.Ordinal);
                Assert.True(reader.IsDBNull(8));
                Assert.False(await reader.ReadAsync());
                return;
            }
            Assert.Equal("succeeded", reader.GetString(0));
            Assert.Equal(2, reader.GetInt64(1));
            Assert.Equal(compactionProviderId, reader.GetGuid(2));
            var sourceUsage = reader.GetInt64(3);
            var outputUsage = reader.GetInt64(4);
            var beforeUsage = reader.GetInt64(5);
            var afterUsage = reader.GetInt64(6);
            Assert.True(outputUsage * 10 <= sourceUsage * 9);
            Assert.True(beforeUsage > 0);
            Assert.InRange(afterUsage, 0, beforeUsage - 1);
            Assert.Contains(plugin.CompletionSources, source => source.Contains("answer one", StringComparison.Ordinal));
            Assert.Contains(plugin.CompletionSources, source => source.Contains("answer two", StringComparison.Ordinal));
            Assert.DoesNotContain("CHRONOLOGICAL PART", plugin.LastCompletionSource, StringComparison.Ordinal);
            Assert.InRange(plugin.CompletionSources.Count, 2, 64);
            Assert.All(plugin.CompletionBudgets, budget =>
                Assert.True((long)budget.PromptTokens + budget.RequestedTokens <= plugin.LimitedContextMaximum));
            if (measurementOverflow)
            {
                await reader.DisposeAsync();
                var next = await maintenance.CompactAsync(
                    owner.Id, conversationId, runId, contextProvider, null, CancellationToken.None);
                Assert.Equal("no_eligible_history", next.Status);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // Sized against the 8 MiB conversation text bound: the protected batch's tool arguments and
    // results exceed it together, while its content alone does so only when oversized. The first
    // call is a step of its own, after which the user steered the run.
    private const int BytePressureCalls = 160;

    private static async Task VerifyBytePressureBatchAsync(bool oversizedContent)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = CompactionConfiguration(
            connectionString, $"byte-batch-{Guid.NewGuid():N}", "Byte owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 200_000);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var policy = new CompactionPolicySettings(70, 1000, 16);
            var service = new ProviderCompactionService(policy, registry, adapters);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                NullLogger<ConversationCompactionMaintenance>.Instance);
            var (conversationId, runId) = await InsertConversationHistoryAsync(
                connectionString, owner.Id, historyRepetitions: 200);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using (var select = new NpgsqlCommand(
                    "UPDATE conversations SET provider_id=@provider, selected_model=@model WHERE id=@conversation", connection))
                {
                    select.Parameters.AddWithValue("provider", provider.Id);
                    select.Parameters.AddWithValue("model", provider.Model);
                    select.Parameters.AddWithValue("conversation", conversationId);
                    Assert.Equal(1, await select.ExecuteNonQueryAsync());
                }
                await InsertCallsAsync(1, 1);
                await using (var steer = new NpgsqlCommand($"""
                    BEGIN; SELECT set_config('harness.input_origin','user_steering',true), set_config('harness.input_receipt','steer',true);
                    UPDATE messages SET content=content || E'{RunSteeringStore.Addition.Replace("\n", "\\n", StringComparison.Ordinal)}Keep the port.' WHERE run_id=@run; COMMIT;
                    """, connection))
                {
                    steer.Parameters.AddWithValue("run", runId);
                    await steer.ExecuteNonQueryAsync();
                }
                await InsertCallsAsync(2, BytePressureCalls);

                async Task InsertCallsAsync(int first, int last)
                {
                    await using var insert = new NpgsqlCommand("""
                    INSERT INTO tool_executions (
                        id, owner_user_id, agent_id, conversation_id, run_id,
                        sequence, run_sequence, provider_call_id, provider_turn_id,
                        provider_tool_name, provider_arguments_json, provider_result_content,
                        command, status, stdout, stderr, exit_code,
                        requested_at, started_at, completed_at)
                    SELECT gen_random_uuid(), @owner, c.agent_id, c.id, @run,
                           n, n, 'batch-' || n, @turn,
                           'exec', jsonb_build_object('payload', repeat('a', 50000))::text,
                           repeat('r', @result_length),
                           'inspect', 'succeeded', '', '', 0,
                           clock_timestamp(), clock_timestamp(), clock_timestamp()
                    FROM conversations c CROSS JOIN generate_series(@first, @last) n
                    WHERE c.id=@conversation;
                    """, connection);
                    insert.Parameters.AddWithValue("first", first);
                    insert.Parameters.AddWithValue("last", last);
                    insert.Parameters.AddWithValue("owner", owner.Id);
                    insert.Parameters.AddWithValue("conversation", conversationId);
                    insert.Parameters.AddWithValue("run", runId);
                    insert.Parameters.AddWithValue("turn", Guid.NewGuid());
                    insert.Parameters.AddWithValue("result_length", oversizedContent ? 55_000 : 20_000);
                    Assert.Equal(last - first + 1, await insert.ExecuteNonQueryAsync());
                }
            }
            var result = await maintenance.MaintainAtBoundaryAsync(owner.Id, conversationId, runId, provider,
                new ContextRequestMeasurement(1, DateTimeOffset.UtcNow, 12_000_000,
                    HarnessProviderLimits.MaxConversationContextContentBytes, "utf8_bytes", null, false),
                CancellationToken.None);
            Assert.Empty(plugin.PromptCounts);
            if (oversizedContent)
            {
                Assert.Equal("failed", result.Status);
                Assert.Empty(plugin.CompletionSources);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT c.active_compaction_id, c.provider_continuation_id,
                           (SELECT count(*) FROM conversation_compactions cc WHERE cc.conversation_id=c.conversation_id),
                           (SELECT count(*) FROM tool_executions t WHERE t.conversation_id=c.conversation_id),
                           (SELECT sum(length(t.provider_result_content)) FROM tool_executions t WHERE t.conversation_id=c.conversation_id),
                           (SELECT count(*) FROM messages m WHERE m.conversation_id=c.conversation_id)
                    FROM execution_scopes c WHERE c.conversation_id=@conversation AND c.kind='ordinary';
                    """, connection);
                verify.Parameters.AddWithValue("conversation", conversationId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.IsDBNull(0));
                Assert.Equal("old-thread", reader.GetString(1));
                Assert.Equal(0, reader.GetInt64(2));
                Assert.Equal(BytePressureCalls, reader.GetInt64(3));
                Assert.Equal(BytePressureCalls * 55_000L, reader.GetInt64(4));
                Assert.Equal(7, reader.GetInt64(5));
            }
            else
            {
                Assert.Equal("compacted", result.Status);
                Assert.Equal("utf8_bytes", result.UsageUnit);
                Assert.True(result.UsageAfter > HarnessProviderLimits.MaxConversationContextContentBytes);
                Assert.True(result.UsageAfter < result.UsageBefore);
                // The summarized step and the steering after it, once and in order.
                var source = Assert.Single(plugin.CompletionSources);
                Assert.Equal(2, source.Split("Keep the port.").Length);
                Assert.True(source.IndexOf("Keep the port.", StringComparison.Ordinal) > source.IndexOf("batch-1", StringComparison.Ordinal));
                // The byte path records the transport bound it was measured against.
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var record = new NpgsqlCommand("""
                        SELECT context_usage_unit, context_maximum_tokens FROM conversation_compactions
                        WHERE conversation_id=@conversation AND status='succeeded'
                        """, connection);
                    record.Parameters.AddWithValue("conversation", conversationId);
                    await using var reader = await record.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("utf8_bytes", reader.GetString(0));
                    Assert.Equal(HarnessProviderLimits.MaxConversationContextContentBytes, Convert.ToInt64(reader.GetValue(1)));
                    Assert.False(await reader.ReadAsync());
                }
                var contextService = new ConversationContextService(
                    configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                Assert.NotNull(await contextService.EstimateAsync(
                    conversationId, owner.Id, null, CancellationToken.None));
                var transcript = plugin.LastCountedMessages!;
                Assert.True(HarnessTranscript.MeasureUtf8(transcript) > HarnessProviderLimits.MaxConversationContextContentBytes);
                Assert.True(transcript.Sum(message => Encoding.UTF8.GetByteCount(message.Content ?? ""))
                    < HarnessProviderLimits.MaxConversationContextContentBytes);
                var calls = transcript.SelectMany(message => message.ToolCalls).ToArray();
                Assert.Equal(BytePressureCalls - 1, calls.Length);
                Assert.All(calls, call => Assert.InRange(Encoding.UTF8.GetByteCount(call.ArgumentsJson), 50_000, 65_535));
                Assert.Equal(BytePressureCalls - 1, transcript.Count(message => message.Kind == HarnessMessageKind.ToolResult));
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    private sealed class NativePressurePlugin : IProviderPlugin, IProviderNativeContinuationCapability,
        IProviderInlineToolExecutionCapability, IProviderChatCapability, IProviderTurnExecutor
    {
        internal const string Type = "native-pressure";
        public ProviderPluginDescriptor Descriptor { get; } = new(Type, "Native pressure",
            ProviderCapabilities.Chat | ProviderCapabilities.NativeContinuation | ProviderCapabilities.Tools | ProviderCapabilities.InlineToolExecution, []);
        public string ProviderType => Type;
        public IProviderTurnExecutor TurnExecutor => this;
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Maintenance must not execute chat turns.");
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult("scope");
    }

    private static async Task<(Guid ConversationId, Guid RunId)> InsertConversationHistoryAsync(
        string connectionString,
        Guid ownerId,
        string systemPrompt = "Follow the durable requirements.",
        int historyRepetitions = 1)
    {
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent, @owner, 'Compaction agent', @system_prompt);
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            VALUES (@conversation, @owner, @agent, 'Compaction history');
            UPDATE execution_scopes SET provider_continuation_id='old-thread',
                provider_continuation_fingerprint=repeat('a',64)
            WHERE conversation_id=@conversation AND kind='ordinary';
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            VALUES
                (gen_random_uuid(), @owner, @conversation, 'user', @old || 'one', clock_timestamp() - interval '6 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'assistant', @old || 'answer one' || @evidence, clock_timestamp() - interval '5 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'user', @old || 'two', clock_timestamp() - interval '4 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'assistant', @old || 'answer two' || @evidence, clock_timestamp() - interval '3 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'user', @old || 'three', clock_timestamp() - interval '2 seconds'),
                (gen_random_uuid(), @owner, @conversation, 'assistant', @old || 'answer three' || @evidence, clock_timestamp() - interval '1 second');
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
        command.Parameters.AddWithValue("evidence", CheckedEvidence);
        command.Parameters.AddWithValue("old", string.Concat(Enumerable.Repeat(OlderRequirement, historyRepetitions)));
        command.Parameters.AddWithValue("system_prompt", systemPrompt);
        await command.ExecuteNonQueryAsync();
        return (conversationId, runId);
    }

    private static async Task<(Guid ConversationId, Guid ToolId)>
        InsertCompactedToolHistoryAsync(string connectionString, Guid ownerId, int resultWords = 45)
    {
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var cutoffMessageId = Guid.NewGuid();
        var completedRunId = Guid.NewGuid();
        var activeRunId = Guid.NewGuid();
        var toolId = Guid.NewGuid();
        var compactionId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent, @owner, 'Tool-pair agent', 'Be precise.');
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            VALUES (@conversation, @owner, @agent, 'Compacted tool history');
            UPDATE execution_scopes SET provider_continuation_id='native-thread',
                provider_continuation_fingerprint=repeat('a',64)
            WHERE conversation_id=@conversation AND kind='ordinary';

            INSERT INTO messages (
                id, owner_user_id, conversation_id, role, content, created_at)
            VALUES (@cutoff, @owner, @conversation, 'user', 'Already summarized.',
                    clock_timestamp() - interval '6 minutes');

            INSERT INTO runs (
                id, owner_user_id, conversation_id, status,
                created_at, started_at, completed_at)
            VALUES (@completed_run, @owner, @conversation, 'succeeded',
                    clock_timestamp() - interval '5 minutes',
                    clock_timestamp() - interval '5 minutes',
                    clock_timestamp() - interval '4 minutes');
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence,
                role, content, created_at)
            VALUES (gen_random_uuid(), @owner, @conversation, @completed_run, 0,
                    'user', 'Inspect the historical payload.',
                    clock_timestamp() - interval '5 minutes');
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, provider_turn_id,
                provider_tool_name, provider_arguments_json, provider_result_content,
                command, status, stdout, stderr, exit_code,
                requested_at, started_at, completed_at)
            VALUES (@tool, @owner, @agent, @conversation, @completed_run,
                    1, 1, 'call-history', gen_random_uuid(), 'exec',
                    jsonb_build_object('payload', repeat('x', 450))::text,
                    repeat('result ', @result_words), 'historical command', 'succeeded',
                    '', '', 0,
                    clock_timestamp() - interval '4 minutes 50 seconds',
                    clock_timestamp() - interval '4 minutes 49 seconds',
                    clock_timestamp() - interval '4 minutes 48 seconds');

            INSERT INTO runs (
                id, owner_user_id, conversation_id, status, created_at, started_at)
            VALUES (@active_run, @owner, @conversation, 'running',
                    clock_timestamp() - interval '1 minute',
                    clock_timestamp() - interval '1 minute');
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence,
                role, content, created_at)
            VALUES (gen_random_uuid(), @owner, @conversation, @active_run, 0,
                    'user', repeat('newest protected request ', 6),
                    clock_timestamp() - interval '1 minute');

            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, trigger_run_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at,
                source_unit_count, source_rendered_tokens, source_digest,
                output_rendered_tokens, context_tokens_before, context_tokens_after,
                context_maximum_tokens, context_usage_unit, model, content,
                recent_content, completed_at)
            VALUES (@compaction, @owner, @conversation, @completed_run, 'succeeded',
                    'ordinary_turn', @cutoff,
                    clock_timestamp() - interval '6 minutes',
                    1, 20, repeat('b', 64), 100, 180, 120, 200, 'tokens',
                    'summary-model', repeat('active summary ', 70), '', clock_timestamp());
            UPDATE execution_scopes
            SET active_compaction_id = @compaction
            WHERE conversation_id = @conversation AND owner_user_id = @owner AND kind='ordinary';
            """, connection);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("cutoff", cutoffMessageId);
        command.Parameters.AddWithValue("completed_run", completedRunId);
        command.Parameters.AddWithValue("active_run", activeRunId);
        command.Parameters.AddWithValue("tool", toolId);
        command.Parameters.AddWithValue("result_words", resultWords);
        command.Parameters.AddWithValue("compaction", compactionId);
        await command.ExecuteNonQueryAsync();
        return (conversationId, toolId);
    }

    private const string OlderRequirement =
        "Preserve this older requirement and its material implementation decision across compaction. ";

    // Of the agent's alone: a summary repeats the user's messages (TaskLedgerMessages.ListAsync), and must still save something.
    private static readonly string CheckedEvidence = string.Concat(Enumerable.Repeat(" The evidence for it was checked and kept.", 12));

    /// <summary>A conversation as one without the task ledger has it: its prompt is short, and no summary repeats the user's messages.</summary>
    private static async Task WithoutLedgerAsync(string connectionString, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("UPDATE runs SET disabled_tools='{ledger}' WHERE conversation_id=@conversation;", connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync();
    }

    private static RecentConversationSummarySource FixtureSummarySource(int historyRepetitions)
    {
        var old = string.Concat(Enumerable.Repeat(OlderRequirement, historyRepetitions));
        return new([
            HarnessMessage.User(old + "one"), HarnessMessage.Assistant(old + "answer one" + CheckedEvidence),
            HarnessMessage.User(old + "two"), HarnessMessage.Assistant(old + "answer two" + CheckedEvidence),
            HarnessMessage.User(old + "three"), HarnessMessage.Assistant(old + "answer three" + CheckedEvidence)]);
    }

    // Preserve the original fixture input room when replacing its 16-token reserve.
    private const int DefaultSummaryReserveIncrease = 9421 - 16;

    private static Microsoft.Extensions.Configuration.IConfiguration CompactionConfiguration(
        string connectionString, string identityKey, string displayName)
    {
        var configuration = PostgresTestSupport.Configuration(connectionString, identityKey, displayName);
        // Keep foreground pressure fixtures small while supplying a separately identified
        // summarizer with the new completion allowance and the same historical input room.
        configuration["Compaction:BaseUrl"] = "http://provider.invalid/";
        configuration["Compaction:Model"] = "test-summary-model";
        configuration["Compaction:RequestTimeoutSeconds"] = "120";
        return configuration;
    }

    private sealed class ExactCompactionPlugin(
        string providerType,
        Guid? limitedProviderId = null,
        int limitedContextMaximum = 200,
        int contextMaximum = 200,
        int? measurementLimit = null,
        int? summaryContextMaximum = null,
        int bytesPerToken = 10) :
        IProviderPlugin,
        IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability
    {
        internal const int ContextMaximum = 200;
        internal const string Summary = "Older requirements and implementation decisions were preserved.";
        internal string? LastCompletionSource { get; private set; }
        internal IReadOnlyList<HarnessMessage>? LastCountedMessages { get; private set; }
        internal List<string> CompletionSources { get; } = [];
        internal List<(int PromptTokens, int RequestedTokens)> CompletionBudgets { get; } = [];
        internal List<int> PromptCounts { get; } = [];
        internal List<(Guid ProviderId, HarnessPromptMeasurementOptions Options)> MeasurementOptions { get; } = [];
        internal string SummaryContent { get; set; } = Summary;
        internal Func<Task>? BeforeCompletion { get; set; }
        internal bool RequireUser { get; set; }
        internal Action<IReadOnlyList<HarnessMessage>>? BeforePromptCount { get; set; }
        internal Func<Task>? DuringModelSupport { get; set; }
        internal int LimitedContextMaximum { get; set; } = limitedContextMaximum;
        internal int? MeasurementLimit { get; set; } = measurementLimit;
        /// <summary>The MCP tools of the run's snapshot, which every count must have; null when it has none.</summary>
        internal string[]? McpTools { get; set; }
        /// <summary>A count may be for a prompt without the task ledger, as a channel for several people has it.</summary>
        internal bool WithoutLedger { get; set; }

        public ProviderPluginDescriptor Descriptor { get; } = new(
            providerType,
            "Exact test provider",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion,
            []);

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(
                new ProviderContextCapability(
                    ProviderContextState.Available,
                    provider.Id == limitedProviderId
                        ? LimitedContextMaximum
                        : provider.Model == "test-summary-model"
                            ? (summaryContextMaximum ?? contextMaximum) + DefaultSummaryReserveIncrease
                            : contextMaximum),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => GetMetadataAsync(provider, cancellationToken);

        // The interface default's answer; the hook observes the caller while a (remote) lookup is outstanding.
        public async Task<HarnessProviderModelSupport> GetModelSupportAsync(
            ProviderConfig provider, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DuringModelSupport is { } during) await during();
            return new HarnessProviderModelSupport(false, false);
        }

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken)
        {
            HarnessTranscript.Validate(messages);
            if (RequireUser && !messages.Any(message => message.Kind == HarnessMessageKind.User))
                throw new ProviderContextDiagnosticException("Native template rejected a request without a user query.");
            BeforePromptCount?.Invoke(messages);
            LastCountedMessages = messages.ToArray();
            var count = Count(messages, bytesPerToken);
            PromptCounts.Add(count);
            return Task.FromResult(count);
        }

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            IReadOnlyList<HarnessToolDefinition> tools,
            HarnessPromptMeasurementOptions options,
            CancellationToken cancellationToken)
        {
            if (WithoutLedger && !ReferenceEquals(HarnessToolCatalog.All, tools))
                Assert.Equal(HarnessToolCatalog.All.Select(tool => tool.Name).Where(name => name != TaskLedgerTool.Name), tools.Select(tool => tool.Name));
            else if (McpTools is null) Assert.Same(HarnessToolCatalog.All, tools);
            else Assert.Equal(McpTools, tools.Where(tool => tool.Mcp is not null).Select(tool => tool.Name));
            MeasurementOptions.Add((provider.Id, options));
            return CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken);
        }

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken)
        {
            HarnessTranscript.Validate(messages);
            if (MeasurementLimit is int limit && Count(messages, bytesPerToken) > limit)
                throw new ProviderPromptMeasurementTooLargeException("Test measurement response exceeded its limit.");
            return Task.FromResult(Count(messages, bytesPerToken));
        }

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            // This fixture supports background plain-text summaries with thinking
            // disabled; no schema, private function, or reasoning budget is modeled.
            Assert.Equal(new HarnessTextCompletionOptions(false), options with { Attribution = null });
            return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
        }

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false), options with { Attribution = null });
            return CompleteNonStreamingAsync(provider, messages, maxCompletionTokens,
                temperature, maxResponseBytes, promptCaching, cancellationToken);
        }

        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken)
        {
            var prompt = Count(messages, bytesPerToken);
            CompletionBudgets.Add((prompt, maxCompletionTokens));
            LastCompletionSource = messages.Last().Content;
            CompletionSources.Add(LastCompletionSource!);
            if (BeforeCompletion is not null) await BeforeCompletion();
            const int completion = 6;
            return new HarnessTextCompletion(
                SummaryContent,
                HarnessFinishReason.Completed,
                new HarnessTextUsage(prompt, completion, prompt + completion));
        }

        internal static int Count(IReadOnlyList<HarnessMessage> messages, int bytesPerToken = 10)
        {
            var bytes = messages.Sum(message =>
                Encoding.UTF8.GetByteCount(message.Content ?? "")
                + Encoding.UTF8.GetByteCount(message.ToolCallId ?? "")
                + message.ToolCalls.Sum(call => Encoding.UTF8.GetByteCount(
                    call.CallId + call.Name + call.ArgumentsJson)));
            return 1 + (bytes + bytesPerToken - 1) / bytesPerToken;
        }
    }

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationCompactionMaintenancePostgreSqlCases1
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OversizedSingleMessageIsFullyCoveredAndCancellationStopsChunkExecution(bool cancel)
        {
            var owner = new CurrentUser(Guid.NewGuid(), "Chunk owner");
            var provider = new ProviderConfig(Guid.NewGuid(), owner.Id, "Compactor", ProviderTypes.Vllm,
                new Uri("https://unused.invalid"), "model", TimeSpan.FromSeconds(10), true, 0);
            var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 4995);
            var service = new ProviderCompactionService(new CompactionPolicySettings(30, 10, 16),
                new ChunkRegistry(provider), new ProviderAdapterCatalog([plugin]));
            var evidence = string.Concat(Enumerable.Repeat("material fact 😀 ", 2000));
            var source = new RecentConversationSummarySource([HarnessMessage.User(evidence)]);
            var admission = await service.GetConversationSummaryAdmissionAsync(provider, CancellationToken.None);
            var prepared = await service.TryPrepareChunkedRecentConversationAsync(provider, source, admission, 4096,
                CancellationToken.None, "Preserve identifiers");
            Assert.NotNull(prepared);
            Assert.NotNull(prepared.Chunks);
            Assert.InRange(prepared.Chunks.Count, 2, 64);
            var reconstructed = new StringBuilder();
            foreach (var chunk in prepared.Chunks)
            {
                Assert.True(chunk.PromptTokens + chunk.RequestedCompletionTokens <= admission.ContextMaximum);
                var text = chunk.Messages.Last().Content!;
                // Each fragment is told the share of the target its result is held to.
                Assert.Equal(Math.Max(RuntimeSettingsDefaults.MinimumSummaryTargetCharacters, 4096 / prepared.Chunks.Count),
                    chunk.TargetCharacters);
                Assert.Contains($"within {chunk.TargetCharacters} characters.", text, StringComparison.Ordinal);
                Assert.DoesNotContain("reference identity", text, StringComparison.Ordinal);
                Assert.Contains("Preserve identifiers", text);
                var start = text.IndexOf("FRAGMENT OFFSET", StringComparison.Ordinal);
                start = text.IndexOf('\n', start) + 1;
                reconstructed.Append(text[start..text.LastIndexOf(ProviderCompactionService.ConversationSourceCloseDelimiter, StringComparison.Ordinal)]);
            }
            Assert.Equal("NEW VERBATIM CONTEXT TO SUMMARIZE:\nUSER:\n" + evidence + "\n", reconstructed.ToString());
            using var cancellation = new CancellationTokenSource();
            if (cancel)
            {
                plugin.BeforeCompletion = () => { cancellation.Cancel(); return Task.CompletedTask; };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    service.SummarizePreparedConversationAsync(provider, prepared, cancellation.Token));
                Assert.Single(plugin.CompletionSources);
            }
            else
            {
                var result = await service.SummarizePreparedConversationAsync(provider, prepared, cancellation.Token);
                Assert.Equal(string.Join("\n\n", Enumerable.Repeat(
                    ExactCompactionPlugin.Summary, prepared.Chunks.Count)), result.Content);
                Assert.Equal(plugin.CompletionSources.Count * 6, result.CompletionTokens);
                Assert.Equal(prepared.Chunks.Count, plugin.CompletionSources.Count);

                // Fragment output past its target is kept whole while the joined
                // summary fits its slot.
                var expanding = await service.TryPrepareChunkedRecentConversationAsync(provider, source, admission,
                    4096, CancellationToken.None);
                Assert.NotNull(expanding);
                Assert.NotNull(expanding.Chunks);
                Assert.True(expanding.Chunks.Count > 1);
                var fragmentCharacters = ProviderCompactionService.MaxConversationSummaryCharacters / expanding.Chunks.Count - 2;
                Assert.True(fragmentCharacters > 4096 / expanding.Chunks.Count * 2);
                plugin.SummaryContent = new string('x', fragmentCharacters);
                var expanded = await service.SummarizePreparedConversationAsync(provider, expanding, CancellationToken.None);
                Assert.Equal(string.Join("\n\n", Enumerable.Repeat(plugin.SummaryContent, expanding.Chunks.Count)),
                    expanded.Content);

                // A joined summary past the slot limit is never truncated or partially returned.
                plugin.SummaryContent = new string('x', ProviderCompactionService.MaxConversationSummaryCharacters / 2 + 1);
                var error = await Assert.ThrowsAsync<CompactionProviderUnavailableException>(() =>
                    service.SummarizePreparedConversationAsync(provider, expanding, CancellationToken.None));
                Assert.Contains("exceeded its slot limit", error.Message, StringComparison.Ordinal);
            }
            var impossible = await service.TryPrepareChunkedRecentConversationAsync(provider, source,
                new ConversationSummaryAdmission(20), 512, CancellationToken.None);
            Assert.Null(impossible);
        }

        [PostgreSqlFact]
        public Task ManualCompactionBypassesThresholdAndPassesHintToAdmittedSummary()
            => VerifyManualCompactionAsync(changeSource: false);

        [PostgreSqlFact]
        public Task StrictUserTemplateCompactsWithValidMeasurementsAndExactFinalAdmission()
            => VerifyManualCompactionAsync(changeSource: false, requireUser: true);

        [PostgreSqlTheory]
        [InlineData("system")]
        [InlineData("steering")]
        [InlineData("provider")]
        [InlineData("settings")]
        public Task CountedContextChangesDuringSummaryPreventPublication(string mutation)
            => VerifyManualCompactionAsync(changeSource: true, mutation: mutation);

        [PostgreSqlFact]
        public Task ManualCompactionRetainsProjectionWhenSourceChangesDuringSummary()
            => VerifyManualCompactionAsync(changeSource: true);

        [PostgreSqlFact]
        public Task ManualCompactionRunsWithoutAnActiveTurnInTheOrdinaryScope()
            => VerifyManualCompactionAsync(changeSource: false, ordinaryScope: true);

        [PostgreSqlFact]
        public Task ManualCompactionCancellationFailsPendingAttemptAndRetainsProjection()
            => VerifyManualCompactionAsync(changeSource: false, cancelDuringSummary: true);

        [PostgreSqlFact]
        public async Task StartupRecoveryFailsPendingCompactionAndRetainsVerbatimContext()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"compaction-recovery-{Guid.NewGuid():N}", "Recovery owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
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
                    INNER JOIN execution_scopes c ON c.conversation_id = cc.conversation_id AND c.kind='ordinary'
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
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"conversation-maintenance-{Guid.NewGuid():N}", "Compaction owner");
            var owner = await TestDatabase.InitializeAsync(configuration);

            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(
                    await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                // This tests publication and receipt savings, not a summary-provider
                // capacity failure. Size summary admission from its actual contract
                // and fixture source while retaining the 200-token foreground model.
                const int historyRepetitions = 4;
                var summaryInput = ProviderCompactionService.BuildRecentConversationMessages(
                    FixtureSummarySource(historyRepetitions),
                    RuntimeSettingsDefaults.DefaultRecentSummaryTargetCharacters);
                var plugin = new ExactCompactionPlugin(provider.Type,
                    summaryContextMaximum: ExactCompactionPlugin.Count(summaryInput) + 16);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var compactionService = new ProviderCompactionService(
                    new CompactionPolicySettings(30, 10, 16),
                    registry,
                    adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(
                    configuration,
                    new CompactionPolicySettings(30, 10, 16),
                    new StaticRuntimeSettingsAccessor(16),
                    adapters,
                    compactionService,
                    broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);

                var (conversationId, runId) = await InsertConversationHistoryAsync(
                    connectionString, owner.Id, historyRepetitions: historyRepetitions);

                await maintenance.TryMaintainConversationAsync(
                    owner.Id, conversationId, runId, provider, CancellationToken.None);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT cc.status, cc.content, cc.recent_content, cc.context_tokens_before,
                           cc.context_tokens_after, cc.context_maximum_tokens,
                           cc.context_usage_unit, cc.source_unit_count,
                           cc.completed_at IS NOT NULL,
                           c.active_compaction_id = cc.id,
                           c.provider_continuation_id, c.provider_continuation_fingerprint,
                           cc.protected_suffix_rendered_tokens, cc.error
                    FROM conversation_compactions cc
                    INNER JOIN execution_scopes c ON c.conversation_id = cc.conversation_id AND c.kind='ordinary'
                    WHERE cc.owner_user_id = @owner AND cc.conversation_id = @conversation
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversationId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetString(0) == "succeeded",
                    reader.IsDBNull(13) ? "Maintenance did not publish a successful candidate." : reader.GetString(13));
                Assert.Equal("", reader.GetString(1));
                Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(2));
                Assert.True(reader.GetInt64(3) > 0);
                Assert.InRange(reader.GetInt64(4), 0, reader.GetInt64(3) - 1);
                Assert.Equal(ExactCompactionPlugin.ContextMaximum, reader.GetInt64(5));
                Assert.Equal("tokens", reader.GetString(6));
                Assert.True(reader.GetInt64(7) >= 1);
                Assert.True(reader.GetBoolean(8));
                Assert.True(reader.GetBoolean(9));
                Assert.True(reader.IsDBNull(10));
                Assert.True(reader.IsDBNull(11));
                Assert.True(reader.GetInt64(12) > 0);
                await reader.DisposeAsync();

                var contextService = new ConversationContextService(
                    configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                Assert.NotNull(await contextService.EstimateAsync(
                    conversationId, owner.Id, null, CancellationToken.None));
                Assert.Single(plugin.LastCountedMessages!, message =>
                    message.Content?.Contains(
                        HarnessTranscript.CompactionBoundaryPrefix,
                        StringComparison.Ordinal) == true);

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
                Assert.Equal(JsonValueKind.Number, item.GetProperty("contextUsageAfter").ValueKind);
                Assert.True(item.GetProperty("active").GetBoolean());
                // The list names the summary's size; its text has a read of its own.
                Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(ExactCompactionPlugin.Summary), item.GetProperty("summaryBytes").GetInt32());
                var text = await client.GetFromJsonAsync<JsonElement>(
                    $"/api/conversations/{conversationId}/compactions/{item.GetProperty("id").GetGuid()}");
                Assert.Equal("", text.GetProperty("archiveContent").GetString());
                Assert.Equal(ExactCompactionPlugin.Summary, text.GetProperty("recentContent").GetString());
                Assert.Empty(text.GetProperty("toolResults").EnumerateArray());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public Task MaintenanceChunksTheWholeEligiblePrefixWhenItExceedsProviderCapacity()
            => VerifyAdmissiblePrefixAsync(insufficientSavings: false);

        [PostgreSqlFact]
        public Task MeasurementOverflowUsesBoundedFragmentsWithoutLeavingHistoryBehind()
            => VerifyAdmissiblePrefixAsync(insufficientSavings: false, measurementOverflow: true);

        [PostgreSqlFact]
        public Task MaintenanceRetainsProjectionWhenReceiptOverheadEliminatesSavings()
            => VerifyAdmissiblePrefixAsync(insufficientSavings: true);
    }

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationCompactionMaintenancePostgreSqlCases2
    {
        [PostgreSqlFact]
        public Task TinyFirstGroupCannotBlockAnOversizedCompletedRun()
            => VerifyAdmissiblePrefixAsync(insufficientSavings: false, oversizedRun: true);

        [PostgreSqlFact]
        public async Task NextMaintenanceRollsPriorSlotsIntoArchiveAndSummarizesOnlyFreshSuffix()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"dual-slot-maintenance-{Guid.NewGuid():N}", "Dual slot owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(
                    await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                // This verifies slot routing, not summarizer chunking. Keep foreground
                // pressure at 200 while allowing the full summarizer contract and source.
                var plugin = new ExactCompactionPlugin(provider.Type, summaryContextMaximum: 1_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(30, 10, 16);
                var compactionService = new ProviderCompactionService(
                    policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(
                    configuration, policy, new StaticRuntimeSettingsAccessor(16), adapters,
                    compactionService, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversationId, firstRunId) = await InsertConversationHistoryAsync(
                    connectionString, owner.Id);

                await maintenance.TryMaintainConversationAsync(
                    owner.Id, conversationId, firstRunId, provider, CancellationToken.None);

                var secondRunId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var append = new NpgsqlCommand("""
                        UPDATE runs
                        SET status = 'succeeded', completed_at = clock_timestamp()
                        WHERE id = @first_run AND owner_user_id = @owner;
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, run_id, run_sequence,
                            role, content, created_at)
                        VALUES (gen_random_uuid(), @owner, @conversation, @first_run, 1,
                                'assistant', 'Completed the formerly protected request.',
                                clock_timestamp());
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, role, content, created_at)
                        VALUES
                            (gen_random_uuid(), @owner, @conversation, 'user',
                             repeat('fresh requirement ', 12), clock_timestamp() + interval '1 second'),
                            (gen_random_uuid(), @owner, @conversation, 'assistant',
                             repeat('fresh answer ', 12), clock_timestamp() + interval '2 seconds');
                        INSERT INTO runs (
                            id, owner_user_id, conversation_id, status, created_at, started_at)
                        VALUES (@second_run, @owner, @conversation, 'running',
                                clock_timestamp() + interval '3 seconds',
                                clock_timestamp() + interval '3 seconds');
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, run_id, run_sequence,
                            role, content, created_at)
                        VALUES (gen_random_uuid(), @owner, @conversation, @second_run, 0,
                                'user', 'Newest protected request.',
                                clock_timestamp() + interval '3 seconds');
                        """, connection);
                    append.Parameters.AddWithValue("first_run", firstRunId);
                    append.Parameters.AddWithValue("second_run", secondRunId);
                    append.Parameters.AddWithValue("owner", owner.Id);
                    append.Parameters.AddWithValue("conversation", conversationId);
                    await append.ExecuteNonQueryAsync();
                }

                await maintenance.TryMaintainConversationAsync(
                    owner.Id, conversationId, secondRunId, provider, CancellationToken.None);

                await using var verifyConnection = new NpgsqlConnection(connectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT cc.parent_compaction_id, cc.content, cc.recent_content,
                           cc.id = c.active_compaction_id
                    FROM conversation_compactions cc
                    INNER JOIN execution_scopes c ON c.conversation_id = cc.conversation_id AND c.kind='ordinary'
                    WHERE cc.owner_user_id = @owner AND cc.conversation_id = @conversation
                    ORDER BY cc.created_at, cc.id;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("conversation", conversationId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.IsDBNull(0));
                Assert.Equal("", reader.GetString(1));
                Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(2));
                Assert.False(reader.GetBoolean(3));
                Assert.True(await reader.ReadAsync());
                Assert.False(reader.IsDBNull(0));
                Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(1));
                Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(2));
                Assert.True(reader.GetBoolean(3));
                Assert.False(await reader.ReadAsync());

                Assert.Equal(3, plugin.CompletionSources.Count);
                Assert.Contains("NEW VERBATIM CONTEXT TO SUMMARIZE", plugin.CompletionSources[1],
                    StringComparison.Ordinal);
                Assert.Contains("NEWER COMPACTED SUMMARY", plugin.CompletionSources[2],
                    StringComparison.Ordinal);
                Assert.DoesNotContain("REFERENCE ONLY", plugin.CompletionSources[1], StringComparison.Ordinal);
                Assert.All(plugin.CompletionSources, source => Assert.DoesNotContain(
                    HarnessTranscript.CompactionBoundaryPrefix, source, StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task NextMaintenanceBoundsAnUpgradedArchiveOnlySummary()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"legacy-slot-maintenance-{Guid.NewGuid():N}", "Legacy slot owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(
                    await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 1_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(1, 10, 16);
                var compactionService = new ProviderCompactionService(
                    policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(
                    configuration, policy, new StaticRuntimeSettingsAccessor(16), adapters,
                    compactionService, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversationId, runId) = await InsertConversationHistoryAsync(
                    connectionString, owner.Id);
                var legacyCompactionId = Guid.NewGuid();

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        WITH cutoff AS (
                            SELECT id, created_at
                            FROM messages
                            WHERE owner_user_id = @owner AND conversation_id = @conversation
                              AND run_id IS NULL AND role = 'assistant'
                            ORDER BY created_at, id
                            LIMIT 1
                        )
                        INSERT INTO conversation_compactions (
                            id, owner_user_id, conversation_id, status,
                            cutoff_kind, cutoff_source_id, cutoff_created_at,
                            source_unit_count, source_rendered_tokens, source_digest,
                            output_rendered_tokens, model, content, recent_content, completed_at)
                        SELECT @compaction, @owner, @conversation, 'succeeded',
                               'ordinary_turn', cutoff.id, cutoff.created_at,
                               1, 20, repeat('b', 64), 10, 'legacy-summary-model',
                               repeat('Legacy single-slot summary.', 20), '', clock_timestamp()
                        FROM cutoff;
                        UPDATE execution_scopes
                        SET active_compaction_id = @compaction
                        WHERE conversation_id = @conversation AND owner_user_id = @owner AND kind='ordinary';
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("conversation", conversationId);
                    seed.Parameters.AddWithValue("compaction", legacyCompactionId);
                    Assert.Equal(2, await seed.ExecuteNonQueryAsync());
                }

                await maintenance.TryMaintainConversationAsync(
                    owner.Id, conversationId, runId, provider, CancellationToken.None);

                Assert.Equal(2, plugin.CompletionSources.Count);
                Assert.Contains("NEW VERBATIM CONTEXT TO SUMMARIZE", plugin.CompletionSources[0],
                    StringComparison.Ordinal);
                Assert.Contains("OLDER ARCHIVE SUMMARY:\nLegacy single-slot summary.",
                    plugin.CompletionSources[1], StringComparison.Ordinal);
                Assert.Contains("within 4096 characters", plugin.CompletionSources[1],
                    StringComparison.Ordinal);

                await using var verifyConnection = new NpgsqlConnection(connectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT cc.parent_compaction_id, cc.content, cc.recent_content
                    FROM execution_scopes c
                    INNER JOIN conversation_compactions cc ON cc.id = c.active_compaction_id
                    WHERE c.conversation_id = @conversation AND c.kind='ordinary' AND c.owner_user_id = @owner;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("conversation", conversationId);
                verify.Parameters.AddWithValue("owner", owner.Id);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(legacyCompactionId, reader.GetGuid(0));
                Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(1));
                // So small a context has room only for the line that names the user's messages.
                Assert.Equal($"{ExactCompactionPlugin.Summary}\n\n{TaskLedgerTexts.SummaryOlder(2)}", reader.GetString(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ToolPairMaintenanceCountsTheActiveConversationSummary()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"tool-pair-after-conversation-{Guid.NewGuid():N}",
                "Tool-pair owner");
            var owner = await TestDatabase.InitializeAsync(configuration);

            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(
                    await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 4_000, bytesPerToken: 1) { WithoutLedger = true };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                var compactionService = new ProviderCompactionService(
                    policy, registry, adapters);
                var maintenance = new ToolPairCompactionMaintenance(
                    configuration, policy, adapters, compactionService,
                    NullLogger<ToolPairCompactionMaintenance>.Instance);
                var (conversationId, toolId) = await InsertCompactedToolHistoryAsync(
                    connectionString, owner.Id, resultWords: 230);
                await WithoutLedgerAsync(connectionString, conversationId);

                await maintenance.MaintainConversationAsync(
                    owner.Id, conversationId, provider, DateTime.UtcNow,
                    CancellationToken.None);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT te.provider_pair_summary,
                           te.provider_pair_compacted_at IS NOT NULL,
                           c.provider_continuation_id,
                           c.provider_continuation_fingerprint
                    FROM tool_executions te
                    INNER JOIN execution_scopes c ON c.conversation_id = te.conversation_id AND c.kind='ordinary'
                    WHERE te.id = @tool AND te.owner_user_id = @owner;
                    """, connection);
                command.Parameters.AddWithValue("tool", toolId);
                command.Parameters.AddWithValue("owner", owner.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(ExactCompactionPlugin.Summary, reader.GetString(0));
                Assert.True(reader.GetBoolean(1));
                Assert.True(reader.IsDBNull(2));
                Assert.True(reader.IsDBNull(3));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ActiveRunCompactionMeasuresWholeSuffixesWithLogarithmicProviderCalls()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"active-suffix-{Guid.NewGuid():N}", "Suffix owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 20_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 1000, 16);
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversationId, runId) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO tool_executions (
                            id, owner_user_id, agent_id, conversation_id, run_id,
                            sequence, run_sequence, provider_call_id, provider_turn_id,
                            provider_tool_name, provider_arguments_json, provider_result_content,
                            command, status, stdout, stderr, exit_code,
                            requested_at, started_at, completed_at)
                        SELECT gen_random_uuid(), @owner, c.agent_id, c.id, @run,
                               n, n, 'iteration-' || n, gen_random_uuid(),
                               'exec', '{}', repeat('iteration evidence ', 10),
                               'inspect', 'succeeded', '', '', 0,
                               clock_timestamp(), clock_timestamp(), clock_timestamp()
                        FROM conversations c CROSS JOIN generate_series(1, 256) n
                        WHERE c.id=@conversation;
                        """, connection);
                    insert.Parameters.AddWithValue("owner", owner.Id);
                    insert.Parameters.AddWithValue("conversation", conversationId);
                    insert.Parameters.AddWithValue("run", runId);
                    Assert.Equal(256, await insert.ExecuteNonQueryAsync());
                }
                var result = await maintenance.MaintainAtBoundaryAsync(owner.Id, conversationId, runId, provider,
                    new ContextRequestMeasurement(256, DateTimeOffset.UtcNow, 19_000, 20_000, "tokens", 1000, true),
                    CancellationToken.None);
                Assert.Equal("compacted", result.Status);
                Assert.Equal(ConversationCompactionProjection.ProviderTurnKind, result.CutoffKind);
                Assert.True(result.ProtectedSuffixUsage >= 1000);
                // Includes canonical before, baseline, source, and both after checks.
                // The old one-call-per-group implementation exceeds 256 calls here.
                Assert.InRange(plugin.PromptCounts.Count, 5, 24);
                var retainedCalls = plugin.LastCountedMessages!.SelectMany(message => message.ToolCalls).ToArray();
                Assert.InRange(retainedCalls.Length, 2, 255);
                Assert.Equal("iteration-256", retainedCalls[^1].CallId);
                Assert.Single(plugin.LastCountedMessages!, message =>
                    message.Kind == HarnessMessageKind.User && message.Content == "Continue with the newest verbatim request.");
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        // Run-less ordinary turns precede the large run when ordinaryHistory is set; later
        // short runs follow it, the last one still running (the trigger) when activeRun is set.
        [PostgreSqlTheory]
        [InlineData(true, 3, false, 256, ConversationCompactionProjection.ProviderTurnKind)]
        [InlineData(false, 3, false, 256, ConversationCompactionProjection.ProviderTurnKind)]
        [InlineData(true, 3, false, 64, ConversationCompactionProjection.OrdinaryTurnKind)]
        [InlineData(true, 0, false, 256, ConversationCompactionProjection.ProviderTurnKind)]
        [InlineData(false, 0, false, 256, ConversationCompactionProjection.ProviderTurnKind)]
        [InlineData(true, 3, true, 256, ConversationCompactionProjection.ProviderTurnKind)]
        [InlineData(false, 1, true, 256, ConversationCompactionProjection.ProviderTurnKind)]
        public async Task CompactionSplitsACompletedRunThatWouldOverrunTheProtectedSuffix(
            bool ordinaryHistory, int laterRuns, bool activeRun, int iterations, string expectedCutoffKind)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"completed-split-{Guid.NewGuid():N}", "Completed split owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                // Protected target 1,000 tokens; its cap is 25% of the 20,000-token window.
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 20_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 1000, 16);
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversationId, largeRunId) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                var activeRunId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    // One completed run of many provider turns, then the short later runs.
                    // Without ordinary history, whole groups leave no prefix before the large run.
                    await using var history = new NpgsqlCommand("""
                        DELETE FROM messages WHERE conversation_id=@conversation AND run_id IS NULL AND NOT @ordinary;
                        UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
                        INSERT INTO tool_executions (
                            id, owner_user_id, agent_id, conversation_id, run_id,
                            sequence, run_sequence, provider_call_id, provider_turn_id,
                            provider_tool_name, provider_arguments_json, provider_result_content,
                            command, status, stdout, stderr, exit_code,
                            requested_at, started_at, completed_at)
                        SELECT gen_random_uuid(), @owner, c.agent_id, c.id, @run,
                               n, n, 'iteration-' || n, gen_random_uuid(),
                               'exec', '{}', repeat('iteration evidence ', 20),
                               'inspect', 'succeeded', '', '', 0,
                               clock_timestamp(), clock_timestamp(), clock_timestamp()
                        FROM conversations c CROSS JOIN generate_series(1, @iterations) n
                        WHERE c.id=@conversation;
                        WITH later AS (
                            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                            SELECT CASE WHEN @active AND n = @later_runs THEN @active_run ELSE gen_random_uuid() END,
                                   @owner, @conversation,
                                   CASE WHEN @active AND n = @later_runs THEN 'running' ELSE 'succeeded' END,
                                   clock_timestamp() + n * interval '1 second',
                                   CASE WHEN @active AND n = @later_runs THEN NULL
                                        ELSE clock_timestamp() + n * interval '1 second' END
                            FROM generate_series(1, @later_runs) n
                            RETURNING id, started_at)
                        INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                        SELECT gen_random_uuid(), @owner, @conversation, id, 0, 'user', 'Short follow-up.', started_at
                        FROM later;
                        """, connection);
                    history.Parameters.AddWithValue("owner", owner.Id);
                    history.Parameters.AddWithValue("conversation", conversationId);
                    history.Parameters.AddWithValue("run", largeRunId);
                    history.Parameters.AddWithValue("ordinary", ordinaryHistory);
                    history.Parameters.AddWithValue("iterations", iterations);
                    history.Parameters.AddWithValue("later_runs", laterRuns);
                    history.Parameters.AddWithValue("active", activeRun);
                    history.Parameters.AddWithValue("active_run", activeRunId);
                    await history.ExecuteNonQueryAsync();
                }
                Task<ConversationCompactionOutcome> CompactOnceAsync() => activeRun
                    ? maintenance.CompactAsync(owner.Id, conversationId, activeRunId, provider, null, CancellationToken.None)
                    : maintenance.CompactOrdinaryAsync(owner.Id, conversationId, provider, CancellationToken.None);

                var result = await CompactOnceAsync();

                Assert.Equal("compacted", result.Status);
                Assert.Equal(expectedCutoffKind, result.CutoffKind);
                if (expectedCutoffKind == ConversationCompactionProjection.ProviderTurnKind)
                {
                    Assert.InRange(result.ProtectedSuffixUsage!.Value, 1000, 20_000 / 4);
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var cutoffRun = new NpgsqlCommand(
                        "SELECT DISTINCT run_id FROM tool_executions WHERE provider_turn_id=@turn", connection);
                    cutoffRun.Parameters.AddWithValue("turn", result.CutoffSourceId!.Value);
                    Assert.Equal(largeRunId, await cutoffRun.ExecuteScalarAsync());
                }
                // The published cutoff projects cleanly for the next maintenance pass.
                var next = await CompactOnceAsync();
                Assert.NotEqual("failed", next.Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public Task BytePressureAcceptsRetainedArgumentsOutsideTheContentBudget()
            => VerifyBytePressureBatchAsync(oversizedContent: false);

        [PostgreSqlFact]
        public Task BytePressureRejectsAnIndivisibleOversizedContentBatchWithoutSummarizing()
            => VerifyBytePressureBatchAsync(oversizedContent: true);

        // A 1,048,576-token window at a realistic 4 bytes per token: about 3 MiB of
        // history crosses the 70% token trigger. Maintenance must measure it in
        // tokens, summarize the eligible prefix in admissible fragments, keep the
        // protected suffix, and leave usage well below the trigger without rework.
        [PostgreSqlFact]
        public async Task LargeTranscriptTokenCompactionChunksAdmissibleSummariesAndConverges()
        {
            const int window = 1_048_576;
            const int exchanges = 64;
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"large-token-{Guid.NewGuid():N}", "Large token owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: window, bytesPerToken: 4);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings();
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var conversationId = Guid.NewGuid();
                var runId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO agents (id, owner_user_id, name, system_prompt)
                        VALUES (@agent, @owner, 'Large history agent', 'Follow the durable requirements.');
                        INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model)
                        VALUES (@conversation, @owner, @agent, 'Large history', @provider, @model);
                        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                        SELECT gen_random_uuid(), @owner, @conversation, role,
                               CASE WHEN role = 'user'
                                   THEN 'REQUEST_' || lpad(n::text, 3, '0') || ' ' || repeat('Update the parser and keep the tests passing. ', 20)
                                   ELSE 'EXCHANGE_' || lpad(n::text, 3, '0') || ' ' || repeat('The build output and edited file contents follow for review. ', 790)
                               END,
                               clock_timestamp() - make_interval(secs => (@exchanges - n) * 2 + CASE WHEN role = 'user' THEN 2 ELSE 1 END)
                        FROM generate_series(1, @exchanges) n CROSS JOIN (VALUES ('user'), ('assistant')) AS roles(role);
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                        VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                        INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                        VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user',
                                'Continue with the newest verbatim request.');
                        """, connection);
                    command.Parameters.AddWithValue("agent", Guid.NewGuid());
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", conversationId);
                    command.Parameters.AddWithValue("provider", provider.Id);
                    command.Parameters.AddWithValue("model", provider.Model);
                    command.Parameters.AddWithValue("run", runId);
                    command.Parameters.AddWithValue("exchanges", exchanges);
                    await command.ExecuteNonQueryAsync();
                }
                var trigger = ConversationCompactionPlanner.TriggerTokens(window, policy.TriggerPercentage);

                var result = await maintenance.MaintainAtBoundaryAsync(owner.Id, conversationId, runId, provider,
                    new ContextRequestMeasurement(1, DateTimeOffset.UtcNow, 800_000, window, "tokens", 16, true),
                    CancellationToken.None);

                Assert.Equal("compacted", result.Status);
                Assert.Equal("tokens", result.UsageUnit);
                Assert.True(result.UsageBefore >= trigger, $"Compaction began at {result.UsageBefore} tokens.");
                Assert.True(result.UsageAfter < trigger / 4, $"Compaction left {result.UsageAfter} tokens.");
                Assert.True(result.ProtectedSuffixUsage >= policy.ProtectedSuffixTokens);
                // The multi-MiB prefix exceeds the summarizer's 1 MiB source bound, so
                // it is summarized in independently admitted chronological fragments.
                Assert.True(plugin.CompletionSources.Count > 1);
                Assert.All(plugin.CompletionSources, source => Assert.True(
                    Encoding.UTF8.GetByteCount(source) <= ProviderCompactionService.MaxSourceTranscriptBytes + 4096));
                Assert.Contains(plugin.CompletionSources, source => source.Contains("EXCHANGE_001 ", StringComparison.Ordinal));
                var projected = plugin.LastCountedMessages!;
                Assert.DoesNotContain(projected, message => message.Content?.Contains("EXCHANGE_001 ", StringComparison.Ordinal) == true);
                Assert.Contains(projected, message => message.Content?.StartsWith($"EXCHANGE_{exchanges:D3} ", StringComparison.Ordinal) == true);
                Assert.Contains(projected, message => message.Content == "Continue with the newest verbatim request.");
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var record = new NpgsqlCommand("""
                        SELECT context_usage_unit, context_maximum_tokens FROM conversation_compactions
                        WHERE conversation_id=@conversation AND status='succeeded'
                        """, connection);
                    record.Parameters.AddWithValue("conversation", conversationId);
                    await using var reader = await record.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("tokens", reader.GetString(0));
                    Assert.Equal(window, Convert.ToInt64(reader.GetValue(1)));
                    Assert.False(await reader.ReadAsync());
                }

                // The next boundary measures the compacted request below the trigger and
                // does not plan or summarize again.
                var completions = plugin.CompletionSources.Count;
                var again = await maintenance.MaintainAtBoundaryAsync(owner.Id, conversationId, runId, provider,
                    new ContextRequestMeasurement(2, DateTimeOffset.UtcNow, result.UsageAfter!.Value, window, "tokens", 16, true),
                    CancellationToken.None);
                Assert.Equal("not_needed", again.Status);
                Assert.Equal(completions, plugin.CompletionSources.Count);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        // Native continuation has no tokenizer: its maintenance keeps the labeled UTF-8
        // storage-pressure maximum of 1 MiB, unaffected by the deferred text bound.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NativeStoragePressureKeepsItsOneMebibyteByteMaximum(bool aboveTrigger)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"native-pressure-{Guid.NewGuid():N}", "Native pressure owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 1_048_576, summaryContextMaximum: 1_048_576);
                var native = provider with { Type = NativePressurePlugin.Type };
                var adapters = new ProviderAdapterCatalog([plugin, new NativePressurePlugin()]);
                var policy = new CompactionPolicySettings();
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                // 70% of 1 MiB is 734,004 bytes.
                var historyBytes = aboveTrigger ? 800_000 : 600_000;
                var (conversationId, runId) = await InsertConversationHistoryAsync(connectionString, owner.Id,
                    historyRepetitions: historyBytes / (6 * OlderRequirement.Length));

                await maintenance.TryMaintainConversationAsync(owner.Id, conversationId, runId, native, CancellationToken.None);

                Assert.Empty(plugin.PromptCounts);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var record = new NpgsqlCommand("""
                    SELECT context_usage_unit, context_tokens_before, context_maximum_tokens FROM conversation_compactions
                    WHERE conversation_id=@conversation AND status='succeeded'
                    """, connection);
                record.Parameters.AddWithValue("conversation", conversationId);
                await using var reader = await record.ExecuteReaderAsync();
                Assert.Equal(aboveTrigger, await reader.ReadAsync());
                if (!aboveTrigger)
                {
                    Assert.Empty(plugin.CompletionSources);
                    return;
                }
                Assert.Equal("utf8_bytes", reader.GetString(0));
                Assert.True(Convert.ToInt64(reader.GetValue(1)) >= 734_004);
                Assert.Equal(HarnessProviderLimits.MaxNativeContextContentBytes, Convert.ToInt64(reader.GetValue(2)));
                Assert.Equal(1_048_576, HarnessProviderLimits.MaxNativeContextContentBytes);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task BoundaryTransientPressureCannotMasqueradeAsDurableCompactionSavings()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = CompactionConfiguration(
                connectionString, $"boundary-savings-{Guid.NewGuid():N}", "Savings owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var registry = new ProviderRegistryStore(configuration);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000)
                {
                    SummaryContent = new string('s', 2_000)
                };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                var service = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, service, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance);
                var (conversationId, runId) = await InsertConversationHistoryAsync(connectionString, owner.Id);
                var quiet = await maintenance.MaintainAtBoundaryAsync(owner.Id, conversationId, runId, provider,
                    new ContextRequestMeasurement(1, DateTimeOffset.UtcNow, 100, 10_000, "tokens", 1000, true),
                    CancellationToken.None);
                Assert.Equal("not_needed", quiet.Status);
                Assert.Empty(plugin.PromptCounts);
                Assert.Empty(plugin.CompletionSources);

                // Model input pressure may include live pixels and transient metadata
                // that are absent from both durable before/after projections.
                var result = await maintenance.MaintainAtBoundaryAsync(owner.Id, conversationId, runId, provider,
                    new ContextRequestMeasurement(2, DateTimeOffset.UtcNow, 9000, 10_000, "tokens", 1000, true),
                    CancellationToken.None);
                Assert.Equal("not_needed", result.Status);
                Assert.True(result.UsageAfter >= result.UsageBefore);
                Assert.Single(plugin.CompletionSources);
                Assert.True(plugin.PromptCounts[0] < 9000);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT c.active_compaction_id, cc.context_tokens_before, cc.error,
                           cc.status, c.provider_continuation_id,
                           (SELECT count(*) FROM messages m WHERE m.conversation_id=c.conversation_id),
                           (SELECT count(*) FROM messages m WHERE m.conversation_id=c.conversation_id
                            AND m.run_id IS NULL AND m.content LIKE 'Preserve this older requirement%')
                    FROM execution_scopes c JOIN conversation_compactions cc ON cc.conversation_id=c.conversation_id
                    WHERE c.conversation_id=@conversation AND c.kind='ordinary';
                    """, connection);
                verify.Parameters.AddWithValue("conversation", conversationId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.IsDBNull(0));
                Assert.Equal(plugin.PromptCounts[0], reader.GetInt64(1));
                Assert.Contains("did not reduce projected context usage", reader.GetString(2));
                Assert.Equal("failed", reader.GetString(3));
                Assert.Equal("old-thread", reader.GetString(4));
                Assert.Equal(7, reader.GetInt64(5));
                Assert.Equal(6, reader.GetInt64(6));
                Assert.False(await reader.ReadAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
