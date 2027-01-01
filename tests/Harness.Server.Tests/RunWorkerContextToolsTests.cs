using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Compaction's summarizer is an instance default (spec 9.2.1), which only this collection's schema has.
public sealed partial class RunWorkerContextToolsTests
{
    private static async Task VerifySkillDeliveryAsync(bool native, bool automatic = true, bool failProvider = false)
    {
        await using var fixture = await Fixture.CreateAsync(native: native);
        var skills = new SkillStore(fixture.ConnectionString);
        await skills.SetModeAsync(fixture.User.Id, SkillMode.Active, TestContext.Current.CancellationToken);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var task = automatic ? "Inspect the zebra archive before extraction" : "Perform the requested operation";
        await using var source = new NpgsqlCommand("UPDATE messages SET content=@task WHERE run_id=@run RETURNING id", connection);
        source.Parameters.AddWithValue("task", task);
        source.Parameters.AddWithValue("run", fixture.Claim.Id);
        var sourceId = (Guid)(await source.ExecuteScalarAsync())!;
        StoredSkill skill;
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            skill = (await skills.PublishAsync(connection, transaction, fixture.User.Id, fixture.AgentId,
                SkillContractTests.Example, [new SkillSourceProof("message", sourceId,
                    SkillContract.HashContent(task))], false))!;
            Assert.NotNull(skill);
            await transaction.CommitAsync();
        }
        var turns = 0;
        var executor = new Executor(fixture.Claim.ProviderType, async request =>
        {
            turns++;
            Assert.Equal(automatic ? 1 : 0, request.Messages.Count(message => message.Kind == HarnessMessageKind.SkillGuidance));
            if (failProvider) throw new InvalidOperationException("Controlled provider failure after skill submission.");
            var translated = SkillContextProjection.ForProvider(request.Messages);
            Assert.DoesNotContain(translated, message => message.Kind == HarnessMessageKind.SkillGuidance);
            var call = new HarnessToolCall("lookup-zebra", SkillLookupTool.Name, "{\"query\":\"zebra archive\"}");
            if (native)
            {
                var result = await request.OrderedToolCallback!(new(call, []), TestContext.Current.CancellationToken);
                Assert.True(result.Success);
                using var lookup = JsonDocument.Parse(result.Content);
                Assert.Equal(skill.Body, lookup.RootElement.GetProperty("skills")[0].GetProperty("body").GetString());
                return Done(true);
            }
            if (turns == 1) return Tools(call, new HarnessToolCall("lookup-zebra-again", SkillLookupTool.Name, call.ArgumentsJson));
            var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
            Assert.Equal(2, results.Length);
            for (var index = 0; index < results.Length; index++)
            {
                using var lookupResult = JsonDocument.Parse(results[index].Content!);
                var item = lookupResult.RootElement.GetProperty("skills")[0];
                if (!automatic && index == 0)
                {
                    Assert.Equal("full", item.GetProperty("delivery").GetString());
                    Assert.Equal(skill.Body, item.GetProperty("body").GetString());
                }
                else
                {
                    Assert.Equal("already_available", item.GetProperty("delivery").GetString());
                    Assert.False(item.TryGetProperty("body", out _));
                }
            }
            return Done();
        });
        if (failProvider)
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ExecuteAsync(executor,
                new Metrics(fixture.Claim.ProviderType), skillStore: skills));
        else
            await fixture.ExecuteAsync(executor, native ? null : new Metrics(fixture.Claim.ProviderType), native: native, skillStore: skills);
        await using var protection = new NpgsqlCommand("SELECT count(*) FROM skill_context_deliveries WHERE needed_run_id=@run", connection);
        protection.Parameters.AddWithValue("run", fixture.Claim.Id);
        Assert.Equal(0L, await protection.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        if (failProvider) { Assert.Equal(1, turns); return; }
        Assert.Equal(native ? 1 : 2, turns);
        Assert.Equal("succeeded", await fixture.RunStatusAsync());
        Assert.Equal(native ? 1 : 2, await fixture.ToolCountAsync());
    }

    private static async Task VerifySuccessfulCompactionAsync(bool native)
    {
        await using var fixture = await Fixture.CreateAsync(native: native, largeHistory: true);
        var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true);
        using var broadcaster = new AssistantDeltaBroadcaster();
        var maintenance = fixture.Maintenance(metrics, broadcaster, compactable: true);
        var turns = 0;
        var executor = new Executor(fixture.Claim.ProviderType, async request =>
        {
            turns++;
            if (turns == 1)
            {
                Assert.Equal(0, fixture.SummaryMetrics!.CompletionCalls);
                Assert.Contains(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true);
                var call = new HarnessToolCall("successful-compact", ContextTools.CompactName,
                    "{\"hint\":\"Preserve the prior requirement.\"}");
                if (!native) return Tools(call);
                var deferred = await request.OrderedToolCallback!(new(call, []), CancellationToken.None);
                Assert.True(deferred.ContextCheckpointRequested);
                Assert.Equal(("running", (string?)null), await fixture.ToolStateAsync(call.CallId));
                return Done(native: true) with { AssistantContent = "", ContextCheckpoint = true };
            }

            Assert.Equal(2, turns);
            Assert.Equal(native, request.ContextCheckpointResume);
            Assert.Null(request.ContinuationId);
            // The summary ends with the user's messages from it; the message itself is gone.
            Assert.DoesNotContain(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true
                && !message.Content.Contains(TaskLedgerTexts.SummaryHeader, StringComparison.Ordinal));
            Assert.Contains(request.Messages, message => message.Content?.Contains("ACTIVE_SOURCE_MARKER", StringComparison.Ordinal) == true);
            Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
            var result = Assert.Single(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult);
            using var json = JsonDocument.Parse(result.Content!);
            Assert.Equal("compacted", json.RootElement.GetProperty("status").GetString());
            Assert.True(json.RootElement.GetProperty("usage_after").GetInt64() < json.RootElement.GetProperty("usage_before").GetInt64());
            Assert.Equal(("succeeded", "compacted"), await fixture.ToolStateAsync("successful-compact"));
            return Done(native);
        });

        await fixture.ExecuteAsync(executor, native ? null : metrics, maintenance, native);

        Assert.Equal(2, turns);
        Assert.Equal(1, fixture.SummaryMetrics!.CompletionCalls);
        Assert.Equal(1, await fixture.ToolCountAsync());
        Assert.Equal("succeeded", await fixture.RunStatusAsync());
    }

    // The first batch stays below the transport safety net (70% of the 8 MiB
    // conversation text bound); the second completed batch crosses the bound.
    private const int FirstTransportBatch = 90;
    private const int CrossingTransportBatch = 55;
    private const int TransportIterationBytes = 60_000;

    private const int LargestSupportedWindow = 1_048_576;
    // The fixed byte bound that previously triggered compaction regardless of tokens.
    private const int FormerTransportBound = 1_048_576;

    private static HarnessTurnResult LargeToolIteration(int iteration, int bytes = 30_000) => Tools(new HarnessToolCall(
        $"pressure-{iteration}", ExecTool.Name, JsonSerializer.Serialize(new
        {
            command = $"printf x >> pressure-effects; printf 'ITERATION_{iteration} '; head -c {bytes} /dev/zero | tr '\\0' x"
        })));

    private static HarnessTurnResult Batch(int first, int count, int bytes) => Tools(Enumerable.Range(first, count)
        .SelectMany(iteration => LargeToolIteration(iteration, bytes).ToolCalls).ToArray());

    private static HarnessTurnResult Tools(params HarnessToolCall[] calls) =>
        new(null, null, null, null, calls, new(null, null, null), HarnessFinishReason.ToolCalls);

    private static HarnessTurnResult Done(bool native = false) =>
        new(native ? "checkpoint-thread" : null, native ? "checkpoint-turn" : null,
            "Completed.", null, [], new(null, null, null), HarnessFinishReason.Completed);

    private sealed class Executor(string type, Func<HarnessTurnRequest, Task<HarnessTurnResult>> execute) : IProviderTurnExecutor
    {
        public string ProviderType => type;
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => execute(request);
    }

    private sealed class NativeScope : IProviderNativeContinuationCapability
    {
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult("context-checkpoint-test");
    }

    private sealed class Metrics(string type, bool compactable = false, bool increasingCounts = false,
        bool requireHint = true, bool failSummary = false, int countDivisor = 1,
        bool rejectOverAggregate = false, int? contextMaximum = null)
        : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability,
          IProviderRuntimeSystemMessageCapability
    {
        internal int CountCalls { get; private set; }
        internal bool Down { get; set; }
        internal IReadOnlyList<HarnessMessage>? LastCountedMessages { get; private set; }
        internal int CompletionCalls { get; private set; }
        internal const string Summary = "Prior requirement preserved by the controlled summary.";
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Context test metrics",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion, []);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available,
                contextMaximum ?? (compactable ? 120_000 : 10_000)), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetMetadataAsync(provider, cancellationToken);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken)
        {
            if (Down)
                throw new ProviderContextUnavailableException("Exact counting could not reach the provider.",
                    new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"));
            LastCountedMessages = messages;
            HarnessTranscript.Validate(messages);
            if (rejectOverAggregate)
                Assert.True(HarnessTranscript.MeasureUtf8(messages) <= HarnessProviderLimits.MaxConversationContextContentBytes,
                    "Over-limit context must be compacted before any tokenizer request.");
            CountCalls++;
            // Every group's marginal size is zero, deliberately leaving no safe
            // prefix beyond the protected suffix. No summarizer can be invoked.
            return Task.FromResult(compactable ? Count(messages) / countDivisor : increasingCounts ? CountCalls * 100 : 100);
        }
        // A run counts its conversation's effective catalogue (ConversationPromptMetrics), not the full one.
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
            CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken);
        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => compactable
                ? Task.FromResult(Count(messages) / countDivisor)
                : throw new InvalidOperationException("Unexpected summarizer admission.");
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false), options with { Attribution = null });
            return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching, HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false), options with { Attribution = null });
            return CompleteNonStreamingAsync(provider, messages, maxCompletionTokens, temperature,
                maxResponseBytes, promptCaching, cancellationToken);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken)
        {
            Assert.True(compactable, "A no-eligible-history fixture must not call a summarizer.");
            CompletionCalls++;
            if (requireHint) Assert.Contains("Preserve the prior requirement.", messages.Last().Content);
            if (failSummary) throw new InvalidOperationException("Controlled summarizer failure.");
            return Task.FromResult(new HarnessTextCompletion(Summary, HarnessFinishReason.Completed,
                new HarnessTextUsage(Count(messages) / countDivisor, 8, Count(messages) / countDivisor + 8)));
        }
        internal static int Count(IReadOnlyList<HarnessMessage> messages) =>
            10 + messages.Sum(message => (message.Content?.Length ?? 0)
                + message.ToolCalls.Sum(call => call.ArgumentsJson.Length + call.Name.Length));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required IConfiguration Configuration { get; init; }
        internal required string ConnectionString { get; init; }
        internal required CurrentUser User { get; init; }
        internal required Guid AgentId { get; init; }
        internal required RunWorker.RunClaim Claim { get; init; }
        internal required WorkspaceSettings Workspaces { get; init; }
        internal required string WorkspaceRoot { get; init; }
        internal required string DefaultProviderType { get; init; }
        internal Metrics? SummaryMetrics { get; private set; }

        internal static async Task<Fixture> CreateAsync(bool native = false, bool isolated = false, bool largeHistory = false,
            bool noPriorHistory = false)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(connectionString,
                $"context-tools-{Guid.NewGuid():N}", "Context tools owner");
            var user = await TestDatabase.InitializeAsync(configuration);
            try
            {
                var agent = Guid.NewGuid();
                var conversation = Guid.NewGuid();
                var run = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Context tools agent', 'Complete the requested work.');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Context tools');
                    INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                    SELECT @run,@owner,@conversation,'isolated',@run WHERE @isolated;
                    INSERT INTO runs (id, owner_user_id, conversation_id, status,execution_scope_id)
                    VALUES (@run, @owner, @conversation, 'queued',CASE WHEN @isolated THEN @run ELSE NULL END);
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'user', 'Prior requirement.', '2026-01-01T00:00:00Z');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Act on the requirement.', '2026-01-02T00:00:00Z');
                    """, connection);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("owner", user.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                seed.Parameters.AddWithValue("isolated", isolated);
                await seed.ExecuteNonQueryAsync();
                if (noPriorHistory)
                {
                    await using var removeHistory = new NpgsqlCommand(
                        "DELETE FROM messages WHERE conversation_id=@conversation AND run_id IS NULL", connection);
                    removeHistory.Parameters.AddWithValue("conversation", conversation);
                    await removeHistory.ExecuteNonQueryAsync();
                }
                if (largeHistory)
                {
                    await using var expand = new NpgsqlCommand("""
                        UPDATE messages SET content=@old WHERE conversation_id=@conversation AND run_id IS NULL;
                        UPDATE messages SET content=@active WHERE run_id=@run;
                        """, connection);
                    expand.Parameters.AddWithValue("conversation", conversation);
                    expand.Parameters.AddWithValue("run", run);
                    expand.Parameters.AddWithValue("old", "OLD_SOURCE_MARKER " + new string('o', 40_000));
                    expand.Parameters.AddWithValue("active", "ACTIVE_SOURCE_MARKER " + new string('a', 30_000));
                    await expand.ExecuteNonQueryAsync();
                }
                var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(connectionString));
                Assert.Equal(run, claim.Id);
                var defaultProviderType = claim.ProviderType;
                // Snapshot-only overrides keep the fake native provider entirely local.
                if (native) claim = claim with { ProviderType = ProviderTypes.Codex, ProviderBaseUrl = null };
                Assert.Equal(isolated, claim.Isolated);
                var root = Directory.CreateTempSubdirectory("harness-context-tools-").FullName;
                return new()
                {
                    Configuration = configuration,
                    ConnectionString = connectionString,
                    User = user,
                    AgentId = agent,
                    Claim = claim,
                    WorkspaceRoot = root,
                    Workspaces = TestWorkspaces.Create(root),
                    DefaultProviderType = defaultProviderType
                };
            }
            catch
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
                throw;
            }
        }

        internal ConversationCompactionMaintenance Maintenance(Metrics metrics, AssistantDeltaBroadcaster broadcaster,
            bool compactable = false, bool requireHint = true)
        {
            var policy = new CompactionPolicySettings();
            var registry = new ProviderRegistryStore(Configuration);
            SummaryMetrics = metrics.Descriptor.Type == DefaultProviderType ? metrics : new Metrics(DefaultProviderType, compactable, requireHint: requireHint);
            var adapters = new ProviderAdapterCatalog(ReferenceEquals(SummaryMetrics, metrics) ? [metrics] : [metrics, SummaryMetrics]);
            var summary = new ProviderCompactionService(policy, registry, adapters);
            return new(Configuration, policy, new StaticRuntimeSettingsAccessor(16), adapters, summary,
                broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
        }

        internal Task ExecuteAsync(Executor executor, Metrics? metrics,
            ConversationCompactionMaintenance? maintenance = null, bool native = false,
            bool withRuntimeStatus = false, SkillStore? skillStore = null, SshService? ssh = null,
            RunProviderPauses? pauses = null, RunWorker.RunClaim? claim = null) =>
            RunWorker.ExecuteClaimedRunAsync(ConnectionString, Workspaces, claim ?? Claim, executor, metrics,
                native ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                    : ProviderCapabilities.DeferredToolExecution,
                cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                providerNativeContinuation: native ? new NativeScope() : null,
                conversationCompactionMaintenance: maintenance,
                runtimeContextStatusService: withRuntimeStatus ? new RuntimeContextStatusService() : null,
                providerRuntimeSystemMessage: withRuntimeStatus ? metrics : null,
                contextStatusService: new(new()), skillStore: skillStore, ssh: ssh, pauses: pauses,
                execRuntime: new InProcessExecRuntime(_ => Workspaces.EnsureAgentWorkspace(User.Id, AgentId)));

        internal async Task<(string Status, string? Outcome)> ToolStateAsync(string callId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT status, provider_result_content::jsonb->>'status'
                FROM tool_executions WHERE run_id=@run AND provider_call_id=@call
                """, connection);
            command.Parameters.AddWithValue("run", Claim.Id);
            command.Parameters.AddWithValue("call", callId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }

        internal async Task<bool> LatestCompactionHasArchiveAndRecentAsync() => (bool)(await ScalarAsync(
            "SELECT content <> '' AND recent_content <> '' FROM conversation_compactions WHERE trigger_run_id=@run AND status='succeeded' ORDER BY created_at DESC LIMIT 1"))!;

        internal async Task<int> VerbatimSuccessfulPressureToolCountAsync() => Convert.ToInt32(await ScalarAsync(
            "SELECT count(*) FROM tool_executions WHERE run_id=@run AND status='succeeded' AND provider_result_content LIKE '%ITERATION_%'"));

        internal async Task<int> SuccessfulCompactionCountAsync() => Convert.ToInt32(await ScalarAsync(
            "SELECT count(*) FROM conversation_compactions WHERE trigger_run_id=@run AND status='succeeded'"));

        internal async Task<(string Unit, long Before, long After, long Maximum)> LatestCompactionMeasurementAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT context_usage_unit, context_tokens_before, context_tokens_after, context_maximum_tokens
                FROM conversation_compactions WHERE trigger_run_id=@run AND status='succeeded'
                ORDER BY created_at DESC LIMIT 1
                """, connection);
            command.Parameters.AddWithValue("run", Claim.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetString(0), Convert.ToInt64(reader.GetValue(1)), Convert.ToInt64(reader.GetValue(2)),
                Convert.ToInt64(reader.GetValue(3)));
        }

        internal async Task<string?> LatestCompactionCutoffKindAsync() => (string?)(await ScalarAsync(
            "SELECT cutoff_kind FROM conversation_compactions WHERE trigger_run_id=@run AND status='succeeded' ORDER BY created_at DESC LIMIT 1"));

        internal async Task<int> ToolCountAsync() => Convert.ToInt32(await ScalarAsync(
            "SELECT count(*) FROM tool_executions WHERE run_id=@run"));
        internal async Task<string> RunStatusAsync() => (string)(await ScalarAsync(
            "SELECT status FROM runs WHERE id=@run"))!;
        internal async Task<long?> RunUsageAsync(string column) => await ScalarAsync(
            $"SELECT {column} FROM runs WHERE id=@run") is long value ? value : null;
        private async Task<object?> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("run", Claim.Id);
            return await command.ExecuteScalarAsync();
        }
        public async ValueTask DisposeAsync()
        {
            try { await PostgresTestSupport.DeleteUsers(ConnectionString, User.Id); }
            finally { Directory.Delete(WorkspaceRoot, recursive: true); }
        }
    }

    /// <summary>One of RunWorkerContextToolsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerContextToolsCases1
    {
        [PostgreSqlFact]
        public Task ReviewedSkillsAreInjectedAndLookedUpByDeferredProvider() => VerifySkillDeliveryAsync(false);

        [PostgreSqlFact]
        public Task ReviewedSkillsAreInjectedAndLookedUpByNativeProvider() => VerifySkillDeliveryAsync(true);

        [PostgreSqlFact]
        public Task RepeatedDeferredLookupsReuseTheFirstFullBody() => VerifySkillDeliveryAsync(false, automatic: false);

        [PostgreSqlFact]
        public async Task LookupServiceDeadlineFailsOnlyTheToolWhenModeReadIsBlocked()
        {
            await using var fixture = await Fixture.CreateAsync(native: true);
            var ct = TestContext.Current.CancellationToken;
            var skills = new SkillStore(fixture.ConnectionString);
            await skills.SetModeAsync(fixture.User.Id, SkillMode.Active, ct);
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await using var block = new NpgsqlCommand("LOCK TABLE user_skill_settings IN ACCESS EXCLUSIVE MODE", connection, transaction);
                await block.ExecuteNonQueryAsync(ct);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = await request.OrderedToolCallback!(new(
                    new HarnessToolCall("bounded-lookup", SkillLookupTool.Name, "{}"), []), ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.False(result.Success);
                Assert.Contains("Skill retrieval is unavailable", result.Content);
                Assert.InRange(watch.Elapsed.TotalSeconds, 1, 8);
                await transaction.RollbackAsync(ct);
                return Done(true);
            });
            await fixture.ExecuteAsync(executor, null, native: true, skillStore: skills);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
            Assert.Equal(1, await fixture.ToolCountAsync());
        }

        [PostgreSqlFact]
        public Task FailedProviderDispatchReleasesSkillProtection() => VerifySkillDeliveryAsync(false, failProvider: true);

        [PostgreSqlFact]
        public Task DeferredSuccessfulCompactionReloadsTheCommittedSummaryAndKeepsTheActiveToolExchange() =>
            VerifySuccessfulCompactionAsync(native: false);

        [PostgreSqlFact]
        public Task NativeSuccessfulCompactionReloadsTheCommittedSummaryAndKeepsTheActiveToolExchange() =>
            VerifySuccessfulCompactionAsync(native: true);

        [PostgreSqlFact]
        public async Task CompactionRetainsOnlyPostCompactionLookupBodiesInRuntimeAndEstimate()
        {
            await using var fixture = await Fixture.CreateAsync();
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            var compaction = Guid.NewGuid();
            await using (var seed = new NpgsqlCommand($$"""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,provider_result_content,
                    command,status,exit_code,requested_at,started_at,completed_at)
                VALUES(gen_random_uuid(),@owner,@agent,@conversation,@run,1,1,'old-skill',gen_random_uuid(),'skill_lookup','{}',
                    '{"status":"matched","skills":[{"id":"32f39057-c67c-4441-a74d-dd2b3c5d02ae","revision":1,"body":"OLD_MANUAL_BODY"}]}',
                    'skill_lookup','succeeded',0,'2026-01-03T00:00:00Z','2026-01-03T00:00:00Z','2026-01-03T00:00:00Z'),
                    (gen_random_uuid(),@owner,@agent,@conversation,@run,2,2,'new-skill',gen_random_uuid(),'skill_lookup','{}',
                    '{"status":"matched","skills":[{"id":"16ee6b0f-30ef-4b63-a24f-63c7c1de5637","revision":1,"body":"NEW_MANUAL_BODY"}]}',
                    'skill_lookup','succeeded',0,'2026-01-05T00:00:00Z','2026-01-05T00:00:00Z','2026-01-05T00:00:00Z');
                INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,trigger_run_id,status,
                    cutoff_kind,cutoff_source_id,cutoff_created_at,source_unit_count,source_rendered_tokens,source_digest,model,
                    content,recent_content,output_rendered_tokens,created_at,completed_at,{{PostgresTestSupport.CompactionProviderColumns}})
                SELECT @compaction,@owner,@conversation,@run,'succeeded','ordinary_turn',id,created_at,1,100,repeat('a',64),'summary',
                    'Prior requirement summary.','',10,'2026-01-04T00:00:00Z','2026-01-04T00:00:00Z',{{PostgresTestSupport.CompactionProviderValues}}
                FROM messages WHERE conversation_id=@conversation AND run_id IS NULL;
                UPDATE execution_scopes SET active_compaction_id=@compaction WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run);
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", fixture.User.Id); seed.Parameters.AddWithValue("agent", fixture.AgentId);
                seed.Parameters.AddWithValue("conversation", fixture.Claim.ConversationId); seed.Parameters.AddWithValue("run", fixture.Claim.Id);
                seed.Parameters.AddWithValue("compaction", compaction);
                await seed.ExecuteNonQueryAsync();
            }
            static void Verify(IReadOnlyList<HarnessMessage> messages)
            {
                // Every request of this context window has the day of its compaction for the template, also when it is only counted.
                Assert.Equal(InstanceTimeZone.Day(new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc), InstanceTimeZone.Current), messages[0].ContextDay);
                var oldResult = Assert.Single(messages, message => message.ToolCallId == "old-skill");
                Assert.DoesNotContain("OLD_MANUAL_BODY", oldResult.Content!);
                Assert.Contains("32f39057-c67c-4441-a74d-dd2b3c5d02ae", oldResult.Content!);
                Assert.Contains("NEW_MANUAL_BODY", Assert.Single(messages, message => message.ToolCallId == "new-skill").Content!);
            }
            var metrics = new Metrics(fixture.Claim.ProviderType);
            var adapters = new ProviderAdapterCatalog([metrics]);
            var estimator = new ConversationContextService(fixture.Configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
            Assert.NotNull(await estimator.EstimateAsync(fixture.Claim.ConversationId, fixture.User.Id, null, TestContext.Current.CancellationToken));
            Verify(metrics.LastCountedMessages!);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster);
            var claim = fixture.Claim;
            var provider = new ProviderConfig(claim.ProviderId, claim.OwnerUserId, claim.ProviderName, claim.ProviderType,
                claim.ProviderBaseUrl, claim.ProviderModel, claim.ProviderRequestTimeout, true, 0,
                ConfigurationJson: claim.ProviderConfigurationJson);
            await maintenance.TryMaintainConversationAsync(claim.OwnerUserId, claim.ConversationId, claim.Id, provider,
                TestContext.Current.CancellationToken);
            Verify(metrics.LastCountedMessages!);
            Assert.Equal(0, fixture.SummaryMetrics!.CompletionCalls);
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                Verify(request.Messages);
                return Task.FromResult(Done());
            });
            await fixture.ExecuteAsync(executor, metrics);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task StatusAdvancesWhileInjectedSnapshotStaysFixedWithoutExtraCounting()
        {
            await using var fixture = await Fixture.CreateAsync();
            var metrics = new Metrics(fixture.Claim.ProviderType, increasingCounts: true);
            var turns = 0;
            string? initialNotice = null;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                var notice = Assert.Single(request.Messages,
                    message => message.Kind == HarnessMessageKind.RuntimeInstruction).Content;
                initialNotice ??= notice;
                Assert.Equal(initialNotice, notice);
                Assert.Contains("100 / 10,000 tokens", notice);
                Assert.Contains("Context utilization: 100 / 10,000 tokens", notice);
                Assert.Equal(turns + 1, metrics.CountCalls); // Initial before/after notice, then one per request.
                if (turns > 1)
                {
                    var result = request.Messages.Last(message => message.Kind == HarnessMessageKind.ToolResult);
                    using var json = JsonDocument.Parse(result.Content!);
                    var measurement = json.RootElement.GetProperty("measurement");
                    Assert.Equal(turns * 100, measurement.GetProperty("prompt_usage").GetInt32());
                    Assert.Equal(turns - 1, measurement.GetProperty("request_sequence").GetInt32());
                }
                return Task.FromResult(turns < 3
                    ? Tools(new HarnessToolCall($"snapshot-status-{turns}", ContextTools.StatusName, "{}"))
                    : Done());
            });

            await fixture.ExecuteAsync(executor, metrics, withRuntimeStatus: true);

            Assert.Equal(3, turns);
            Assert.Equal(4, metrics.CountCalls);
            Assert.Equal(0, metrics.CompletionCalls);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task NoOpCheckpointKeepsTheRecordedStatusAndTheWirePrefix()
        {
            await using var fixture = await Fixture.CreateAsync();
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster);
            var requests = new List<IReadOnlyList<HarnessMessage>>();
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                requests.Add(request.Messages.ToArray());
                return Task.FromResult(requests.Count == 1
                    ? Tools(new HarnessToolCall("compact", ContextTools.CompactName, "{}"))
                    : Done());
            });

            await fixture.ExecuteAsync(executor, metrics, maintenance, withRuntimeStatus: true);

            Assert.Equal(2, requests.Count);
            Assert.Equal(("succeeded", "no_eligible_history"), await fixture.ToolStateAsync("compact"));
            // The checkpoint reload renders the run's recorded frame instead of a new
            // status, so the rebuilt request extends the request already sent.
            var before = OpenAiChatMessageTranslator.Translate(requests[0]).Select(item => JsonSerializer.Serialize(item)).ToArray();
            var after = OpenAiChatMessageTranslator.Translate(requests[1]).Select(item => JsonSerializer.Serialize(item)).ToArray();
            Assert.Equal(before, after.Take(before.Length));
            Assert.Equal(
                Assert.Single(requests[0], message => message.Kind == HarnessMessageKind.RuntimeInstruction).Content,
                Assert.Single(requests[1], message => message.Kind == HarnessMessageKind.RuntimeInstruction).Content);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task DeferredStatusReusesTheAdmittedMeasurementForMultipleQueries()
        {
            await using var fixture = await Fixture.CreateAsync();
            var metrics = new Metrics(fixture.Claim.ProviderType);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                if (turns == 1)
                {
                    Assert.Equal(1, metrics.CountCalls);
                    return Task.FromResult(Tools(
                        new("status-1", ContextTools.StatusName, "{}"),
                        new("status-2", ContextTools.StatusName, "{}")));
                }
                Assert.Equal(2, metrics.CountCalls);
                var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                Assert.Equal(2, results.Length);
                Assert.Equal(results[0].Content, results[1].Content);
                foreach (var result in results)
                {
                    using var json = JsonDocument.Parse(result.Content!);
                    Assert.Equal("last_admitted_request", json.RootElement.GetProperty("measurement_scope").GetString());
                    Assert.Equal(100, json.RootElement.GetProperty("measurement").GetProperty("prompt_usage").GetInt32());
                    Assert.Equal(1, json.RootElement.GetProperty("measurement").GetProperty("request_sequence").GetInt32());
                    Assert.Equal(10_000, json.RootElement.GetProperty("model_capacity_tokens").GetInt32());
                    Assert.Equal(16, json.RootElement.GetProperty("reserved_response_headroom_tokens").GetInt32());
                }
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics);

            Assert.Equal(2, turns);
            Assert.Equal(2, metrics.CountCalls);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task StatusExcludesIncompleteBatchWithAnAlreadyRejectedLaterSibling()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.Equal(turns, metrics.CountCalls);
                if (turns == 1)
                    return Task.FromResult(Tools(
                        new("mixed-status", ContextTools.StatusName, "{}"),
                        new("mixed-invalid", ExecTool.Name, "{\"command\":42}"),
                        new("mixed-valid", ExecTool.Name, "{\"command\":\"printf x >> mixed-effects\"}")));
                Assert.Equal(2, turns);
                var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                Assert.Equal(3, results.Length);
                using var status = JsonDocument.Parse(Assert.Single(results,
                    message => message.ToolCallId == "mixed-status").Content!);
                Assert.Equal("last_admitted_request", status.RootElement.GetProperty("measurement_scope").GetString());
                Assert.Equal(100, status.RootElement.GetProperty("measurement").GetProperty("prompt_usage").GetInt32());
                Assert.Contains(results, message => message.ToolCallId == "mixed-invalid");
                Assert.Contains(results, message => message.ToolCallId == "mixed-valid");
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics);

            Assert.Equal(("succeeded", (string?)null), await fixture.ToolStateAsync("mixed-status"));
            Assert.Equal("malformed_arguments", (await fixture.ToolStateAsync("mixed-invalid")).Status);
            Assert.Equal("succeeded", (await fixture.ToolStateAsync("mixed-valid")).Status);
            Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "mixed-effects")));
            Assert.Equal(2, metrics.CountCalls);
            Assert.Equal(0, metrics.CompletionCalls);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task StatusSeesOlderCompletedIterationsWithinTheActiveRun()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.Equal(turns, metrics.CountCalls);
                if (turns <= 3)
                    return Task.FromResult(Tools(new HarnessToolCall(
                        $"history-status-{turns}", ContextTools.StatusName, "{}")));
                Assert.Equal(4, turns);
                var result = Assert.Single(request.Messages,
                    message => message.ToolCallId == "history-status-3" && message.Kind == HarnessMessageKind.ToolResult);
                using var status = JsonDocument.Parse(result.Content!);
                Assert.True(status.RootElement.GetProperty("older_history_candidate_groups").GetInt32() > 0);
                Assert.Equal(3, status.RootElement.GetProperty("measurement").GetProperty("request_sequence").GetInt32());
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics);

            Assert.Equal(4, metrics.CountCalls);
            Assert.Equal(0, metrics.CompletionCalls);
            Assert.Equal(3, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task DeferredCompactionSettlesWholeToolBatchBeforeRebuildingWithoutRepeatingSideEffects()
        {
            await using var fixture = await Fixture.CreateAsync();
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                if (turns == 1)
                    return Task.FromResult(Tools(
                        new("side-effect", ExecTool.Name, "{\"command\":\"printf x >> checkpoint-count\"}"),
                        new("compact", ContextTools.CompactName, "{\"hint\":\"Preserve the prior requirement.\"}")));
                Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                    && message.Content!.Contains("no_eligible_history", StringComparison.Ordinal));
                Assert.DoesNotContain(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                    && message.Content!.Contains("Accepted for the next safe", StringComparison.Ordinal));
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics, maintenance);

            Assert.Equal(2, turns);
            Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "checkpoint-count")));
            Assert.Equal(("succeeded", "no_eligible_history"), await fixture.ToolStateAsync("compact"));
            Assert.Equal(2, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // Production context_compact calls with an empty hint were rejected four times. A
        // blank hint is the omitted-hint request; the settled receipt says it was ignored.
        [PostgreSqlFact]
        public async Task EmptyCompactionHintRunsAsOmittedAndTheSettledReceiptSaysSo()
        {
            await using var fixture = await Fixture.CreateAsync();
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster);
            var turns = 0;
            string? receipt = null;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                if (turns == 1)
                    return Task.FromResult(Tools(new HarnessToolCall("blank-hint", ContextTools.CompactName, "{\"hint\":\"\"}")));
                receipt = request.Messages.LastOrDefault(message => message.Kind == HarnessMessageKind.ToolResult)?.Content;
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics, maintenance);

            Assert.Equal(2, turns);
            Assert.Equal(("succeeded", "no_eligible_history"), await fixture.ToolStateAsync("blank-hint"));
            using var json = JsonDocument.Parse(receipt!);
            Assert.Equal("no_eligible_history", json.RootElement.GetProperty("status").GetString());
            Assert.Equal("Ignored the empty hint; omit hint when there are no preservation priorities.",
                json.RootElement.GetProperty("note").GetString());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // The rebuilt request is counted before its call: a provider that went down while the tool group ran pauses the
        // run there, with the group settled, and the resumed run neither repeats the tool nor its provider step.
        [PostgreSqlFact]
        public async Task AProviderDownAtAContextCheckpointPausesTheRunInsteadOfFailingIt()
        {
            await using var fixture = await Fixture.CreateAsync();
            await using var harness = new RunWorkerPostgreSqlTests.PauseHarness(fixture.ConnectionString);
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                if (++turns == 1)
                {
                    metrics.Down = true;
                    return Task.FromResult(Tools(new HarnessToolCall("compact", ContextTools.CompactName, "{}")));
                }
                Assert.Single(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult);
                return Task.FromResult(Done());
            });

            await Assert.ThrowsAsync<RunPausedException>(() =>
                fixture.ExecuteAsync(executor, metrics, maintenance, pauses: harness.Pauses));

            Assert.Equal(1, turns);
            var paused = await RunWorkerPostgreSqlTests.ReadPauseAsync(fixture.ConnectionString, fixture.Claim.Id);
            Assert.Equal(("running", true, (string?)null), (paused.Status, paused.Paused, paused.Error));
            Assert.Equal((1, 1), (paused.State!.ToolSequence, paused.State.ProviderSteps));
            // The compaction met the same outage and reported it; its group is settled either way.
            Assert.Equal("execution_failed", (await fixture.ToolStateAsync("compact")).Status);

            metrics.Down = false;
            await harness.RecoverAsync(RunWorkerPostgreSqlTests.Live(fixture.Claim));
            var resumed = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
            Assert.Equal(fixture.Claim.Id, resumed.Id);
            harness.Pauses.Claimed(resumed.Id);
            await fixture.ExecuteAsync(executor, metrics, maintenance, pauses: harness.Pauses, claim: resumed);

            Assert.Equal(2, turns);
            Assert.Equal(1, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task DeferredCompactionBeforeAnotherToolIsRejectedWithoutStartingMaintenance()
        {
            await using var fixture = await Fixture.CreateAsync();
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var firstAdmissionCounts = 0;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                turns++;
                if (turns == 1)
                {
                    firstAdmissionCounts = metrics.CountCalls;
                    return Tools(new("nonfinal-compact", ContextTools.CompactName, "{}"),
                        new("after-compact", ContextTools.StatusName, "{}"));
                }
                Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                    && message.Content!.Contains("must be the final tool", StringComparison.Ordinal));
                Assert.Equal("malformed_arguments", (await fixture.ToolStateAsync("nonfinal-compact")).Status);
                return Done();
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(2, turns);
            Assert.Equal(firstAdmissionCounts + 1, metrics.CountCalls);
            Assert.Equal(0, metrics.CompletionCalls);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }
    }

    /// <summary>One of RunWorkerContextToolsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerContextToolsCases2
    {
        [PostgreSqlFact]
        public async Task NativeCompactionWaitsForCheckpointAndResumesFreshWithSettledExchange()
        {
            await using var fixture = await Fixture.CreateAsync(native: true);
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                turns++;
                if (turns == 1)
                {
                    Assert.False(request.ContextCheckpointResume);
                    var response = await request.OrderedToolCallback!(
                        new(new("native-compact", ContextTools.CompactName, "{}"), []), CancellationToken.None);
                    Assert.True(response.ContextCheckpointRequested);
                    Assert.Contains("deferred", response.Content);
                    Assert.Equal(("running", (string?)null), await fixture.ToolStateAsync("native-compact"));
                    return Done(native: true) with { AssistantContent = "", ContextCheckpoint = true };
                }

                Assert.Equal(2, turns);
                Assert.True(request.ContextCheckpointResume);
                Assert.Null(request.ContinuationId);
                Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                    && message.Content!.Contains("no_eligible_history", StringComparison.Ordinal));
                Assert.Equal(("succeeded", "no_eligible_history"), await fixture.ToolStateAsync("native-compact"));
                var countBefore = metrics.CountCalls;
                var repeated = await request.OrderedToolCallback!(
                    new(new("native-repeat", ContextTools.CompactName, "{}"), []), CancellationToken.None);
                Assert.False(repeated.ContextCheckpointRequested);
                Assert.Contains("no_eligible_history", repeated.Content);
                var status = await request.OrderedToolCallback!(
                    new(new("native-status", ContextTools.StatusName, "{}"), []), CancellationToken.None);
                Assert.False(status.ContextCheckpointRequested);
                using var json = JsonDocument.Parse(status.Content);
                Assert.False(json.RootElement.TryGetProperty("model_capacity_tokens", out _));
                Assert.Equal("unavailable", json.RootElement.GetProperty("measurement_scope").GetString());
                Assert.Equal(countBefore, metrics.CountCalls);
                return Done(native: true);
            });

            await fixture.ExecuteAsync(executor, null, maintenance, native: true);

            Assert.Equal(2, turns);
            Assert.Equal(3, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task IsolatedNativeRunReportsUnavailableMaintenanceWithoutCheckpointOrHistoryLeak()
        {
            await using var fixture = await Fixture.CreateAsync(native: true, isolated: true);
            var calls = 0;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                calls++;
                Assert.DoesNotContain(request.Messages, message => message.Content == "Prior requirement.");
                var response = await request.OrderedToolCallback!(
                    new(new("isolated-compact", ContextTools.CompactName, "{}"), []), CancellationToken.None);
                Assert.False(response.ContextCheckpointRequested);
                Assert.Contains("Conversation compaction is unavailable.", response.Content);
                Assert.Equal(("execution_failed", "execution_failed"), await fixture.ToolStateAsync("isolated-compact"));
                return Done(native: true);
            });

            await fixture.ExecuteAsync(executor, null, native: true);

            Assert.Equal(1, calls);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task NativeMissingCheckpointAcknowledgementCannotStartCompactionOrResume()
        {
            await using var fixture = await Fixture.CreateAsync(native: true, largeHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster, compactable: true);
            var turns = 0;
            var countAtAdmission = 0;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                turns++;
                countAtAdmission = metrics.CountCalls;
                Assert.Equal(0, fixture.SummaryMetrics!.CompletionCalls);
                var response = await request.OrderedToolCallback!(
                    new(new("unacknowledged", ContextTools.CompactName, "{}"), []), CancellationToken.None);
                Assert.True(response.ContextCheckpointRequested);
                return Done(native: true);
            });

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.ExecuteAsync(executor, null, maintenance, native: true));

            Assert.Contains("did not acknowledge", failure.Message);
            Assert.Equal(1, turns);
            Assert.Equal(countAtAdmission, metrics.CountCalls);
            Assert.Equal(0, fixture.SummaryMetrics!.CompletionCalls);
            Assert.Equal(("running", (string?)null), await fixture.ToolStateAsync("unacknowledged"));
        }

        [PostgreSqlFact]
        public async Task AutomaticPressureCompactsCompletedIterationsWithinOneRunWithoutRepeatingTools()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, requireHint: false);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.Contains(request.Messages, message => message.Content == "Act on the requirement.");
                if (turns <= 3)
                {
                    Assert.Equal(0, metrics.CompletionCalls);
                    return Task.FromResult(LargeToolIteration(turns));
                }
                Assert.Equal(4, turns);
                Assert.Equal(1, metrics.CompletionCalls);
                Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                Assert.DoesNotContain(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                    && message.ToolCallId == "pressure-1");
                Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                    && message.ToolCallId == "pressure-3");
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(4, turns);
            Assert.Equal(3, await fixture.ToolCountAsync());
            Assert.Equal("provider_turn", await fixture.LatestCompactionCutoffKindAsync());
            Assert.Equal("xxx", await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // Each attempt can take minutes of the summarizer, and what made it fail is mostly still there a step later.
        [PostgreSqlFact]
        public async Task ASummaryThatFailedIsNotRequestedAgainAtEveryStep()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, requireHint: false, failSummary: true);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var (turns, attempts) = (0, new List<int>());
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                attempts.Add(metrics.CompletionCalls);
                // Three large steps reach the trigger, eight small ones add little, and one more adds a twentieth of the window.
                return Task.FromResult(++turns switch
                {
                    <= 3 => LargeToolIteration(turns),
                    <= 11 => LargeToolIteration(turns, 50),
                    12 => LargeToolIteration(turns, 6_000),
                    _ => Done()
                });
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal([0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2], attempts);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task NativePressureReportsStatusWithoutInterruptingSiblingToolCallbacks()
        {
            await using var fixture = await Fixture.CreateAsync(native: true, noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, requireHint: false);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = fixture.Maintenance(metrics, broadcaster, compactable: true, requireHint: false);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                turns++;
                request.UsageUpdatedCallback!(new HarnessTurnUsage(null, null, null,
                    ContextTokens: 90_000, ContextMaximumTokens: 120_000));
                for (var iteration = 1; iteration <= 3; iteration++)
                {
                    var result = await request.OrderedToolCallback!(new(
                        Assert.Single(LargeToolIteration(iteration).ToolCalls), []), CancellationToken.None);
                    Assert.True(result.Success);
                    Assert.False(result.ContextCheckpointRequested);
                }
                var status = await request.OrderedToolCallback!(new(
                    new("native-pressure-status", ContextTools.StatusName, "{}"), []), CancellationToken.None);
                Assert.False(status.ContextCheckpointRequested);
                using var json = JsonDocument.Parse(status.Content);
                Assert.Equal("last_provider_report", json.RootElement.GetProperty("measurement_scope").GetString());
                Assert.Equal(90_000, json.RootElement.GetProperty("measurement").GetProperty("prompt_usage").GetInt32());
                return Done(native: true);
            });

            await fixture.ExecuteAsync(executor, null, maintenance, native: true);

            Assert.Equal(1, turns);
            Assert.Equal(0, fixture.SummaryMetrics!.CompletionCalls);
            Assert.Equal(4, await fixture.ToolCountAsync());
            Assert.Equal("xxx", await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task FailedSummaryOfOverLimitBatchRejectsLocallyWithoutTokenizationOrReplay()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true,
                requireHint: false, failSummary: true, countDivisor: 10, rejectOverAggregate: true,
                contextMaximum: LargestSupportedWindow);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.InRange(turns, 1, 2);
                if (turns == 2)
                {
                    var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                    Assert.Equal(FirstTransportBatch, results.Length);
                    Assert.Equal(Enumerable.Range(1, FirstTransportBatch).Select(iteration => $"pressure-{iteration}"),
                        results.Select(message => message.ToolCallId));
                    Assert.InRange(HarnessTranscript.MeasureUtf8(request.Messages), FormerTransportBound,
                        HarnessProviderLimits.MaxConversationContextContentBytes * 7L / 10);
                }
                return Task.FromResult(turns == 1
                    ? Batch(1, FirstTransportBatch, TransportIterationBytes)
                    : Batch(FirstTransportBatch + 1, CrossingTransportBatch, TransportIterationBytes));
            });

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ExecuteAsync(
                executor, metrics, fixture.Maintenance(metrics, broadcaster)));

            const int total = FirstTransportBatch + CrossingTransportBatch;
            Assert.Contains("context", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, turns);
            Assert.Equal(1, metrics.CompletionCalls);
            Assert.Equal(0, await fixture.SuccessfulCompactionCountAsync());
            Assert.Equal(total, await fixture.ToolCountAsync());
            Assert.Equal(total, await fixture.VerbatimSuccessfulPressureToolCountAsync());
            Assert.Equal(new string('x', total), await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
        }

        [PostgreSqlFact]
        public async Task CompletedBatchCrossingTransportLimitCompactsBeforeTokenization()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true,
                requireHint: false, countDivisor: 10, rejectOverAggregate: true,
                contextMaximum: LargestSupportedWindow);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.InRange(turns, 1, 3);
                Assert.True(HarnessTranscript.MeasureUtf8(request.Messages) < HarnessProviderLimits.MaxConversationContextContentBytes);
                Assert.Contains(request.Messages, message => message.Content == "Act on the requirement.");
                if (turns <= 2)
                {
                    Assert.Equal(0, metrics.CompletionCalls);
                    return Task.FromResult(turns == 1
                        ? Batch(1, FirstTransportBatch, TransportIterationBytes)
                        : Batch(FirstTransportBatch + 1, CrossingTransportBatch, TransportIterationBytes));
                }
                Assert.True(metrics.CompletionCalls > 0);
                Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                Assert.Equal(CrossingTransportBatch, results.Length);
                Assert.Equal(Enumerable.Range(FirstTransportBatch + 1, CrossingTransportBatch).Select(iteration => $"pressure-{iteration}"),
                    results.Select(message => message.ToolCallId));
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            const int total = FirstTransportBatch + CrossingTransportBatch;
            Assert.Equal(3, turns);
            Assert.Equal(1, await fixture.SuccessfulCompactionCountAsync());
            var record = await fixture.LatestCompactionMeasurementAsync();
            Assert.Equal("utf8_bytes", record.Unit);
            Assert.Equal(HarnessProviderLimits.MaxConversationContextContentBytes, record.Maximum);
            Assert.True(record.Before > HarnessProviderLimits.MaxConversationContextContentBytes);
            Assert.Equal(total, await fixture.ToolCountAsync());
            Assert.Equal(new string('x', total), await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // Ten bytes per token exceeds the 8 bytes/token at which the 8 MiB text bound
        // can bind before a 1,048,576-token window's token trigger. The byte safety net
        // must still fire, but only near its own bound and in its own unit.
        [PostgreSqlFact]
        public async Task TransportPressureCompactsEvenWhenExactTokenUsageRemainsBelowThreshold()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true,
                requireHint: false, countDivisor: 10, contextMaximum: LargestSupportedWindow);
            using var broadcaster = new AssistantDeltaBroadcaster();
            const int batch = 20;
            var byteTrigger = HarnessProviderLimits.MaxConversationContextContentBytes * 7L / 10;
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.InRange(turns, 1, 6);
                Assert.True(Metrics.Count(request.Messages) / 10 < LargestSupportedWindow * 7L / 10,
                    "This fixture must remain below the token compaction threshold.");
                Assert.True(HarnessTranscript.MeasureUtf8(request.Messages) < byteTrigger);
                Assert.Contains(request.Messages, message => message.Content == "Act on the requirement.");
                if (turns > 1)
                    Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                        && message.ToolCallId == $"pressure-{(turns - 1) * batch}");
                if (turns < 6)
                {
                    // Multi-MiB transcripts below 70% of the text bound are not compacted.
                    Assert.Equal(0, metrics.CompletionCalls);
                    return Task.FromResult(Batch((turns - 1) * batch + 1, batch, TransportIterationBytes));
                }
                Assert.True(metrics.CompletionCalls > 0);
                Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(6, turns);
            Assert.Equal(1, await fixture.SuccessfulCompactionCountAsync());
            var record = await fixture.LatestCompactionMeasurementAsync();
            Assert.Equal("utf8_bytes", record.Unit);
            Assert.Equal(HarnessProviderLimits.MaxConversationContextContentBytes, record.Maximum);
            Assert.InRange(record.Before, byteTrigger, HarnessProviderLimits.MaxConversationContextContentBytes);
            Assert.Equal(5 * batch, await fixture.ToolCountAsync());
            Assert.Equal(new string('x', 5 * batch), await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // Exact token usage of a 1,048,576-token window governs automatic maintenance,
        // even when the transcript is several times the former 1 MiB transport bound.
        [PostgreSqlFact]
        public async Task ExactTokenUsageBelowTheTriggerDoesNotCompactAMultiMebibyteTranscript()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true,
                requireHint: false, countDivisor: 4, contextMaximum: LargestSupportedWindow);
            using var broadcaster = new AssistantDeltaBroadcaster();
            const int batch = 20;
            var turns = 0;
            var largestRequest = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.InRange(turns, 1, 3);
                largestRequest = Math.Max(largestRequest, HarnessTranscript.MeasureUtf8(request.Messages));
                Assert.True(Metrics.Count(request.Messages) / 4 < LargestSupportedWindow / 2,
                    "This fixture must remain near 40-50% token usage.");
                Assert.DoesNotContain(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                return Task.FromResult(turns < 3 ? Batch((turns - 1) * batch + 1, batch, 50_000) : Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(3, turns);
            Assert.True(largestRequest > 2 * FormerTransportBound - 200_000,
                $"The admitted request held {largestRequest} UTF-8 bytes.");
            Assert.Equal(0, metrics.CompletionCalls);
            Assert.Equal(0, await fixture.SuccessfulCompactionCountAsync());
            Assert.Equal(2 * batch, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task ExactTokenTriggerCompactsAMultiMebibyteTranscriptInTokens()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true,
                requireHint: false, countDivisor: 4, contextMaximum: LargestSupportedWindow);
            using var broadcaster = new AssistantDeltaBroadcaster();
            const int batch = 20;
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.InRange(turns, 1, 4);
                Assert.Contains(request.Messages, message => message.Content == "Act on the requirement.");
                if (turns < 4)
                {
                    Assert.Equal(0, metrics.CompletionCalls);
                    return Task.FromResult(Batch((turns - 1) * batch + 1, batch, 50_000));
                }
                // The two oldest batches were summarized; the newest iteration is protected.
                Assert.True(metrics.CompletionCalls > 0);
                Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                Assert.Equal(Enumerable.Range(2 * batch + 1, batch).Select(iteration => $"pressure-{iteration}"),
                    request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult)
                        .Select(message => message.ToolCallId));
                Assert.True(Metrics.Count(request.Messages) / 4 < LargestSupportedWindow * 7L / 10 / 2);
                return Task.FromResult(Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(4, turns);
            Assert.Equal(1, await fixture.SuccessfulCompactionCountAsync());
            var record = await fixture.LatestCompactionMeasurementAsync();
            Assert.Equal("tokens", record.Unit);
            Assert.Equal(LargestSupportedWindow, record.Maximum);
            Assert.True(record.Before >= LargestSupportedWindow * 7L / 10, $"Compaction began at {record.Before} tokens.");
            Assert.True(record.After < record.Before / 2);
            Assert.Equal(3 * batch, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task RepeatedPressureCompactionAdvancesWithinRunWithoutReplayingTools()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, requireHint: false);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.Contains(request.Messages, message => message.Content == "Act on the requirement.");
                Assert.True(Metrics.Count(request.Messages) + 16 < 120_000,
                    "Every admitted request must retain response headroom.");
                if (turns >= 4)
                {
                    Assert.Contains(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                    Assert.DoesNotContain(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                        && message.ToolCallId == "pressure-1");
                    Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                        && message.ToolCallId == $"pressure-{turns - 1}");
                }
                Assert.InRange(turns, 1, 9);
                return Task.FromResult(turns <= 8 ? LargeToolIteration(turns) : Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(9, turns);
            Assert.True(await fixture.SuccessfulCompactionCountAsync() >= 2);
            Assert.True(await fixture.LatestCompactionHasArchiveAndRecentAsync());
            Assert.Equal("provider_turn", await fixture.LatestCompactionCutoffKindAsync());
            Assert.Equal(8, await fixture.ToolCountAsync());
            Assert.Equal("xxxxxxxx", await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        [PostgreSqlFact]
        public async Task NativeUsageWithoutCurrentOccupancyAndCapacityDoesNotCheckpoint()
        {
            await using var fixture = await Fixture.CreateAsync(native: true, noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var executor = new Executor(fixture.Claim.ProviderType, async request =>
            {
                request.UsageUpdatedCallback!(new HarnessTurnUsage(500_000, 10, null));
                var cumulative = await request.OrderedToolCallback!(new(
                    new("native-cumulative", ContextTools.StatusName, "{}"), []), CancellationToken.None);
                Assert.False(cumulative.ContextCheckpointRequested);
                request.UsageUpdatedCallback!(new HarnessTurnUsage(null, null, null, ContextTokens: 90_000));
                var missingCapacity = await request.OrderedToolCallback!(new(
                    new("native-missing-capacity", ContextTools.StatusName, "{}"), []), CancellationToken.None);
                Assert.False(missingCapacity.ContextCheckpointRequested);
                return Done(native: true);
            });

            await fixture.ExecuteAsync(executor, null, fixture.Maintenance(metrics, broadcaster), native: true);

            Assert.Equal(0, fixture.SummaryMetrics!.CompletionCalls);
            Assert.Equal(2, await fixture.ToolCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // A native turn that reported billed usage and then failed still records that
        // usage once; occupancy-only reports are not billed.
        [PostgreSqlFact]
        public async Task FailedNativeTurnRecordsTheBilledUsageItReported()
        {
            await using var fixture = await Fixture.CreateAsync(native: true, noPriorHistory: true);
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                request.UsageUpdatedCallback!(new HarnessTurnUsage(1200, 34, 500, 7));
                throw new ProviderUnavailableException("Native turn failed after consuming tokens.");
            });

            await Assert.ThrowsAnyAsync<Exception>(() => fixture.ExecuteAsync(executor, null, native: true));

            Assert.Equal(1200L, await fixture.RunUsageAsync("prompt_tokens"));
            Assert.Equal(34L, await fixture.RunUsageAsync("completion_tokens"));
            Assert.Equal(500L, await fixture.RunUsageAsync("cached_prompt_tokens"));
        }

        [PostgreSqlFact]
        public async Task BelowPressureIterationsReuseAdmissionCountsWithoutSummarization()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var initialCounts = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                if (turns == 1) initialCounts = metrics.CountCalls;
                Assert.Equal(initialCounts + turns - 1, metrics.CountCalls);
                Assert.Equal(0, metrics.CompletionCalls);
                return Task.FromResult(turns < 4
                    ? Tools(new HarnessToolCall($"below-pressure-{turns}", ContextTools.StatusName, "{}"))
                    : Done());
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster));

            Assert.Equal(4, turns);
            Assert.Equal(initialCounts + 3, metrics.CountCalls);
            Assert.Equal(0, metrics.CompletionCalls);
        }

        [PostgreSqlFact]
        public async Task FailedPressureSummaryRetainsSourceAndRejectsOverCapacityRequest()
        {
            await using var fixture = await Fixture.CreateAsync(noPriorHistory: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true,
                requireHint: false, failSummary: true);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                turns++;
                Assert.InRange(turns, 1, 4);
                if (turns > 1)
                    Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                        && message.ToolCallId == "pressure-1");
                Assert.DoesNotContain(request.Messages, message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);
                return Task.FromResult(LargeToolIteration(turns));
            });

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ExecuteAsync(
                executor, metrics, fixture.Maintenance(metrics, broadcaster)));

            Assert.Contains("context", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(4, turns);
            Assert.InRange(metrics.CompletionCalls, 1, 2);
            Assert.Equal(4, await fixture.ToolCountAsync());
            Assert.Equal("xxxx", await File.ReadAllTextAsync(Path.Combine(
                fixture.Workspaces.EnsureAgentWorkspace(fixture.User.Id, fixture.AgentId), "pressure-effects")));
        }
    }
}
