using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ToolPairAccountingTests
{
    // The results alone are below the trigger of 14,000. One summary would leave the context above a fifth below it.
    [PostgreSqlFact]
    public Task LinkedAssistantTextContributesToPressure() =>
        CheckAsync(assistantBytes: 5_000, resultBytes: 5_000, expectedSummaries: 2);

    [PostgreSqlFact]
    public Task StrictUserTemplateAcceptsEveryToolPairMeasurementWindow() =>
        CheckAsync(assistantBytes: 5_000, resultBytes: 5_000, expectedSummaries: 2);

    [PostgreSqlFact]
    public Task SharedAssistantTextIsCountedOnlyOnce() =>
        CheckAsync(assistantBytes: 5_000, resultBytes: 2_000, expectedSummaries: 0);

    // Every summary makes the provider read the conversation again from there on, so none is made when all of them would
    // not bring the context a fifth below the trigger: here to 11,200.
    [PostgreSqlTheory]
    [InlineData(20_000, 1)]
    [InlineData(11_000, 2_500)]
    public Task ResultsThatCannotMakeEnoughRoomAreLeftToTheConversationsCompaction(int assistantBytes, int resultBytes) =>
        CheckAsync(assistantBytes, resultBytes, expectedSummaries: 0);

    // Without a compaction that works, the context would only grow until no request fits: some room is better than none.
    [PostgreSqlFact]
    public Task ResultsAreSummarizedAnywayWhenTheConversationsCompactionFailed() =>
        CheckAsync(assistantBytes: 11_000, resultBytes: 2_500, expectedSummaries: 2, compactionFailed: true);

    // A result that is shorter than a summary is none that could help, whatever the text beside it takes.
    [PostgreSqlFact]
    public Task RetainedAssistantTextCannotMakeAnExpandingPairSummaryLookUseful() =>
        CheckAsync(assistantBytes: 20_000, resultBytes: 1, expectedSummaries: 0, compactionFailed: true);

    // One of the two makes the room, so the other stays as it is.
    [PostgreSqlFact]
    public Task APassEndsWhenItHasMadeTheRoom() =>
        CheckAsync(assistantBytes: 1, resultBytes: 7_000, expectedSummaries: 1);

    [PostgreSqlFact]
    public Task NativeMaintenanceCountsSummariesInsteadOfRetainedRawPayloads() =>
        CheckAsync(assistantBytes: 1, resultBytes: 5_000, expectedSummaries: 1, native: true);

    // Below the trigger the one window is the whole current context; above it the
    // per-pair call and pair windows follow that count.
    [PostgreSqlTheory]
    [InlineData(100, 0)]
    [InlineData(7_000, 1)]
    public Task MalformedStoredArgumentsUseSafeCallAndPairedEvidenceInEveryMeasurementWindow(int resultBytes, int summaries) =>
        CheckAsync(assistantBytes: 1, resultBytes, expectedSummaries: summaries, malformed: true);

    // The trigger is the exact count of the current context. Here it is below 70% of
    // 20,000 while the old per-window sum (which counts the anchor user turn twice) was
    // above it and summarized a pair; then growth past the trigger summarizes.
    [PostgreSqlFact]
    public async Task ExactCountBelowTheTriggerSummarizesNothingUntilTheContextGrowsPastIt()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"pair-boundary-{Guid.NewGuid():N}", "Pair boundary owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(
                await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new CountingPlugin(provider.Type);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var policy = new CompactionPolicySettings(70, 10, 16);
            var maintenance = new ToolPairCompactionMaintenance(configuration, policy, adapters,
                new ProviderCompactionService(policy, registry, adapters),
                NullLogger<ToolPairCompactionMaintenance>.Instance);
            var conversation = Guid.NewGuid();
            var activeRun = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Boundary', 'System.');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Boundary');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at)
                VALUES (@run, @owner, @conversation, 'succeeded', now() - interval '5 minutes',
                        now() - interval '5 minutes', now() - interval '4 minutes');
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', repeat('u', @room), now() - interval '5 minutes'),
                       (@assistant, @owner, @conversation, @run, 1, 'assistant', 'a', now() - interval '4 minutes');
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, assistant_message_id, provider_tool_name,
                    provider_arguments_json, provider_result_content,
                    command, status, stdout, stderr, exit_code, requested_at, started_at, completed_at)
                SELECT gen_random_uuid(), @owner, @agent, @conversation, @run, n, n + 1,
                       'call-' || n::text, @turn, @assistant, 'exec', '{}', repeat('r', 4000),
                       'recorded command', 'succeeded', '', '', 0,
                       now() - interval '4 minutes', now() - interval '4 minutes', now() - interval '4 minutes'
                FROM generate_series(1,2) n;
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@active_run, @owner, @conversation, 'running', now());
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (gen_random_uuid(), @owner, @conversation, @active_run, 0, 'user', repeat('v', 1000));
                """, connection))
            {
                command.Parameters.AddWithValue("agent", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("run", Guid.NewGuid());
                command.Parameters.AddWithValue("active_run", activeRun);
                // With the ledger's text in the system prompt the count stays where the two bounds below expect it.
                command.Parameters.AddWithValue("room", 3_000 - TaskLedgerTexts.ChatPrompt.Length);
                command.Parameters.AddWithValue("assistant", Guid.NewGuid());
                command.Parameters.AddWithValue("turn", Guid.NewGuid());
                await command.ExecuteNonQueryAsync();
            }
            async Task<long> SummariesAsync()
            {
                await using var count = new NpgsqlCommand("""
                    SELECT count(*) FROM tool_executions
                    WHERE conversation_id=@conversation AND provider_pair_summary IS NOT NULL;
                    """, connection);
                count.Parameters.AddWithValue("conversation", conversation);
                return (long)(await count.ExecuteScalarAsync())!;
            }

            await maintenance.MaintainConversationAsync(owner.Id, conversation, provider, DateTime.UtcNow, CancellationToken.None);
            Assert.Equal((0L, 0), (await SummariesAsync(), plugin.Completions));
            var exact = Assert.Single(plugin.Counted);
            Assert.InRange(1 + HarnessTranscript.MeasureUtf8(exact), 12_000, 13_999);

            // The current turn grows by 4,000 tokens: the exact count passes 14,000.
            await using (var grow = new NpgsqlCommand(
                "UPDATE messages SET content=repeat('v', 5000) WHERE run_id=@active_run", connection))
            {
                grow.Parameters.AddWithValue("active_run", activeRun);
                await grow.ExecuteNonQueryAsync();
            }
            plugin.Counted.Clear();
            await maintenance.MaintainConversationAsync(owner.Id, conversation, provider, DateTime.UtcNow, CancellationToken.None);
            Assert.InRange(1 + HarnessTranscript.MeasureUtf8(plugin.Counted[0]), 14_000, 20_000);
            Assert.Equal(2, plugin.Completions);
            Assert.Equal(2L, await SummariesAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task CheckAsync(
        int assistantBytes, int resultBytes, int expectedSummaries,
        bool native = false, bool malformed = false, bool compactionFailed = false)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"pair-accounting-{Guid.NewGuid():N}", "Pair accounting owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(
                await registry.GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new CountingPlugin(provider.Type);
            var adapters = new ProviderAdapterCatalog([plugin, new NativePlugin()]);
            var policy = new CompactionPolicySettings(70, 10, 16);
            var service = new ProviderCompactionService(policy, registry, adapters);
            var maintenance = new ToolPairCompactionMaintenance(configuration, policy, adapters, service,
                NullLogger<ToolPairCompactionMaintenance>.Instance);
            var conversation = Guid.NewGuid();
            var activeRun = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Accounting', 'System.');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Accounting');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at)
                VALUES (@run, @owner, @conversation, 'succeeded', now() - interval '5 minutes',
                        now() - interval '5 minutes', now() - interval '4 minutes');
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Old request.', now() - interval '5 minutes'),
                       (@assistant, @owner, @conversation, @run, 1, 'assistant', repeat('a', @assistant_bytes), now() - interval '4 minutes');
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, assistant_message_id, provider_tool_name,
                    provider_arguments_json, provider_result_content, provider_pair_summary,
                    provider_pair_summarized_at, provider_pair_compacted_at,
                    command, status, stdout, stderr, exit_code, error, requested_at, started_at, completed_at)
                SELECT gen_random_uuid(), @owner, @agent, @conversation, @run, n, n + 1,
                       'call-' || n::text, @turn, @assistant, 'exec',
                       CASE WHEN @malformed AND n=1 THEN '{bad' ELSE '{}' END,
                       CASE WHEN @native AND n=1 THEN repeat('r', 900000) ELSE repeat('r', @result_bytes) END,
                       CASE WHEN @native AND n=1 THEN 'Previously summarized.' ELSE NULL END,
                       CASE WHEN @native AND n=1 THEN now() ELSE NULL END,
                       CASE WHEN @native AND n=1 THEN now() ELSE NULL END,
                       CASE WHEN @malformed AND n=1 THEN NULL ELSE 'recorded command' END,
                       CASE WHEN @malformed AND n=1 THEN 'malformed_arguments' ELSE 'succeeded' END,
                       '', '', CASE WHEN @malformed AND n=1 THEN NULL ELSE 0 END,
                       CASE WHEN @malformed AND n=1 THEN 'Arguments were invalid JSON' ELSE NULL END,
                       now() - interval '4 minutes', now() - interval '4 minutes', now() - interval '4 minutes'
                FROM generate_series(1,2) n;
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@active_run, @owner, @conversation, 'running', now());
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (gen_random_uuid(), @owner, @conversation, @active_run, 0, 'user', repeat('l', @room));
                """, connection))
            {
                command.Parameters.AddWithValue("agent", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("run", Guid.NewGuid());
                command.Parameters.AddWithValue("active_run", activeRun);
                command.Parameters.AddWithValue("assistant", Guid.NewGuid());
                command.Parameters.AddWithValue("turn", Guid.NewGuid());
                // With the ledger's text in the system prompt the context stays at the size the cases are made for.
                command.Parameters.AddWithValue("room", 3_000 - TaskLedgerTexts.ChatPrompt.Length);
                command.Parameters.AddWithValue("assistant_bytes", assistantBytes);
                command.Parameters.AddWithValue("result_bytes", resultBytes);
                command.Parameters.AddWithValue("native", native);
                command.Parameters.AddWithValue("malformed", malformed);
                await command.ExecuteNonQueryAsync();
            }

            if (compactionFailed)
            {
                await using var scope = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
                scope.Parameters.AddWithValue("run", activeRun);
                await ConversationMaintenanceFailures.RecordAsync(connectionString, owner.Id, conversation, (Guid)(await scope.ExecuteScalarAsync())!,
                    "conversation", "summarization", provider, new InvalidOperationException("No summary."), CancellationToken.None);
            }
            await maintenance.MaintainConversationAsync(owner.Id, conversation,
                native ? provider with { Type = "native-accounting" } : provider,
                DateTime.UtcNow, CancellationToken.None);
            await using var count = new NpgsqlCommand("""
                SELECT count(*) FROM tool_executions
                WHERE conversation_id=@conversation AND owner_user_id=@owner AND provider_pair_summary IS NOT NULL;
                """, connection);
            count.Parameters.AddWithValue("conversation", conversation);
            count.Parameters.AddWithValue("owner", owner.Id);
            Assert.Equal((long)expectedSummaries, await count.ExecuteScalarAsync());
            Assert.Equal(native ? 0 : expectedSummaries, plugin.Completions);
            if (malformed)
            {
                // The whole-context count carries the full pair; above the trigger the
                // call window (no result) and the pair window follow (a summary's own window aside).
                var windows = plugin.Counted.Where(messages => messages.SelectMany(m => m.ToolCalls).Any(c => c.CallId == "call-1"
                    && c.ArgumentsJson != HarnessTranscript.SummaryDerivedArguments())).ToArray();
                int[] expected = expectedSummaries == 1 ? [resultBytes, 0, resultBytes] : [resultBytes];
                Assert.Equal(expected, windows.Select(window =>
                {
                    var call = Assert.Single(window.SelectMany(m => m.ToolCalls), c => c.CallId == "call-1");
                    Assert.Equal("{}", call.ArgumentsJson);
                    using var result = JsonDocument.Parse(Assert.Single(window,
                        m => m.Kind == HarnessMessageKind.ToolResult && m.ToolCallId == "call-1").Content!);
                    Assert.Equal("{bad", result.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
                    return result.RootElement.GetProperty("receivedResult").GetString()!.Length;
                }));
                await using var original = new NpgsqlCommand("""
                    SELECT provider_arguments_json, provider_result_content, status, command
                    FROM tool_executions WHERE conversation_id=@conversation AND provider_call_id='call-1';
                    """, connection);
                original.Parameters.AddWithValue("conversation", conversation);
                await using var reader = await original.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("{bad", reader.GetString(0));
                Assert.Equal(new string('r', resultBytes), reader.GetString(1));
                Assert.Equal("malformed_arguments", reader.GetString(2));
                Assert.True(reader.IsDBNull(3));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private sealed class NativePlugin : IProviderPlugin, IProviderNativeContinuationCapability,
        IProviderInlineToolExecutionCapability, IProviderChatCapability, IProviderTurnExecutor
    {
        public ProviderPluginDescriptor Descriptor { get; } = new("native-accounting", "Native accounting",
            ProviderCapabilities.Chat | ProviderCapabilities.NativeContinuation | ProviderCapabilities.Tools | ProviderCapabilities.InlineToolExecution, []);
        public string ProviderType => "native-accounting";
        public IProviderTurnExecutor TurnExecutor => this;
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Maintenance must not execute chat turns.");
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult("scope");
    }

    private sealed class CountingPlugin(string type) : IProviderPlugin,
        IProviderPromptMetricsCapability, IProviderTextCompletionCapability
    {
        internal List<IReadOnlyList<HarnessMessage>> Counted { get; } = [];
        internal int Completions { get; private set; }
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Counting",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion, []);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 20_000),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetMetadataAsync(provider, cancellationToken);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken)
        {
            HarnessTranscript.Validate(messages);
            foreach (var call in messages.SelectMany(message => message.ToolCalls))
            {
                using var arguments = JsonDocument.Parse(call.ArgumentsJson);
                Assert.Equal(JsonValueKind.Object, arguments.RootElement.ValueKind);
            }
            Assert.Contains(messages, message => message.Kind == HarnessMessageKind.User);
            Counted.Add(messages.ToArray());
            return Task.FromResult(1 + HarnessTranscript.MeasureUtf8(messages));
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(1 + HarnessTranscript.MeasureUtf8(messages));
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            // The synthetic counter/result supports only the fixture's background
            // plain-text summary mode with thinking disabled and no other controls.
            Assert.Equal(new HarnessTextCompletionOptions(false), options with { Attribution = null });
            return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false), options with { Attribution = null });
            return CompleteNonStreamingAsync(provider, messages, maxCompletionTokens,
                temperature, maxResponseBytes, promptCaching, cancellationToken);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken)
        {
            Completions++;
            var promptTokens = 1 + HarnessTranscript.MeasureUtf8(messages);
            return Task.FromResult(new HarnessTextCompletion("Done.", HarnessFinishReason.Completed,
                new HarnessTextUsage(promptTokens, 2, promptTokens + 2)));
        }
    }
}
