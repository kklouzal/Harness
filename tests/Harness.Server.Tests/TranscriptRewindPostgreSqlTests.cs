using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Files-and-conversation rewinds (TranscriptVisibility): the admission-time mask, its
// compaction/continuation/goal/autonomy effects, and every model-facing reader.
// Partial of the compaction suite to share its exact prompt-metrics plugin.
public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{
    private sealed class FakeRewinds(PendingConversationRewind? pending) : IPendingConversationRewindSource
    {
        internal PendingConversationRewind? Pending { get; set; } = pending;
        internal PendingConversationRewind? Applied { get; private set; }
        internal List<(Guid RewindId, Guid RunId)> MarkedApplied { get; } = [];

        public Task<PendingConversationRewind?> FindPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            Guid conversationId, CancellationToken cancellationToken) => Task.FromResult(Pending);

        public Task MarkAppliedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewindId, Guid appliedRunId,
            CancellationToken cancellationToken)
        {
            Assert.Equal(Pending?.RewindId, rewindId);
            Applied = Pending;
            Pending = null;
            MarkedApplied.Add((rewindId, appliedRunId));
            return Task.CompletedTask;
        }
    }

    // Admission checks only the provider's advertised chat support; nothing is executed.
    private sealed class RewindChatDescriptor(string type) : IProviderPlugin, IProviderChatCapability, IProviderTurnExecutor,
        IProviderPromptMetricsCapability, IProviderModelCatalogCapability, IProviderDeferredToolExecutionCapability
    {
        public string ProviderType => type;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Rewind chat",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.ModelCatalog
            | ProviderCapabilities.PromptMetrics | ProviderCapabilities.DeferredToolExecution, []);

        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // History (oldest first): a visible run-less request; R1 = user, answer, tool group G1
    // (sequence 2, the rewind point), then hidden mid answer, tool group G2, reasoning and tail;
    // a later run-less request; R2 = user, answer and tool group G3. Rewinding to (R1, 2)
    // hides every row whose text contains HIDDEN.
    private sealed record RewindHistory(string ConnectionString, Microsoft.Extensions.Configuration.IConfiguration Configuration,
        Guid Owner, Guid Agent, Guid Conversation, Guid Scope, Guid R1, Guid R2, Guid G1, Guid G2,
        Guid RunlessVisible, Guid RunlessHidden, Guid R2User, Guid R2Tool, Guid R1HiddenTool) : IAsyncDisposable
    {
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal static async Task<RewindHistory> CreateAsync(string name)
        {
            var cs = InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(cs, $"{name}-{Guid.NewGuid():N}", "Rewind owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var f = new RewindHistory(cs, configuration, owner.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.Empty,
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            try
            {
                await f.ExecuteAsync("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Rewind agent', 'Follow the visible transcript.');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model)
                    SELECT @conversation, @owner, @agent, 'Rewind history', id, model FROM providers
                    WHERE owner_user_id IS NULL AND type='llama.cpp' ORDER BY display_order, id LIMIT 1;
                    UPDATE execution_scopes SET provider_continuation_id='native-thread',
                        provider_continuation_fingerprint=repeat('a',64)
                    WHERE conversation_id=@conversation AND kind='ordinary';
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (@runless_visible, @owner, @conversation, 'user',
                        'RUNLESS VISIBLE ' || repeat('Keep the earlier requirement. ', 120), clock_timestamp() - interval '12 minutes');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at)
                    VALUES (@r1, @owner, @conversation, 'succeeded', clock_timestamp() - interval '10 minutes',
                        clock_timestamp() - interval '10 minutes', clock_timestamp() - interval '9 minutes');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at) VALUES
                        (gen_random_uuid(), @owner, @conversation, @r1, 0, 'user',
                            'R1 USER ' || repeat('Implement the checkpointed change. ', 120), clock_timestamp() - interval '10 minutes'),
                        (gen_random_uuid(), @owner, @conversation, @r1, 1, 'assistant', 'R1 FIRST ANSWER', clock_timestamp() - interval '599 seconds'),
                        (gen_random_uuid(), @owner, @conversation, @r1, 3, 'assistant', 'R1 HIDDEN MID', clock_timestamp() - interval '597 seconds'),
                        (gen_random_uuid(), @owner, @conversation, @r1, 6, 'assistant', 'R1 HIDDEN TAIL', clock_timestamp() - interval '594 seconds');
                    INSERT INTO reasoning_messages (id, owner_user_id, conversation_id, run_id, run_sequence, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, @r1, 5, 'R1 HIDDEN REASONING', clock_timestamp() - interval '595 seconds');
                    INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                        provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content,
                        command, status, stdout, stderr, exit_code, requested_at, started_at, completed_at) VALUES
                        (gen_random_uuid(), @owner, @agent, @conversation, @r1, 1, 2, 'call-visible', @g1, 'exec', '{}',
                            'R1 VISIBLE TOOL', 'visible', 'succeeded', '', '', 0, clock_timestamp() - interval '598 seconds',
                            clock_timestamp() - interval '598 seconds', clock_timestamp() - interval '598 seconds'),
                        (@r1_hidden_tool, @owner, @agent, @conversation, @r1, 2, 4, 'call-hidden', @g2, 'exec', '{}',
                            'R1 HIDDEN TOOL', 'hidden', 'succeeded', '', '', 0, clock_timestamp() - interval '596 seconds',
                            clock_timestamp() - interval '596 seconds', clock_timestamp() - interval '596 seconds');
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (@runless_hidden, @owner, @conversation, 'user', 'RUNLESS HIDDEN request', clock_timestamp() - interval '8 minutes');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at)
                    VALUES (@r2, @owner, @conversation, 'succeeded', clock_timestamp() - interval '6 minutes',
                        clock_timestamp() - interval '6 minutes', clock_timestamp() - interval '5 minutes');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at) VALUES
                        (@r2_user, @owner, @conversation, @r2, 0, 'user', 'R2 HIDDEN USER', clock_timestamp() - interval '6 minutes'),
                        (gen_random_uuid(), @owner, @conversation, @r2, 1, 'assistant', 'R2 HIDDEN ANSWER', clock_timestamp() - interval '359 seconds');
                    INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                        provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content,
                        command, status, stdout, stderr, exit_code, requested_at, started_at, completed_at)
                    VALUES (@r2_tool, @owner, @agent, @conversation, @r2, 3, 2, 'call-r2', gen_random_uuid(), 'exec', '{}',
                        'R2 HIDDEN TOOL', 'hidden later', 'succeeded', '', '', 0, clock_timestamp() - interval '358 seconds',
                        clock_timestamp() - interval '358 seconds', clock_timestamp() - interval '358 seconds');
                    """);
                var scope = (Guid)(await f.ScalarAsync(
                    "SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'"))!;
                return f with { Scope = scope };
            }
            catch
            {
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
                throw;
            }
        }

        internal ConversationTurnAdmissionService Admission(IPendingConversationRewindSource rewinds) => new(Configuration,
            new ProviderPluginDescriptorCatalog([new RewindChatDescriptor(ProviderTypes.LlamaCpp)]), new RunWorkerWakeSignal(),
            new AssistantDeltaBroadcaster(), pendingRewinds: rewinds);

        internal async Task ApplyAsync(PendingConversationRewind rewind)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await TranscriptVisibility.ApplyAsync(connection, transaction, Owner, Conversation, rewind, Token);
            await transaction.CommitAsync(Token);
        }

        internal Task InsertCompactionAsync(Guid id, Guid? parent, string kind, Guid source, bool contextReset = false) =>
            ExecuteAsync($"""
                INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, parent_compaction_id, is_context_reset,
                    status, cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count, source_rendered_tokens,
                    source_digest, output_rendered_tokens, model, content, recent_content, completed_at)
                VALUES ('{id:D}', @owner, @conversation, {(parent is null ? "NULL" : $"'{parent:D}'")}, {(contextReset ? "TRUE" : "FALSE")},
                    'succeeded', '{kind}', '{source:D}', clock_timestamp(), 1, 1, repeat('c', 64), 1, 'summary-model',
                    {(contextReset ? "''" : "'Summary of visible history.'")}, '', clock_timestamp());
                UPDATE execution_scopes SET active_compaction_id='{id:D}'
                    {(contextReset ? ", context_reset_at=clock_timestamp()" : "")} WHERE id=@scope;
                """);

        internal async Task<(long Evidence, long Autonomous)> EpochsAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(
                "SELECT evidence_epoch, autonomous_epoch FROM execution_scopes WHERE id=@scope", connection);
            command.Parameters.AddWithValue("scope", Scope);
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            return (reader.GetInt64(0), reader.GetInt64(1));
        }

        internal async Task<List<string>> VisibleMessageContentsAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand($"""
                SELECT content FROM messages m WHERE conversation_id=@conversation AND {TranscriptVisibility.MessageSql("m")}
                ORDER BY created_at, id;
                """, connection);
            command.Parameters.AddWithValue("conversation", Conversation);
            var contents = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) contents.Add(reader.GetString(0));
            return contents;
        }

        internal async Task<HashSet<Guid>> HiddenRowIdsAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("""
                SELECT id FROM messages WHERE conversation_id=@conversation AND content LIKE '%HIDDEN%'
                UNION ALL SELECT id FROM tool_executions WHERE conversation_id=@conversation AND provider_result_content LIKE '%HIDDEN%'
                UNION ALL SELECT id FROM reasoning_messages WHERE conversation_id=@conversation AND content LIKE '%HIDDEN%';
                """, connection);
            command.Parameters.AddWithValue("conversation", Conversation);
            var ids = new HashSet<Guid>();
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) ids.Add(reader.GetGuid(0));
            return ids;
        }

        internal async Task<object?> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            AddParameters(command);
            return await command.ExecuteScalarAsync(Token);
        }

        internal async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            AddParameters(command);
            await command.ExecuteNonQueryAsync(Token);
        }

        private void AddParameters(NpgsqlCommand command)
        {
            foreach (var (name, value) in new (string, Guid)[]
                     {
                         ("owner", Owner), ("agent", Agent), ("conversation", Conversation), ("scope", Scope),
                         ("r1", R1), ("r2", R2), ("g1", G1), ("g2", G2), ("runless_visible", RunlessVisible),
                         ("runless_hidden", RunlessHidden), ("r2_user", R2User), ("r2_tool", R2Tool),
                         ("r1_hidden_tool", R1HiddenTool)
                     })
                if (command.CommandText.Contains("@" + name, StringComparison.Ordinal))
                    command.Parameters.AddWithValue(name, value);
        }

        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
    }

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class TranscriptRewindPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task RewindAdmissionHidesTheLaterTranscriptAndResetsItsDerivedState()
        {
            var f = await RewindHistory.CreateAsync("rewind-admission");
            try
            {
                const string establishedLedger = "SELECT count(*) FROM goal_ledgers WHERE scope_id=@scope AND (initialized OR semantic_revision<>0)";
                await f.ExecuteAsync("""
                    INSERT INTO goal_ledgers(scope_id,semantic_revision,initialized) VALUES(@scope,7,TRUE)
                    ON CONFLICT (scope_id) DO UPDATE SET semantic_revision=7, initialized=TRUE;
                    """);
                Assert.Equal(1L, await f.ScalarAsync(establishedLedger));
                var before = await f.EpochsAsync();
                var rewinds = new FakeRewinds(new(Guid.NewGuid(), f.R1, 2));
                var outcome = await f.Admission(rewinds).AdmitAsync(f.Owner, f.Conversation, "NEW TURN after the rewind",
                    "rewind-turn", null, f.Token);
                Assert.Equal(ConversationTurnAdmissionStatus.Admitted, outcome.Status);
                var rewindId = rewinds.Applied!.RewindId;
                Assert.Equal([(rewindId, outcome.RunId!.Value)], rewinds.MarkedApplied);

                Assert.Equal(rewindId, await f.ScalarAsync("SELECT transcript_hidden_by FROM runs WHERE id=@r2"));
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT transcript_hidden_by FROM runs WHERE id=@r1"));
                Assert.Equal(2, await f.ScalarAsync("SELECT visible_through_sequence FROM runs WHERE id=@r1"));
                Assert.Equal(rewindId, await f.ScalarAsync("SELECT transcript_hidden_by FROM messages WHERE id=@runless_hidden"));
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT transcript_hidden_by FROM messages WHERE id=@runless_visible"));
                Assert.Equal(DBNull.Value, await f.ScalarAsync($"SELECT transcript_hidden_by FROM runs WHERE id='{outcome.RunId:D}'"));
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT provider_continuation_id FROM execution_scopes WHERE id=@scope"));
                // The established ledger is gone; the new turn's input may only mark a fresh one dirty.
                Assert.Equal(0L, await f.ScalarAsync(establishedLedger));
                var after = await f.EpochsAsync();
                Assert.Equal(before.Evidence + 1, after.Evidence);
                Assert.Equal(before.Autonomous + 1, after.Autonomous);
                // The admitted turn carries the new authority, so its own follow-ups stay valid.
                Assert.Equal((object)after.Autonomous, await f.ScalarAsync($"SELECT autonomous_epoch FROM runs WHERE id='{outcome.RunId:D}'"));

                // Visible rows are exactly the prefix through the rewind point plus the new turn.
                Assert.Collection(await f.VisibleMessageContentsAsync(),
                    content => Assert.StartsWith("RUNLESS VISIBLE", content, StringComparison.Ordinal),
                    content => Assert.StartsWith("R1 USER", content, StringComparison.Ordinal),
                    content => Assert.Equal("R1 FIRST ANSWER", content),
                    content => Assert.Equal("NEW TURN after the rewind", content));
            }
            finally { await f.DisposeAsync(); }
        }

        [PostgreSqlFact]
        public async Task RewindWithoutAPendingRowLeavesAdmissionUnchanged()
        {
            var f = await RewindHistory.CreateAsync("rewind-none");
            try
            {
                var before = await f.EpochsAsync();
                var outcome = await f.Admission(new FakeRewinds(null)).AdmitAsync(f.Owner, f.Conversation, "Plain turn",
                    "plain-turn", null, f.Token);
                Assert.Equal(ConversationTurnAdmissionStatus.Admitted, outcome.Status);
                Assert.Equal(before, await f.EpochsAsync());
                Assert.Equal("native-thread", await f.ScalarAsync("SELECT provider_continuation_id FROM execution_scopes WHERE id=@scope"));
                Assert.Equal(0L, await f.ScalarAsync("""
                    SELECT (SELECT count(*) FROM runs WHERE conversation_id=@conversation
                            AND (transcript_hidden_by IS NOT NULL OR visible_through_sequence IS NOT NULL))
                         + (SELECT count(*) FROM messages WHERE conversation_id=@conversation AND transcript_hidden_by IS NOT NULL);
                    """));
            }
            finally { await f.DisposeAsync(); }
        }

        // docs/context.md "Rewind": an unfinished Dream page with a hidden member is invalidated whole,
        // discarding its uncurated candidates; applying the rewind does this at once, so the curator
        // cannot apply a candidate whose evidence was just rewound. Finished pages and pages whose
        // members all stay visible are kept. A page in the skill stage (4) has finished its memory review:
        // a hidden member ends that stage (the page is closed, not deleted or paged again).
        [PostgreSqlFact]
        public async Task ApplyingARewindRetractsUnfinishedDreamPagesWithAHiddenMember()
        {
            var f = await RewindHistory.CreateAsync("rewind-dream");
            try
            {
                var retracted = Guid.NewGuid(); var finished = Guid.NewGuid(); var visible = Guid.NewGuid();
                var skillHidden = Guid.NewGuid(); var skillVisible = Guid.NewGuid();
                var run = Guid.NewGuid();
                await f.ExecuteAsync($"""
                    INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, conversation_id, kind, status,
                        cutoff_at, completed_at)
                    VALUES ('{run:D}', @owner, @agent, @conversation, 'dream', 'succeeded', clock_timestamp(), clock_timestamp());
                    INSERT INTO memory_dream_pages (id, owner_user_id, agent_id, conversation_id, current_stage,
                        stage_one_completed_at, stage_two_completed_at, stage_three_completed_at, completed_at)
                    VALUES ('{retracted:D}', @owner, @agent, @conversation, 1, NULL, NULL, NULL, NULL),
                           ('{finished:D}', @owner, @agent, @conversation, 3, clock_timestamp(), clock_timestamp(), clock_timestamp(), clock_timestamp()),
                           ('{visible:D}', @owner, @agent, @conversation, 1, NULL, NULL, NULL, NULL),
                           ('{skillHidden:D}', @owner, @agent, @conversation, 4, clock_timestamp(), clock_timestamp(), clock_timestamp(), NULL),
                           ('{skillVisible:D}', @owner, @agent, @conversation, 4, clock_timestamp(), clock_timestamp(), clock_timestamp(), NULL);
                    INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id)
                    SELECT '{retracted:D}'::uuid, 0, @runless_visible UNION ALL SELECT '{retracted:D}'::uuid, 1, @r2_user
                    UNION ALL SELECT '{finished:D}'::uuid, 0, id FROM messages WHERE run_id=@r2 AND role='assistant'
                    UNION ALL SELECT '{visible:D}'::uuid, 0, id FROM messages WHERE run_id=@r1 AND run_sequence=0
                    UNION ALL SELECT '{skillHidden:D}'::uuid, 0, @runless_hidden
                    UNION ALL SELECT '{skillVisible:D}'::uuid, 0, id FROM messages WHERE run_id=@r1 AND run_sequence=1;
                    INSERT INTO memory_write_candidates (id, owner_user_id, agent_id, action, content, content_hash, origin,
                        evidence_message_ids, dream_maintenance_run_id, dream_page_id, dream_stage)
                    SELECT gen_random_uuid(), @owner, @agent, 'remember', fact, sha256(convert_to(fact, 'UTF8')), 'dream',
                        ARRAY[@runless_visible], '{run:D}', page, 1
                    FROM (VALUES ('Retracted fact.', '{retracted:D}'::uuid), ('Visible fact.', '{visible:D}'::uuid)) v(fact, page);
                    """);
                await f.ApplyAsync(new(Guid.NewGuid(), f.R1, 2));
                Assert.Equal(new HashSet<Guid> { finished, visible, skillHidden, skillVisible }, ((Guid[])(await f.ScalarAsync(
                    "SELECT array_agg(id) FROM memory_dream_pages WHERE conversation_id=@conversation"))!).ToHashSet());
                Assert.Equal(new HashSet<Guid> { visible, skillVisible }, ((Guid[])(await f.ScalarAsync(
                    "SELECT array_agg(id) FROM memory_dream_pages WHERE conversation_id=@conversation AND completed_at IS NULL"))!).ToHashSet());
                Assert.Equal(true, await f.ScalarAsync($"""
                    SELECT current_stage=4 AND stage_four_completed_at IS NOT NULL AND completed_at IS NOT NULL
                        AND stage_item_cursor=0 FROM memory_dream_pages WHERE id='{skillHidden:D}'
                    """));
                Assert.Equal("Visible fact.", await f.ScalarAsync(
                    "SELECT string_agg(content, ',') FROM memory_write_candidates WHERE owner_user_id=@owner AND origin='dream'"));
            }
            finally { await f.DisposeAsync(); }
        }

        [PostgreSqlFact]
        public async Task RewindModelFacingReadersExcludeHiddenRows()
        {
            var f = await RewindHistory.CreateAsync("rewind-readers");
            try
            {
                await f.ApplyAsync(new(Guid.NewGuid(), f.R1, 2));
                // Index rows of already-indexed messages stay; recall must not surface hidden ones.
                await f.ExecuteAsync("""
                    DELETE FROM memory_index_jobs WHERE source_message_id IN (SELECT id FROM messages WHERE conversation_id=@conversation);
                    INSERT INTO agent_memories(memory_id,owner_user_id,agent_id,conversation_id,source_message_id,role,content,
                        embedding,embedding_model,embedding_dimensions,created_at)
                    SELECT gen_random_uuid(),owner_user_id,@agent,conversation_id,id,role,content,'[1,0,0]','rewind-test',3,created_at
                    FROM messages WHERE id IN (@runless_visible,@r2_user);
                    """);
                var provider = Assert.IsType<ProviderConfig>(
                    await new ProviderRegistryStore(f.Configuration).GetDefaultChatAsync(f.Owner, f.Token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000);
                var counted = new List<string>();
                plugin.BeforePromptCount = messages => counted.AddRange(messages.Select(message => message.Content).OfType<string>());
                var adapters = new ProviderAdapterCatalog([plugin]);

                // Context estimate (exact token counting of the next request).
                var context = new ConversationContextService(f.Configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                Assert.NotNull(await context.EstimateAsync(f.Conversation, f.Owner, "Next request", f.Token));
                AssertVisibleOnly(plugin.LastCountedMessages!.Select(message => message.Content).OfType<string>(), "R1 USER", "R1 VISIBLE TOOL");

                // Tool-pair maintenance measures the same projection.
                var policy = new CompactionPolicySettings(70, 10, 16);
                var registry = new ProviderRegistryStore(f.Configuration);
                var summary = new ProviderCompactionService(policy, registry, adapters);
                counted.Clear();
                await new ToolPairCompactionMaintenance(f.Configuration, policy, adapters, summary,
                    NullLogger<ToolPairCompactionMaintenance>.Instance).MaintainConversationAsync(
                    f.Owner, f.Conversation, provider, DateTime.UtcNow, f.Token);
                Assert.NotEmpty(counted);
                AssertVisibleOnly(counted, "R1 USER", "R1 VISIBLE TOOL");

                // Conversation compaction summarizes only visible history.
                using var broadcaster = new AssistantDeltaBroadcaster();
                counted.Clear();
                var compacted = await new ConversationCompactionMaintenance(f.Configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, summary, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance).CompactOrdinaryAsync(f.Owner, f.Conversation, provider, f.Token);
                Assert.Equal("compacted", compacted.Status);
                Assert.NotEmpty(plugin.CompletionSources);
                AssertVisibleOnly(plugin.CompletionSources);
                AssertVisibleOnly(counted);

                // Goal-ledger observation evidence and source message.
                var goals = await new GoalLedgerStore(f.Configuration).BeginAsync(f.Owner, f.Conversation, Guid.Empty, false, null,
                    f.Token, executionScopeId: f.Scope);
                Assert.StartsWith("R1 USER", goals.SourceUserContent, StringComparison.Ordinal);
                Assert.NotEmpty(goals.Events);
                AssertVisibleOnly(goals.Events.Select(item => item.Content));
                await new GoalLedgerStore(f.Configuration).FailAsync(goals, f.Owner, f.Conversation, "Rewind reader fixture", f.Token);

                // Memory recall over past messages (lexical recall and direct retrieval).
                var memory = new MemoryStore(f.Configuration, registry, adapters);
                Assert.Empty(await memory.SearchLexicalAsync(f.Owner, f.Agent, "HIDDEN", 20, f.Token));
                Assert.Contains(await memory.SearchLexicalAsync(f.Owner, f.Agent, "RUNLESS", 20, f.Token),
                    item => item.Content.StartsWith("RUNLESS VISIBLE", StringComparison.Ordinal));
                var hiddenMemory = (Guid)(await f.ScalarAsync("SELECT memory_id FROM agent_memories WHERE source_message_id=@r2_user"))!;
                var visibleMemory = (Guid)(await f.ScalarAsync("SELECT memory_id FROM agent_memories WHERE source_message_id=@runless_visible"))!;
                Assert.Null(await memory.GetAsync(f.Owner, f.Agent, hiddenMemory, f.Token));
                Assert.NotNull(await memory.GetAsync(f.Owner, f.Agent, visibleMemory, f.Token));

                // Memory dreaming batches, read by a run cut off after these turns so they are eligible.
                var dream = await new MemoryMaintenanceStore(f.ConnectionString, MaintenanceTestClock.Shared).LoadDreamMessageBatchAsync(
                    new MemoryMaintenanceStore.MaintenanceRun(Guid.NewGuid(), f.Owner, f.Agent, f.Conversation,
                        MemoryMaintenanceStore.MaintenanceKind.Dream,
                        DateTime.UtcNow + TimeSpan.FromMinutes(1),
                        0, 0, 0, 0, Guid.NewGuid()), 50, cancellationToken: f.Token);
                Assert.NotEmpty(dream.Messages);
                AssertVisibleOnly(dream.Messages.Select(item => item.Content), "R1 USER", "R1 FIRST ANSWER");

                // Skill learning sources and their evidence text.
                var catalog = new SkillStore(f.ConnectionString);
                var learning = new SkillLearningStore(f.Configuration, catalog);
                await catalog.SetModeAsync(f.Owner, SkillMode.Shadow, f.Token);
                await learning.RequestHistoryAsync(f.Owner, f.Agent, f.Token);
                var job = Assert.IsType<SkillLearningJob>(await learning.NextAsync(f.Token));
                Assert.Equal(f.Owner, job.Owner);
                var hiddenIds = await f.HiddenRowIdsAsync();
                Assert.DoesNotContain(job.State.Sources, source => hiddenIds.Contains(source.Id));
                var evidence = Assert.IsAssignableFrom<IReadOnlyList<SkillLearningEvidence>>(await learning.LoadEvidenceAsync(job, f.Token));
                AssertVisibleOnly(evidence.Select(item => item.Content), "R1 USER");
            }
            finally { await f.DisposeAsync(); }

            static void AssertVisibleOnly(IEnumerable<string> contents, params string[] required)
            {
                var text = string.Join('\n', contents);
                Assert.DoesNotContain("HIDDEN", text, StringComparison.Ordinal);
                foreach (var item in required) Assert.Contains(item, text, StringComparison.Ordinal);
            }
        }

        [PostgreSqlFact]
        public async Task ARewindAppliedWhileCompactionMeasuresRefusesItBeforeSummarization()
        {
            var f = await RewindHistory.CreateAsync("rewind-compaction-race");
            try
            {
                var provider = Assert.IsType<ProviderConfig>(
                    await new ProviderRegistryStore(f.Configuration).GetDefaultChatAsync(f.Owner, f.Token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000);
                var applied = 0;
                // Between the compaction's load and its pending row: a turn admission applies a rewind.
                plugin.BeforePromptCount = _ =>
                {
                    if (Interlocked.Exchange(ref applied, 1) == 0)
                        Task.Run(() => f.ApplyAsync(new(Guid.NewGuid(), f.R1, 2))).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                };
                var adapters = new ProviderAdapterCatalog([plugin]);
                var policy = new CompactionPolicySettings(70, 10, 16);
                var registry = new ProviderRegistryStore(f.Configuration);
                var summary = new ProviderCompactionService(policy, registry, adapters);
                using var broadcaster = new AssistantDeltaBroadcaster();
                var outcome = await new ConversationCompactionMaintenance(f.Configuration, policy,
                    new StaticRuntimeSettingsAccessor(16), adapters, summary, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance).CompactOrdinaryAsync(f.Owner, f.Conversation, provider, f.Token);
                Assert.Equal(1, applied);
                Assert.NotEqual("compacted", outcome.Status);
                Assert.Empty(plugin.CompletionSources);
            }
            finally { await f.DisposeAsync(); }
        }

        [PostgreSqlTheory]
        [InlineData("none")]
        [InlineData("before")]
        [InlineData("after")]
        [InlineData("target_run")]
        [InlineData("chained")]
        public async Task RewindRollsTheActiveCompactionBackToTheNewestVisibleCutoff(string shape)
        {
            var f = await RewindHistory.CreateAsync("rewind-compaction-" + shape);
            try
            {
                Guid? expected = null;
                var c1 = Guid.NewGuid(); var c2 = Guid.NewGuid(); var c3 = Guid.NewGuid();
                switch (shape)
                {
                    case "before":
                        await f.InsertCompactionAsync(c1, null, "ordinary_turn", f.RunlessVisible);
                        await f.InsertCompactionAsync(c2, c1, "provider_turn", f.G1);
                        expected = c2;
                        break;
                    case "after":
                        await f.InsertCompactionAsync(c1, null, "run", f.R2);
                        break;
                    case "target_run":
                        // A run cutoff on the target covered the tail this rewind hides.
                        await f.InsertCompactionAsync(c1, null, "ordinary_turn", f.RunlessVisible);
                        await f.InsertCompactionAsync(c2, c1, "run", f.R1);
                        expected = c1;
                        break;
                    case "chained":
                        await f.InsertCompactionAsync(c1, null, "ordinary_turn", f.RunlessVisible);
                        await f.InsertCompactionAsync(c2, c1, "provider_turn", f.G2);
                        await f.InsertCompactionAsync(c3, c2, "run", f.R2, contextReset: true);
                        break;
                }
                if (shape == "chained") expected = c1;
                await f.ApplyAsync(new(Guid.NewGuid(), f.R1, 2));
                Assert.Equal((object?)expected ?? DBNull.Value,
                    await f.ScalarAsync("SELECT active_compaction_id FROM execution_scopes WHERE id=@scope"));
                // The rolled-back context reset no longer bounds goal evidence.
                if (shape == "chained")
                    Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT context_reset_at FROM execution_scopes WHERE id=@scope"));

                // The projection the provider receives is valid against the remaining chain.
                var provider = Assert.IsType<ProviderConfig>(
                    await new ProviderRegistryStore(f.Configuration).GetDefaultChatAsync(f.Owner, f.Token));
                var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000);
                var adapters = new ProviderAdapterCatalog([plugin]);
                var context = new ConversationContextService(f.Configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
                Assert.NotNull(await context.EstimateAsync(f.Conversation, f.Owner, null, f.Token));
                Assert.DoesNotContain(plugin.LastCountedMessages!, message => message.Content?.Contains("HIDDEN", StringComparison.Ordinal) == true);
            }
            finally { await f.DisposeAsync(); }
        }

        [PostgreSqlFact]
        public async Task RewindHoldsAutonomousWakesUntilAdmissionRevokesThem()
        {
            var f = await RewindHistory.CreateAsync("rewind-wakes");
            try
            {
                // A due timer set by a tool of the turn that the rewind hides.
                var wake = Guid.NewGuid();
                await f.ExecuteAsync($"""
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                    VALUES('{wake:D}',@owner,@conversation,'timer',@r2_tool,'Timer from the hidden turn',clock_timestamp()-interval '1 minute');
                    """);
                var autonomous = $"SELECT {ConversationWakeStore.AutonomousWakeSql} FROM conversation_wakes wake WHERE id='{wake:D}'";
                Assert.Equal(true, await f.ScalarAsync(autonomous));
                Assert.Equal(ConversationTurnAdmissionStatus.WakePending,
                    await f.Admission(new FakeRewinds(null)).PreflightContentionAsync(f.Owner, f.Conversation, f.Token));

                var rewinds = new FakeRewinds(new(Guid.NewGuid(), f.R1, null));
                using var signal = new ConversationWakeSignal();
                var wakes = new ConversationWakeStore(f.Configuration, signal, pendingRewinds: rewinds);
                Assert.Null(await wakes.TryQueueDueRunAsync(f.Owner, f.Conversation, "llama.cpp", null, DateTime.UtcNow, f.Token));
                var admission = f.Admission(rewinds);
                Assert.Null(await admission.PreflightContentionAsync(f.Owner, f.Conversation, f.Token));

                var outcome = await admission.AdmitAsync(f.Owner, f.Conversation, "Continue from the checkpoint", "after-rewind", null, f.Token);
                Assert.Equal(ConversationTurnAdmissionStatus.Admitted, outcome.Status);
                Assert.Equal(false, await f.ScalarAsync(autonomous));
                Assert.Equal(DBNull.Value, await f.ScalarAsync($"SELECT delivered_at FROM conversation_wakes WHERE id='{wake:D}'"));
                Assert.Equal(1L, await f.ScalarAsync("SELECT count(*) FROM runs WHERE conversation_id=@conversation AND status='queued'"));
            }
            finally { await f.DisposeAsync(); }
        }

        [PostgreSqlFact]
        public async Task RewindRefusesInvalidPointsAndAnswersToHiddenQuestions()
        {
            var f = await RewindHistory.CreateAsync("rewind-invalid");
            try
            {
                // Mid-group and an earlier-hidden or active target are broken rewind invariants.
                await f.ExecuteAsync("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,provider_result_content,
                        command,status,stdout,stderr,exit_code,requested_at,started_at,completed_at)
                    SELECT gen_random_uuid(),owner_user_id,agent_id,conversation_id,run_id,9,7,'call-sibling',provider_turn_id,
                        'exec','{}','R1 HIDDEN sibling','sibling','succeeded','','',0,requested_at,started_at,completed_at
                    FROM tool_executions WHERE id=@r1_hidden_tool;
                    """);
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.ApplyAsync(new(Guid.NewGuid(), f.R1, 4)));
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.ApplyAsync(new(Guid.NewGuid(), f.R1, -1)));
                await f.ExecuteAsync("UPDATE runs SET status='running', completed_at=NULL WHERE id=@r2");
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.ApplyAsync(new(Guid.NewGuid(), f.R2, null)));
                await f.ExecuteAsync("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@r2");
                await f.ApplyAsync(new(Guid.NewGuid(), f.R1, 2));
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.ApplyAsync(new(Guid.NewGuid(), f.R2, null)));
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.ApplyAsync(new(Guid.NewGuid(), f.R1, 3)));
            }
            finally { await f.DisposeAsync(); }

            var q = await RewindHistory.CreateAsync("rewind-question");
            try
            {
                await q.ExecuteAsync("""
                    INSERT INTO pending_user_questions(conversation_id,owner_user_id,run_id,tool_execution_id)
                    VALUES(@conversation,@owner,@r2,@r2_tool);
                    """);
                var rewinds = new FakeRewinds(new(Guid.NewGuid(), q.R1, null));
                var outcome = await q.Admission(rewinds).AdmitAsync(q.Owner, q.Conversation, "Answer", "answer-hidden", null,
                    q.Token, expectedQuestionId: q.R2Tool);
                Assert.Equal(ConversationTurnAdmissionStatus.StaleQuestion, outcome.Status);
                Assert.Empty(rewinds.MarkedApplied);
                Assert.Equal(DBNull.Value, await q.ScalarAsync("SELECT transcript_hidden_by FROM runs WHERE id=@r2"));

                // Applied by another scope's turn (an isolated-scope resume clears only its own scope's
                // questions): the hidden run's question is dropped and an answer to it is stale.
                await q.ExecuteAsync("""
                    INSERT INTO user_notification_events(owner_user_id,kind,conversation_id,run_id,question_execution_id)
                    VALUES(@owner,'needs_input',@conversation,@r2,@r2_tool);
                    """);
                await q.ApplyAsync(new(Guid.NewGuid(), q.R1, null));
                Assert.Equal(0L, await q.ScalarAsync("SELECT count(*) FROM pending_user_questions WHERE tool_execution_id=@r2_tool"));
                Assert.Equal(0L, await q.ScalarAsync("SELECT count(*) FROM user_notification_events WHERE question_execution_id=@r2_tool"));
                var late = await q.Admission(new FakeRewinds(null)).AdmitAsync(q.Owner, q.Conversation, "Answer", "answer-late", null,
                    q.Token, expectedQuestionId: q.R2Tool);
                Assert.Equal(ConversationTurnAdmissionStatus.StaleQuestion, late.Status);
            }
            finally { await q.DisposeAsync(); }
        }

        [PostgreSqlFact]
        public async Task RewindUiReadersFlagHiddenRowsAndContextResetWaitsForTheRewind()
        {
            var f = await RewindHistory.CreateAsync("rewind-ui");
            try
            {
                var rewinds = new FakeRewinds(new(Guid.NewGuid(), f.R1, 2));
                await using var factory = new DatabaseApplicationFactory(f.ConnectionString, new(f.Owner, "Rewind UI owner"),
                    configureServices: services =>
                    {
                        services.RemoveAll<IPendingConversationRewindSource>();
                        services.AddSingleton<IPendingConversationRewindSource>(rewinds);
                    });
                using var client = factory.CreateClient();
                using (var reset = await client.PostAsync($"/api/conversations/{f.Conversation}/context-reset", null, f.Token))
                {
                    Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
                    Assert.Contains("conversation_rewind_pending", await reset.Content.ReadAsStringAsync(f.Token), StringComparison.Ordinal);
                }
                await f.ApplyAsync(rewinds.Pending!);
                rewinds.Pending = null;

                var hidden = await f.HiddenRowIdsAsync();
                foreach (var path in new[] { "messages", "tool-executions?includeOutput=false", "tool-executions",
                             "reasoning-messages?includeContent=false", "reasoning-messages" })
                {
                    using var rows = JsonDocument.Parse(await client.GetStringAsync($"/api/conversations/{f.Conversation}/{path}", f.Token));
                    Assert.NotEmpty(rows.RootElement.EnumerateArray());
                    foreach (var row in rows.RootElement.EnumerateArray())
                    {
                        var id = row.GetProperty("id").GetGuid();
                        Assert.Equal(hidden.Contains(id), row.TryGetProperty("rewound", out var flag) && flag.GetBoolean());
                    }
                }
                using (var run = JsonDocument.Parse(await client.GetStringAsync($"/api/runs/{f.R1}/tool-executions", f.Token)))
                    Assert.Contains(run.RootElement.EnumerateArray(), row => row.TryGetProperty("rewound", out var flag) && flag.GetBoolean());

                using var resetAfter = await client.PostAsync($"/api/conversations/{f.Conversation}/context-reset", null, f.Token);
                Assert.Equal(HttpStatusCode.OK, resetAfter.StatusCode);
                // The reset cut is the newest visible message, never a hidden one.
                Assert.Equal("run", await f.ScalarAsync("SELECT cutoff_kind FROM conversation_compactions WHERE conversation_id=@conversation AND is_context_reset"));
                Assert.Equal(f.R1, await f.ScalarAsync("SELECT cutoff_source_id FROM conversation_compactions WHERE conversation_id=@conversation AND is_context_reset"));
            }
            finally { await f.DisposeAsync(); }
        }

        // The edited turn names its own (ordinary) context, so a scheduled occurrence that ran later does not make the
        // edit ask for a context choice it has no way to give.
        [PostgreSqlFact]
        public async Task EditingATurnNeedsNoContextChoiceAfterAScheduledOccurrence()
        {
            var f = await RewindHistory.CreateAsync("edit-scope");
            var workspace = Path.Combine(Path.GetTempPath(), "harness-edit-scope-" + Guid.NewGuid().ToString("N"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(f.ConnectionString, new(f.Owner, "Edit owner"), workspace);
                using var client = factory.CreateClient();
                var isolated = Guid.NewGuid();
                await f.ExecuteAsync($"""
                    INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                    SELECT '{isolated:D}', owner_user_id, id, 'isolated', '{isolated:D}' FROM conversations WHERE id=@conversation;
                    INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,created_at)
                    SELECT '{isolated:D}', owner_user_id, id, '{isolated:D}', 'succeeded', clock_timestamp()+interval '1 hour'
                    FROM conversations WHERE id=@conversation;
                    """);
                // A plain turn now needs the choice ...
                using var unscoped = await client.PostAsJsonAsync($"/api/conversations/{f.Conversation}/turns",
                    new { content = "Which context?", requestId = "edit-scope-plain" }, f.Token);
                Assert.Equal(HttpStatusCode.Conflict, unscoped.StatusCode);
                Assert.Contains("scope_selection_required", await unscoped.Content.ReadAsStringAsync(f.Token));
                // ... and the edit does not.
                using var response = await client.PostAsJsonAsync($"/api/conversations/{f.Conversation}/edit-turn",
                    new { runId = f.R2, content = "EDITED R2", requestId = "edit-scope" }, f.Token);
                var text = await response.Content.ReadAsStringAsync(f.Token);
                Assert.True(response.StatusCode == HttpStatusCode.Accepted, text);
                using var body = JsonDocument.Parse(text);
                var edited = body.RootElement.GetProperty("run").GetProperty("id").GetGuid();
                Assert.Equal(f.Scope, await f.ScalarAsync($"SELECT execution_scope_id FROM runs WHERE id='{edited:D}'"));
            }
            finally
            {
                await f.DisposeAsync();
                if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task EditingATurnHidesItWithLaterRowsAndAdmitsTheEditedTextAtomically()
        {
            var f = await RewindHistory.CreateAsync("edit-turn");
            var workspace = Path.Combine(Path.GetTempPath(), "harness-edit-turn-" + Guid.NewGuid().ToString("N"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(f.ConnectionString, new(f.Owner, "Edit owner"), workspace);
                using var client = factory.CreateClient();
                async Task<(HttpStatusCode Status, JsonElement Body)> EditAsync(object body)
                {
                    using var response = await client.PostAsJsonAsync($"/api/conversations/{f.Conversation}/edit-turn", body, f.Token);
                    var text = await response.Content.ReadAsStringAsync(f.Token);
                    using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
                    return (response.StatusCode, document.RootElement.Clone());
                }
                const string hiddenCount = """
                    SELECT (SELECT count(*) FROM runs WHERE conversation_id=@conversation AND transcript_hidden_by IS NOT NULL)
                         + (SELECT count(*) FROM messages WHERE conversation_id=@conversation AND transcript_hidden_by IS NOT NULL)
                         + (SELECT count(*) FROM conversation_rewinds WHERE conversation_id=@conversation);
                    """;
                var before = await f.EpochsAsync();

                Assert.Equal(HttpStatusCode.BadRequest, (await EditAsync(new { content = "No run" })).Status);
                Assert.Equal(HttpStatusCode.BadRequest, (await EditAsync(new { runId = f.R2, content = " " })).Status);
                Assert.Equal(HttpStatusCode.NotFound, (await EditAsync(new { runId = Guid.NewGuid(), content = "Unknown" })).Status);

                // A refused admission leaves no rewind behind.
                await f.ExecuteAsync("UPDATE providers SET enabled=false WHERE id=(SELECT provider_id FROM conversations WHERE id=@conversation)");
                Assert.Equal(HttpStatusCode.Conflict, (await EditAsync(new { runId = f.R2, content = "EDITED R2", requestId = "edit-r2" })).Status);
                Assert.Equal(0L, await f.ScalarAsync(hiddenCount));
                Assert.Equal(before, await f.EpochsAsync());
                await f.ExecuteAsync("UPDATE providers SET enabled=true WHERE id=(SELECT provider_id FROM conversations WHERE id=@conversation)");

                var (status, body) = await EditAsync(new { runId = f.R2, content = "EDITED R2", requestId = "edit-r2" });
                Assert.Equal(HttpStatusCode.Accepted, status);
                var edited = body.GetProperty("run").GetProperty("id").GetGuid();
                Assert.Equal("EDITED R2", body.GetProperty("message").GetProperty("content").GetString());
                Assert.Equal(JsonValueKind.Null, body.GetProperty("restoredFiles").ValueKind);
                var rewindId = (Guid)(await f.ScalarAsync($"""
                    SELECT id FROM conversation_rewinds
                    WHERE conversation_id=@conversation AND target_run_id=@r2 AND applied_run_id='{edited:D}'
                    """))!;
                Assert.Equal(rewindId, await f.ScalarAsync("SELECT transcript_hidden_by FROM runs WHERE id=@r2"));
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT transcript_hidden_by FROM runs WHERE id=@r1"));
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT visible_through_sequence FROM runs WHERE id=@r1"));
                // Run-less rows before the edited turn's message stay; the turn and everything after it are hidden.
                Assert.Collection(await f.VisibleMessageContentsAsync(),
                    content => Assert.StartsWith("RUNLESS VISIBLE", content, StringComparison.Ordinal),
                    content => Assert.StartsWith("R1 USER", content, StringComparison.Ordinal),
                    content => Assert.Equal("R1 FIRST ANSWER", content),
                    content => Assert.Equal("R1 HIDDEN MID", content),
                    content => Assert.Equal("R1 HIDDEN TAIL", content),
                    content => Assert.Equal("RUNLESS HIDDEN request", content),
                    content => Assert.Equal("EDITED R2", content));
                var after = await f.EpochsAsync();
                Assert.Equal((before.Evidence + 1, before.Autonomous + 1), after);
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT provider_continuation_id FROM execution_scopes WHERE id=@scope"));

                // A retried request returns the admitted turn without a second rewind.
                var (replayed, replay) = await EditAsync(new { runId = f.R2, content = "EDITED R2", requestId = "edit-r2" });
                Assert.Equal(HttpStatusCode.Accepted, replayed);
                Assert.Equal(edited, replay.GetProperty("run").GetProperty("id").GetGuid());
                Assert.Equal(1L, await f.ScalarAsync("SELECT count(*) FROM conversation_rewinds WHERE conversation_id=@conversation"));

                // Refused while the edited turn is queued, and for a hidden turn.
                var (busy, busyBody) = await EditAsync(new { runId = f.R1, content = "EDITED R1" });
                Assert.Equal(HttpStatusCode.Conflict, busy);
                Assert.Equal("conversation_busy", busyBody.GetProperty("code").GetString());
                await f.ExecuteAsync($"UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id='{edited:D}'; " +
                    $"UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id='{edited:D}';");
                var (hidden, hiddenBody) = await EditAsync(new { runId = f.R2, content = "EDITED AGAIN" });
                Assert.Equal(HttpStatusCode.Conflict, hidden);
                Assert.Equal("turn_not_editable", hiddenBody.GetProperty("code").GetString());

                // Editing the first turn hides it whole and rolls back a compaction cut at it.
                var compaction = Guid.NewGuid();
                await f.InsertCompactionAsync(compaction, null, ConversationCompactionProjection.RunKind, f.R1);
                Assert.Equal(HttpStatusCode.Accepted, (await EditAsync(new { runId = f.R1, content = "EDITED R1" })).Status);
                Assert.Equal(DBNull.Value, await f.ScalarAsync("SELECT active_compaction_id FROM execution_scopes WHERE id=@scope"));
                Assert.Collection(await f.VisibleMessageContentsAsync(),
                    content => Assert.StartsWith("RUNLESS VISIBLE", content, StringComparison.Ordinal),
                    content => Assert.Equal("EDITED R1", content));
                Assert.Equal(2L, await f.ScalarAsync("SELECT count(*) FROM conversation_rewinds WHERE conversation_id=@conversation"));
            }
            finally
            {
                await f.DisposeAsync();
                if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
            }
        }
    }
}
