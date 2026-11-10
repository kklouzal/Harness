using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

// CompactedHistoryPayload: the four history loaders omit only the payload of rows that strictly
// precede the active compaction's cutoff group. The equivalence oracle is each loader's full load
// (omitCompactedPayloads: false): the projected history must be identical, and the omission must
// actually happen where the proof allows it.
public sealed partial class ConversationCompactionMaintenancePostgreSqlTests
{
    private static readonly DateTime HistoryBase = new(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime Minutes(int minutes) => HistoryBase.AddMinutes(minutes);

    private static async Task WithHistoryAsync(Func<HistoryFixture, Task> body)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = CompactionConfiguration(connectionString, $"compacted-payload-{Guid.NewGuid():N}", "Payload owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var token = TestContext.Current.CancellationToken;
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(owner.Id, token));
            var plugin = new ExactCompactionPlugin(provider.Type, contextMaximum: 10_000_000, limitedContextMaximum: 10_000_000);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var policy = new CompactionPolicySettings(30, 10, 16);
            var compactionService = new ProviderCompactionService(policy, registry, adapters);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var fixture = new HistoryFixture(connectionString, owner.Id, provider,
                new ConversationContextService(configuration, adapters, new ProviderPluginDescriptorCatalog(adapters)),
                new ConversationCompactionMaintenance(configuration, policy, new StaticRuntimeSettingsAccessor(16), adapters,
                    compactionService, broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance),
                new ToolPairCompactionMaintenance(configuration, policy, adapters, compactionService,
                    NullLogger<ToolPairCompactionMaintenance>.Instance));
            await fixture.CreateAsync();
            await body(fixture);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private sealed class HistoryFixture(
        string connectionString,
        Guid owner,
        ProviderConfig provider,
        ConversationContextService contexts,
        ConversationCompactionMaintenance maintenance,
        ToolPairCompactionMaintenance toolPairs)
    {
        private readonly Guid agent = Guid.NewGuid();
        private readonly Guid conversation = Guid.NewGuid();
        private Guid? activeRun;
        private int sequence;

        private static CancellationToken Token => TestContext.Current.CancellationToken;

        internal async Task CreateAsync()
        {
            await ExecuteAsync("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Payload agent', 'Be exact.');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Payload');
                """, Guid.Empty);
        }

        internal async Task ExecuteAsync(string sql, Guid id, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("conversation", conversation);
            foreach (var (name, value) in parameters)
                if (value is DateTime at) command.Parameters.Add(name, NpgsqlDbType.TimestampTz).Value = at;
                else command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(Token);
        }

        private async Task<Guid> RunAsync(DateTime at, string status)
        {
            var run = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO runs (id, owner_user_id, conversation_id, status, provider_type, created_at, started_at, completed_at)
                VALUES (@id, @owner, @conversation, @status, 'llama.cpp', @at, @at,
                        CASE WHEN @status = 'running' THEN NULL ELSE @at + interval '50 seconds' END);
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                VALUES (gen_random_uuid(), @owner, @conversation, @id, 0, 'user', 'Request ' || @id::text || repeat(' detail', 40), @at);
                """, run, ("status", status), ("at", at));
            return run;
        }

        // user (0), reasoning (1), tool (2, linked to that reasoning), reasoning (3), answer (4).
        internal async Task<Guid> CompletedRunAsync(DateTime at)
        {
            var run = await RunAsync(at, "succeeded");
            await ToolAsync(run, 2, Guid.NewGuid(), at.AddSeconds(2), reasoningAt: 1);
            await ExecuteAsync("""
                INSERT INTO reasoning_messages (id, owner_user_id, conversation_id, run_id, run_sequence, content, created_at)
                VALUES (gen_random_uuid(), @owner, @conversation, @id, 3, 'Answer analysis', @at);
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                VALUES (gen_random_uuid(), @owner, @conversation, @id, 4, 'assistant', 'Answer ' || repeat(' words', 80), @at);
                """, run, ("at", at.AddSeconds(4)));
            return run;
        }

        // user (0) then `turns` provider turns of one tool each, then an answer.
        internal async Task<(Guid Run, IReadOnlyList<Guid> Turns)> MultiTurnRunAsync(DateTime at, int count)
        {
            var run = await RunAsync(at, "succeeded");
            var turns = new List<Guid>();
            for (var index = 0; index < count; index++)
            {
                var turn = Guid.NewGuid();
                turns.Add(turn);
                await ToolAsync(run, index + 1, turn, at.AddSeconds(index + 1));
            }
            await ExecuteAsync("""
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                VALUES (gen_random_uuid(), @owner, @conversation, @id, @sequence, 'assistant', 'Split run answer', @at);
                """, run, ("sequence", count + 1), ("at", at.AddSeconds(count + 1)));
            return (run, turns);
        }

        internal async Task ActiveRunAsync(DateTime at) => activeRun = await RunAsync(at, "running");

        private async Task ToolAsync(Guid run, int runSequence, Guid turn, DateTime at, int? reasoningAt = null)
        {
            if (reasoningAt is int reasoningSequence)
                await ExecuteAsync("""
                    INSERT INTO reasoning_messages (id, owner_user_id, conversation_id, run_id, run_sequence, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, @id, @sequence, 'Tool analysis', @at);
                    """, run, ("sequence", reasoningSequence), ("at", at.AddMilliseconds(-500)));
            await ExecuteAsync("""
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content,
                    command, status, stdout, stderr, exit_code, requested_at, started_at, completed_at)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, @id, @tool_sequence, @sequence,
                    'call-' || @tool_sequence, @turn, 'exec', '{"command":"ls"}', 'result ' || repeat('r', 300),
                    'ls', 'succeeded', '', '', 0, @at, @at, @at);
                """, run, ("tool_sequence", ++sequence), ("sequence", runSequence), ("turn", turn), ("at", at));
        }

        internal async Task<Guid> RunLessAsync(string role, string content, DateTime at)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                VALUES (@id, @owner, @conversation, @role, @content, @at);
                """, id, ("role", role), ("content", content), ("at", at));
            return id;
        }

        internal Task HideRunAsync(Guid run) =>
            ExecuteAsync("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@id", run);

        internal Task SetVisibleThroughAsync(Guid run, int through) =>
            ExecuteAsync("UPDATE runs SET visible_through_sequence=@through WHERE id=@id", run, ("through", through));

        internal Task HideMessageAsync(Guid message) =>
            ExecuteAsync("UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@id", message);

        internal Task CompactAsync(string kind, Guid source, bool reset = false) => ExecuteAsync("""
            WITH compaction AS (
                INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status, is_context_reset,
                    cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest,
                    output_rendered_tokens, context_tokens_before, context_tokens_after, context_maximum_tokens,
                    context_usage_unit, model, content, recent_content, completed_at)
                VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded', @reset, @kind, @id,
                    clock_timestamp(), 1, 20, repeat('b', 64), 100, 180, 120, 200, 'tokens',
                    'summary-model', CASE WHEN @reset THEN '' ELSE 'Active summary of the earlier work.' END, '',
                    clock_timestamp())
                RETURNING id)
            UPDATE execution_scopes SET active_compaction_id=(SELECT id FROM compaction)
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND kind='ordinary';
            """, source, ("kind", kind), ("reset", reset));

        internal Task ClearPersistedFloorAsync() => ExecuteAsync(
            """
            DELETE FROM conversation_compaction_payload_floors
            WHERE payload_compaction_id IN (SELECT id FROM conversation_compactions WHERE conversation_id=@conversation)
            """, Guid.Empty);

        // The active compaction's stored bound and the bound computed now, as text "floor runs"
        // ('-infinity': no bound), plus the number of stored rows for the conversation's compactions.
        internal async Task<(string? Stored, string? Computed)> FloorsAsync()
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("""
                SELECT stored.payload_floor_at::text || ' ' || COALESCE(stored.payload_prefix_runs::text, 'null'),
                       computed.at::text || ' ' || COALESCE((SELECT jsonb_object_agg(anchor.run_id::text, TRUE)
                           FROM messages anchor WHERE anchor.execution_scope_id=scope.id AND anchor.role='user'
                             AND anchor.run_id IS NOT NULL AND anchor.created_at < computed.at)::text, 'null'),
                       (SELECT count(*) FROM conversation_compaction_payload_floors every
                        JOIN conversation_compactions owner_cc ON owner_cc.id=every.payload_compaction_id
                        WHERE owner_cc.conversation_id=@conversation)
                FROM execution_scopes scope
                JOIN conversation_compactions compaction ON compaction.id=scope.active_compaction_id
                CROSS JOIN LATERAL (SELECT COALESCE(harness_compacted_payload_floor(scope.id), '-infinity'::timestamptz) AS at) computed
                LEFT JOIN conversation_compaction_payload_floors stored ON stored.payload_compaction_id=compaction.id
                WHERE scope.conversation_id=@conversation AND scope.kind='ordinary';
                """, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            // Only the active compaction keeps a row.
            Assert.Equal(reader.IsDBNull(0) ? 0L : 1L, reader.GetInt64(2));
            return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1));
        }

        internal async Task<ConversationCompactionMaintenance.LoadedConversation> LoadMaintenanceAsync(bool omit) =>
            (await maintenance.LoadAsync(owner, conversation, activeRun, Token, contextProvider: provider,
                omitCompactedPayloads: omit))!;

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return Assert.IsType<T>(await command.ExecuteScalarAsync(Token));
        }

        private const string ActiveStoredRow = """
            payload_compaction_id=(SELECT active_compaction_id FROM execution_scopes
                WHERE conversation_id=@conversation AND kind='ordinary')
            """;

        internal Task<long> StoredBytesAsync() => ScalarAsync<long>(
            $"SELECT payload_prefix_bytes FROM conversation_compaction_payload_floors WHERE {ActiveStoredRow}");

        internal Task SetStoredBytesAsync(long bytes) => ScalarAsync<int>(
            $"WITH updated AS (UPDATE conversation_compaction_payload_floors SET payload_prefix_bytes=@bytes WHERE {ActiveStoredRow} RETURNING 1) SELECT count(*)::int FROM updated",
            ("bytes", bytes));

        // The payload bytes of the rows a forced omitting load left without payload, summed
        // independently of the trigger's predicate.
        internal async Task<long> OmittedBytesAsync()
        {
            var loaded = await LoadMaintenanceAsync(omit: true);
            return await ScalarAsync<long>("""
                SELECT (COALESCE((SELECT sum(octet_length(content)::bigint) FROM messages WHERE id = ANY(@messages)), 0)
                     + COALESCE((SELECT sum(COALESCE(octet_length(provider_arguments_json), 0)::bigint
                         + COALESCE(octet_length(provider_result_content), 0) + COALESCE(octet_length(provider_pair_summary), 0)
                         + COALESCE(octet_length(provider_received_arguments_json), 0) + COALESCE(octet_length(provider_correction_note), 0))
                         FROM tool_executions WHERE id = ANY(@tools)), 0))::bigint
                """, ("messages", loaded.Messages.Where(message => message.PayloadOmitted).Select(message => message.Id).ToArray()),
                ("tools", loaded.Tools.Where(tool => tool.PayloadOmitted).Select(tool => tool.Id).ToArray()));
        }

        // The run context header's choice for the next load (CompactedHistoryPayload.OmitSql).
        internal async Task<bool> RunContextOmitsNextAsync() =>
            (await RunWorker.LoadContextAsync(connectionString, Claim(), Token)).OmitCompactedPayloads;

        private RunWorker.RunClaim Claim() => new(activeRun!.Value, owner, conversation, provider.Id, provider.Name,
            provider.Type, provider.BaseUrl, provider.Model, null, provider.RequestTimeout, provider.ConfigurationJson, agent);

        // Compares each loader with its full load; returns how many rows the optimized
        // maintenance load left without payload.
        internal async Task<int> AssertEquivalentAsync()
        {
            var fullContext = (await contexts.LoadAsync(conversation, owner, Token, null, omitCompactedPayloads: false))!;
            // The scope's own choice (CompactedHistoryPayload.OmitSql) and the omitting form forced.
            foreach (var omitContext in new bool?[] { null, true })
            {
                var context = (await contexts.LoadAsync(conversation, owner, Token, null, omitContext))!;
                Assert.Equal(fullContext.SystemPrompt, context.SystemPrompt);
                Assert.Equal(fullContext.Compaction, context.Compaction);
                Assert.Equal(fullContext.Messages, context.Messages);
                Assert.Equal(fullContext.Tools, context.Tools);
                Assert.NotEmpty(context.Messages);
            }

            var fullMaintenance = await LoadMaintenanceAsync(omit: false);
            var loaded = await LoadMaintenanceAsync(omit: true);
            Assert.Equal(fullMaintenance.Messages.Select(Metadata), loaded.Messages.Select(Metadata));
            Assert.Equal(fullMaintenance.Tools.Select(Metadata), loaded.Tools.Select(Metadata));
            var fullProjection = ConversationCompactionProjection.Apply(
                fullMaintenance.Messages, fullMaintenance.Tools, fullMaintenance.ActiveCompaction);
            var projection = ConversationCompactionProjection.Apply(loaded.Messages, loaded.Tools, loaded.ActiveCompaction);
            Assert.Equal(fullProjection.Messages, projection.Messages);
            Assert.Equal(fullProjection.Tools, projection.Tools);
            // Every omitted row is one the projection drops.
            var retained = projection.Messages.Select(message => message.Id)
                .Concat(projection.Tools.Select(tool => tool.Id)).ToHashSet();
            Assert.DoesNotContain(loaded.Messages, message => message.PayloadOmitted && retained.Contains(message.Id));

            var fullPairs = (await toolPairs.LoadAsync(owner, conversation, provider, Token, activeRun, omitCompactedPayloads: false))!;
            var pairs = (await toolPairs.LoadAsync(owner, conversation, provider, Token, activeRun, omitCompactedPayloads: true))!;
            Assert.Equal(fullPairs.SystemPrompt, pairs.SystemPrompt);
            Assert.Equal(fullPairs.Messages, pairs.Messages);
            Assert.Equal(fullPairs.Tools, pairs.Tools);

            var fullRun = await RunWorker.LoadContextAsync(connectionString, Claim(), Token,
                replayPolicy: ProviderReasoningReplayPolicy.Preserve, omitCompactedPayloads: false);
            var run = await RunWorker.LoadContextAsync(connectionString, Claim(), Token,
                replayPolicy: ProviderReasoningReplayPolicy.Preserve, omitCompactedPayloads: true);
            Assert.Equal(fullRun.DurableMessages, run.DurableMessages);
            Assert.Equal(fullRun.DurableTools, run.DurableTools);
            Assert.Equal(fullRun.Messages.Select(Describe), run.Messages.Select(Describe));
            Assert.Equal(fullRun.CurrentRunMessages.Select(Describe), run.CurrentRunMessages.Select(Describe));
            Assert.Equal(fullRun.StatusAnchor, run.StatusAnchor);
            return loaded.Messages.Count(message => message.PayloadOmitted) + loaded.Tools.Count(tool => tool.PayloadOmitted);
        }

        // Each loader fails exactly as its full load does.
        internal async Task AssertSameFailureAsync()
        {
            await Same(() => contexts.LoadAsync(conversation, owner, Token, null, omitCompactedPayloads: false),
                () => contexts.LoadAsync(conversation, owner, Token, null, omitCompactedPayloads: true));
            await Same(async () =>
            {
                var full = await LoadMaintenanceAsync(omit: false);
                return ConversationCompactionProjection.Apply(full.Messages, full.Tools, full.ActiveCompaction);
            }, async () =>
            {
                var loaded = await LoadMaintenanceAsync(omit: true);
                return ConversationCompactionProjection.Apply(loaded.Messages, loaded.Tools, loaded.ActiveCompaction);
            });
            await Same(() => toolPairs.LoadAsync(owner, conversation, provider, Token, activeRun, omitCompactedPayloads: false),
                () => toolPairs.LoadAsync(owner, conversation, provider, Token, activeRun, omitCompactedPayloads: true));
            await Same(() => RunWorker.LoadContextAsync(connectionString, Claim(), Token, omitCompactedPayloads: false),
                () => RunWorker.LoadContextAsync(connectionString, Claim(), Token, omitCompactedPayloads: true));

            static async Task Same<T>(Func<Task<T>> full, Func<Task<T>> optimized)
            {
                var expected = await Assert.ThrowsAnyAsync<Exception>(full);
                var actual = await Assert.ThrowsAnyAsync<Exception>(optimized);
                Assert.Equal(expected.GetType(), actual.GetType());
                Assert.Equal(expected.Message, actual.Message);
            }
        }

        private static string Metadata(HarnessDurableMessage message) =>
            $"{message.Id}|{message.RunId}|{message.RunSequence}|{message.Role}|{message.CreatedAt:O}";

        private static string Metadata(HarnessDurableToolExecution tool) =>
            $"{tool.Id}|{tool.RunId}|{tool.RunSequence}|{tool.TurnGroupId}|{tool.AssistantMessageId}|{tool.CreatedAt:O}";

        private static string Describe(HarnessMessage message) =>
            $"{message.Kind}|{message.Content}|{message.ToolCallId}|{message.SourceMessageId}|{message.ReasoningContent}|" +
            $"{message.ReasoningSource}|" + string.Join(";", message.ToolCalls.Select(call =>
                $"{call.CallId}:{call.Name}:{call.ArgumentsJson}:{call.ExecutedName}"));
    }

    /// <summary>One of ConversationCompactionMaintenancePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CompactedHistoryPayloadPostgreSqlCases
    {
        // persisted: the floor the compaction's activation stored; otherwise the computed recovery path.
        [PostgreSqlTheory]
        [InlineData("run", true)]
        [InlineData("run", false)]
        [InlineData("provider_turn", true)]
        [InlineData("provider_turn", false)]
        [InlineData("ordinary_turn", true)]
        [InlineData("ordinary_turn", false)]
        [InlineData("context_reset", true)]
        [InlineData("context_reset", false)]
        [InlineData("uncompacted", true)]
        public async Task CompactedPayloadOmissionReturnsTheFullLoadsProjectionForEveryCutoffKind(string cutoff, bool persisted)
        {
            await WithHistoryAsync(async history =>
            {
                // Twelve completed runs (reasoning, a tool, an answer), run-less turns between them, a
                // split candidate run with three provider turns, then later turns and the active run.
                var runs = new List<Guid>();
                var ordinaryUsers = new List<Guid>();
                var ordinaryAnswers = new List<Guid>();
                for (var index = 0; index < 12; index++)
                {
                    runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                    ordinaryUsers.Add(await history.RunLessAsync("user", $"Owner note {index}", Minutes(index * 10 + 5)));
                    ordinaryAnswers.Add(await history.RunLessAsync("assistant", $"Note answer {index}", Minutes(index * 10 + 6)));
                }
                var (split, turns) = await history.MultiTurnRunAsync(Minutes(130), 3);
                for (var index = 0; index < 4; index++) await history.CompletedRunAsync(Minutes(140 + index * 10));
                await history.ActiveRunAsync(Minutes(200));

                var expectedOmitted = true;
                switch (cutoff)
                {
                    case "run": await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[8]); break;
                    case "provider_turn": await history.CompactAsync(ConversationCompactionProjection.ProviderTurnKind, turns[1]); break;
                    case "ordinary_turn": await history.CompactAsync(ConversationCompactionProjection.OrdinaryTurnKind, ordinaryAnswers[9]); break;
                    case "context_reset": await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[11], reset: true); break;
                    default: expectedOmitted = false; break;
                }
                if (expectedOmitted)
                {
                    var (stored, computed) = await history.FloorsAsync();
                    Assert.Equal(computed, stored);
                    if (!persisted) await history.ClearPersistedFloorAsync();
                }
                var omitted = await history.AssertEquivalentAsync();
                if (expectedOmitted) Assert.True(omitted > 0, "The compacted prefix was loaded whole.");
                else Assert.Equal(0, omitted);
            });
        }

        // Every row strictly before the cutoff group loses its payload; nothing at or after it does.
        [PostgreSqlFact]
        public async Task CompactedPayloadOmissionCoversExactlyTheRowsBeforeTheCutoffGroup()
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 6; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                await history.ActiveRunAsync(Minutes(100));
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[3]);
                var loaded = await history.LoadMaintenanceAsync(omit: true);
                // Runs 0-2 (user, answer; tool) are omitted; run 3 is the cutoff group, kept whole.
                Assert.Equal(runs.Take(3).ToHashSet(), loaded.Messages.Where(message => message.PayloadOmitted)
                    .Select(message => message.RunId!.Value).ToHashSet());
                Assert.Equal(6, loaded.Messages.Count(message => message.PayloadOmitted));
                Assert.Equal(3, loaded.Tools.Count(tool => tool.PayloadOmitted));
                Assert.All(loaded.Messages.Where(message => message.PayloadOmitted), message =>
                {
                    Assert.Equal("", message.Content);
                    Assert.Null(message.ReasoningSource);
                });
                await history.AssertEquivalentAsync();
            });
        }

        // Rewinds: hidden runs, a run visible only through a prefix, and hidden run-less messages are
        // filtered before projection in both loads. A hidden user message between an ordinary
        // cutoff group's visible start and its cutoff must not raise the payload floor: the run
        // started between them is retained, and an over-high floor would omit it.
        [PostgreSqlFact]
        public async Task CompactedPayloadOmissionFollowsRewindVisibility()
        {
            await WithHistoryAsync(async history =>
            {
                for (var index = 0; index < 4; index++) await history.CompletedRunAsync(Minutes(index * 10));
                var hiddenRun = await history.CompletedRunAsync(Minutes(45));
                await history.HideRunAsync(hiddenRun);
                var prefixRun = await history.CompletedRunAsync(Minutes(50));
                await history.SetVisibleThroughAsync(prefixRun, 1);
                await history.RunLessAsync("user", "Visible group start", Minutes(60));
                var retainedRun = await history.CompletedRunAsync(Minutes(61));
                var hiddenUser = await history.RunLessAsync("user", "Hidden later user", Minutes(62));
                await history.HideMessageAsync(hiddenUser);
                var cut = await history.RunLessAsync("assistant", "Cutoff answer", Minutes(63));
                await history.CompletedRunAsync(Minutes(70));
                await history.ActiveRunAsync(Minutes(80));
                await history.CompactAsync(ConversationCompactionProjection.OrdinaryTurnKind, cut);

                var omitted = await history.AssertEquivalentAsync();
                Assert.True(omitted > 0);
                var loaded = await history.LoadMaintenanceAsync(omit: true);
                var projected = ConversationCompactionProjection.Apply(loaded.Messages, loaded.Tools, loaded.ActiveCompaction);
                Assert.Contains(projected.Messages, message => message.RunId == retainedRun);
                Assert.DoesNotContain(loaded.Messages, message => message.RunId == hiddenRun || message.Id == hiddenUser);
                Assert.DoesNotContain(loaded.Messages, message => message.RunId == prefixRun && message.RunSequence > 1);
            });
        }

        // A persisted floor stays a lower bound after later rewinds that keep the compaction active:
        // they hide only rows after the rewind point, which follows the cutoff.
        [PostgreSqlFact]
        public async Task PersistedPayloadFloorStaysValidAfterLaterRewinds()
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 6; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                await history.RunLessAsync("user", "Group start", Minutes(60));
                var cut = await history.RunLessAsync("assistant", "Cutoff answer", Minutes(61));
                var laterRuns = new List<Guid>();
                for (var index = 0; index < 4; index++) laterRuns.Add(await history.CompletedRunAsync(Minutes(70 + index * 10)));
                var laterUser = await history.RunLessAsync("user", "Later note", Minutes(105));
                await history.ActiveRunAsync(Minutes(120));
                await history.CompactAsync(ConversationCompactionProjection.OrdinaryTurnKind, cut);
                var (before, _) = await history.FloorsAsync();
                Assert.NotNull(before);
                // What a later files-and-conversation rewind leaves: a run hidden whole, one kept up to a
                // tool-group boundary, a later run-less message hidden.
                await history.HideRunAsync(laterRuns[3]);
                await history.SetVisibleThroughAsync(laterRuns[2], 1);
                await history.HideMessageAsync(laterUser);
                var (after, computed) = await history.FloorsAsync();
                Assert.Equal(before, after);
                Assert.Equal(computed, after);
                Assert.True(await history.AssertEquivalentAsync() > 0);
            });
        }

        // A later compaction replaces the persisted row: the superseded compaction's row is removed and
        // the new one equals the bound computed for it.
        [PostgreSqlFact]
        public async Task ALaterCompactionReplacesThePersistedFloor()
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 8; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                await history.ActiveRunAsync(Minutes(100));
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[2]);
                var (first, _) = await history.FloorsAsync();
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[5]);
                var (second, computed) = await history.FloorsAsync();
                Assert.NotEqual(first, second);
                Assert.Equal(computed, second);
                Assert.True(await history.AssertEquivalentAsync() > 0);
            });
        }

        // A rewind that hides the active compaction's cutoff rolls the scope back to the earlier compaction
        // (TranscriptVisibility.ApplyAsync's UPDATE of active_compaction_id): the trigger removes the
        // superseded row and records the reactivated compaction's bound as of the rewound history.
        [PostgreSqlFact]
        public async Task ARewindRollbackToAnEarlierCompactionRecordsItsFloorAgain()
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 8; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                await history.ActiveRunAsync(Minutes(100));
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[2]);
                var earlier = await history.ScalarAsync<Guid>(
                    "SELECT active_compaction_id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'");
                var (first, _) = await history.FloorsAsync();
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[5]);
                foreach (var hidden in runs.Skip(4)) await history.HideRunAsync(hidden);
                await history.ExecuteAsync(
                    "UPDATE execution_scopes SET active_compaction_id=@id WHERE conversation_id=@conversation AND kind='ordinary'",
                    earlier);
                var (restored, computed) = await history.FloorsAsync();
                Assert.Equal(first, restored);
                Assert.Equal(computed, restored);
                Assert.True(await history.AssertEquivalentAsync() > 0);
            });
        }

        // Option (c): a compaction whose stored prefix payload is below the break-even uses the full-load
        // statements; at the break-even the omitting form. The stored size equals the payload of the rows
        // an omitting load leaves out, and both sides of the threshold equal the full load.
        [PostgreSqlFact]
        public async Task CompactedPayloadOmissionIsChosenOnlyAtTheBreakEven()
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 6; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                await history.RunLessAsync("user", "Earlier note", Minutes(55));
                await history.ActiveRunAsync(Minutes(100));
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[4]);
                var stored = await history.StoredBytesAsync();
                Assert.True(stored > 0);
                Assert.Equal(await history.OmittedBytesAsync(), stored);
                Assert.True(stored < CompactedHistoryPayload.OmissionBreakEvenBytes);
                Assert.False(await history.RunContextOmitsNextAsync());
                var below = await history.AssertEquivalentAsync();
                await history.SetStoredBytesAsync(CompactedHistoryPayload.OmissionBreakEvenBytes);
                Assert.True(await history.RunContextOmitsNextAsync());
                Assert.Equal(below, await history.AssertEquivalentAsync());
                Assert.True(below > 0);
                await history.ClearPersistedFloorAsync();
                Assert.True(await history.RunContextOmitsNextAsync());
            });
        }

        // Upgrade: an active compaction stored before the table existed has no row; loaders use the
        // computed path, the schema backfill fills it, and both loads equal the full load.
        [PostgreSqlFact]
        public async Task CompactionsFromBeforeThePersistedFloorAreBackfilled()
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 6; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                await history.ActiveRunAsync(Minutes(100));
                await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[3]);
                await history.ClearPersistedFloorAsync();
                Assert.Null((await history.FloorsAsync()).Stored);
                var computedOmitted = await history.AssertEquivalentAsync();
                await history.ExecuteAsync(CompactedHistoryPayload.SchemaSql, Guid.Empty);
                var (stored, computed) = await history.FloorsAsync();
                Assert.NotNull(stored);
                Assert.Equal(computed, stored);
                Assert.Equal(computedOmitted, await history.AssertEquivalentAsync());
                Assert.True(computedOmitted > 0);
            });
        }

        // Groups tied with the cutoff group's start are never omitted (ties are ordered by ID).
        [PostgreSqlFact]
        public async Task CompactedPayloadOmissionKeepsGroupsTiedWithTheCutoffStart()
        {
            await WithHistoryAsync(async history =>
            {
                await history.CompletedRunAsync(Minutes(0));
                var tiedA = await history.CompletedRunAsync(Minutes(10));
                var tiedB = await history.CompletedRunAsync(Minutes(10));
                var tiedC = await history.RunLessAsync("user", "Same instant", Minutes(10));
                await history.CompletedRunAsync(Minutes(20));
                await history.ActiveRunAsync(Minutes(30));
                await history.CompactAsync(ConversationCompactionProjection.RunKind, tiedA);
                await history.AssertEquivalentAsync();
                var loaded = await history.LoadMaintenanceAsync(omit: true);
                Assert.DoesNotContain(loaded.Messages, message => message.PayloadOmitted
                    && (message.RunId == tiedA || message.RunId == tiedB || message.Id == tiedC));
                Assert.Equal(2, loaded.Messages.Count(message => message.PayloadOmitted));
            });
        }

        // Group validation still covers the whole history: invalid compacted-prefix rows fail every
        // loader exactly as the full load does, from metadata alone.
        [PostgreSqlTheory]
        [InlineData("missing_anchor")]
        [InlineData("split_turn")]
        [InlineData("missing_cutoff")]
        public async Task CompactedPayloadOmissionKeepsWholeHistoryGroupValidation(string defect)
        {
            await WithHistoryAsync(async history =>
            {
                var runs = new List<Guid>();
                for (var index = 0; index < 5; index++) runs.Add(await history.CompletedRunAsync(Minutes(index * 10)));
                var (split, turns) = await history.MultiTurnRunAsync(Minutes(60), 3);
                await history.ActiveRunAsync(Minutes(80));
                switch (defect)
                {
                    case "missing_anchor":
                        // A compacted-prefix run loses its user message: its tool and answer remain.
                        await history.ExecuteAsync("DELETE FROM messages WHERE run_id=@id AND run_sequence=0", runs[1]);
                        await history.CompactAsync(ConversationCompactionProjection.RunKind, runs[3]);
                        break;
                    case "split_turn":
                        // The split run's provider turns stop being contiguous.
                        await history.ExecuteAsync("UPDATE tool_executions SET provider_turn_id=@id WHERE provider_turn_id=" +
                            $"'{turns[2]}'::uuid", turns[0]);
                        await history.CompactAsync(ConversationCompactionProjection.ProviderTurnKind, turns[1]);
                        break;
                    default:
                        await history.CompactAsync(ConversationCompactionProjection.RunKind, Guid.NewGuid());
                        break;
                }
                await history.AssertSameFailureAsync();
            });
        }

        // Without a known active compaction the loaders send their original statement: the omission
        // helpers add no text at all.
        [Fact]
        public void CompactedPayloadHelpersAddNothingWithoutOmission()
        {
            Assert.Equal("m.content", CompactedHistoryPayload.Column(false, "m.content"));
            Assert.Equal("", CompactedHistoryPayload.FlagColumn(false));
            Assert.Equal("", CompactedHistoryPayload.Join("m", null, isMessage: true, keep: "m.run_id = @run_id"));
            Assert.StartsWith("CASE WHEN payload.omitted", CompactedHistoryPayload.Column(true, "m.content"), StringComparison.Ordinal);
            Assert.Equal(", payload.omitted", CompactedHistoryPayload.FlagColumn(true));
        }

        // Apply never returns a row loaded without its payload.
        [Fact]
        public void CompactionProjectionRejectsARetainedOmittedRow()
        {
            var run = Guid.NewGuid();
            var at = HistoryBase;
            var anchor = new HarnessDurableMessage(Guid.NewGuid(), run, 0, "user", "", at) { PayloadOmitted = true };
            var answer = new HarnessDurableMessage(Guid.NewGuid(), run, 1, "assistant", "Answer", at.AddSeconds(1));
            var earlier = new HarnessDurableMessage(Guid.NewGuid(), null, null, "user", "Earlier", at.AddSeconds(-5));
            var compaction = new ActiveConversationCompaction(Guid.NewGuid(), ConversationCompactionProjection.OrdinaryTurnKind,
                earlier.Id, "Summary");
            var failure = Assert.Throws<InvalidOperationException>(() =>
                ConversationCompactionProjection.Apply([earlier, anchor, answer], [], compaction));
            Assert.Contains("without its payload", failure.Message, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => ConversationCompactionProjection.Apply([anchor, answer], [], null));
            // The same rows with the payload present project normally.
            Assert.Equal(2, ConversationCompactionProjection.Apply(
                [earlier, anchor with { PayloadOmitted = false }, answer], [], compaction).Messages.Count);
        }
    }
}
