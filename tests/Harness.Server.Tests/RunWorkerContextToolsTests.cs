using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RunWorkerContextToolsTests
{
    [PostgreSqlFact]
    public Task DeferredSuccessfulCompactionReloadsTheCommittedSummaryAndKeepsTheActiveToolExchange() =>
        VerifySuccessfulCompactionAsync(native: false);

    [PostgreSqlFact]
    public Task NativeSuccessfulCompactionReloadsTheCommittedSummaryAndKeepsTheActiveToolExchange() =>
        VerifySuccessfulCompactionAsync(native: true);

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
            Assert.DoesNotContain(request.Messages, message => message.Content?.Contains("OLD_SOURCE_MARKER", StringComparison.Ordinal) == true);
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
            Assert.Contains("not refreshed during tool exchanges", notice);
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
            fixture.Workspaces.EnsureAgentWorkspace(fixture.AgentId), "checkpoint-count")));
        Assert.Equal(("succeeded", "no_eligible_history"), await fixture.ToolStateAsync("compact"));
        Assert.Equal(2, await fixture.ToolCountAsync());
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
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("model_capacity_tokens").ValueKind);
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
    public async Task IsolatedNativeRunDeclinesCompactionWithoutCheckpointOrHistoryLeak()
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
            Assert.Contains("no_eligible_history", response.Content);
            Assert.Equal(("succeeded", "no_eligible_history"), await fixture.ToolStateAsync("isolated-compact"));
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

    private sealed class Metrics(string type, bool compactable = false, bool increasingCounts = false)
        : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability,
          IProviderRuntimeSystemMessageCapability
    {
        internal int CountCalls { get; private set; }
        internal int CompletionCalls { get; private set; }
        internal const string Summary = "Prior requirement preserved by the controlled summary.";
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Context test metrics",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion, []);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, compactable ? 120_000 : 10_000), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetMetadataAsync(provider, cancellationToken);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken)
        {
            HarnessTranscript.Validate(messages);
            CountCalls++;
            // Every group's marginal size is zero, deliberately leaving no safe
            // prefix beyond the protected suffix. No summarizer can be invoked.
            return Task.FromResult(compactable ? Count(messages) : increasingCounts ? CountCalls * 100 : 100);
        }
        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => compactable
                ? Task.FromResult(Count(messages))
                : throw new InvalidOperationException("Unexpected summarizer admission.");
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken)
        {
            Assert.True(compactable, "A no-eligible-history fixture must not call a summarizer.");
            CompletionCalls++;
            Assert.Contains("Preserve the prior requirement.", messages.Last().Content);
            return Task.FromResult(new HarnessTextCompletion(Summary, HarnessFinishReason.Completed,
                new HarnessTextUsage(Count(messages), 8, Count(messages) + 8)));
        }
        private static int Count(IReadOnlyList<HarnessMessage> messages) =>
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

        internal static async Task<Fixture> CreateAsync(bool native = false, bool isolated = false, bool largeHistory = false)
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(connectionString,
                $"context-tools-{Guid.NewGuid():N}", "Context tools owner");
            var user = await DatabaseInitializer.InitializeAsync(configuration);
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
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run, @owner, @conversation, 'queued');
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'user', 'Prior requirement.', '2026-01-01T00:00:00Z');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Act on the requirement.', '2026-01-02T00:00:00Z');
                    """, connection);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("owner", user.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                await seed.ExecuteNonQueryAsync();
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
                if (isolated) claim = claim with { Isolated = true };
                var root = Directory.CreateTempSubdirectory("harness-context-tools-").FullName;
                return new()
                {
                    Configuration = configuration,
                    ConnectionString = connectionString,
                    User = user,
                    AgentId = agent,
                    Claim = claim,
                    WorkspaceRoot = root,
                    Workspaces = new(root),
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
            bool compactable = false)
        {
            var policy = new CompactionPolicySettings();
            var registry = new ProviderRegistryStore(Configuration);
            SummaryMetrics = metrics.Descriptor.Type == DefaultProviderType ? metrics : new Metrics(DefaultProviderType, compactable);
            var adapters = new ProviderAdapterCatalog(ReferenceEquals(SummaryMetrics, metrics) ? [metrics] : [metrics, SummaryMetrics]);
            var summary = new ProviderCompactionService(policy, registry, new CurrentIdentity(User), adapters);
            return new(Configuration, policy, new StaticRuntimeSettingsAccessor(16), adapters, summary,
                broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
        }

        internal Task ExecuteAsync(Executor executor, Metrics? metrics,
            ConversationCompactionMaintenance? maintenance = null, bool native = false,
            bool withRuntimeStatus = false) =>
            RunWorker.ExecuteClaimedRunAsync(ConnectionString, Workspaces, Claim, executor, metrics,
                native ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                    : ProviderCapabilities.DeferredToolExecution,
                cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                providerNativeContinuation: native ? new NativeScope() : null,
                conversationCompactionMaintenance: maintenance,
                runtimeContextStatusService: withRuntimeStatus ? new RuntimeContextStatusService() : null,
                providerRuntimeSystemMessage: withRuntimeStatus ? metrics : null,
                contextStatusService: new(new()));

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

        internal async Task<int> ToolCountAsync() => Convert.ToInt32(await ScalarAsync(
            "SELECT count(*) FROM tool_executions WHERE run_id=@run"));
        internal async Task<string> RunStatusAsync() => (string)(await ScalarAsync(
            "SELECT status FROM runs WHERE id=@run"))!;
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
}
