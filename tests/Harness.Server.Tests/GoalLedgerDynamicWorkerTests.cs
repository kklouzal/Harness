using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class GoalLedgerDynamicWorkerTests
{
    [PostgreSqlFact]
    public async Task DisabledWorkerRemainsAliveAndObservesExistingEvidenceAfterEnabling()
    {
        await using var fixture = await Fixture.CreateAsync();
        var runtime = new MutableRuntimeSettingsAccessor
        {
            Value = new(4096, 900, 3600, 3, 4096, 8192, 0, GoalLedgerMode: "disabled")
        };
        var time = new GoalLedgerRefreshSessionTests.ManualTimeProvider();
        using var worker = fixture.CreateWorker(runtime, time);
        var token = TestContext.Current.CancellationToken;
        await worker.StartAsync(token);
        try
        {
            await WaitUntil(() => Task.FromResult(time.Due is not null), token);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.NotNull(await fixture.PendingAsync(token));
            Assert.Equal(0, fixture.Plugin.Calls);
            runtime.Value = runtime.Value with { GoalLedgerMode = "active" };
            time.Advance(TimeSpan.FromSeconds(2));
            await WaitUntil(async () => await fixture.PendingAsync(token) is null, token);
            Assert.False(worker.ExecuteTask.IsCompleted);
            Assert.True(fixture.Plugin.Calls == 1, await fixture.AttemptDiagnosticsAsync(token));
            Assert.Equal(1L, await fixture.SucceededAsync(token));
        }
        finally { await worker.StopAsync(token); }
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    [PostgreSqlFact]
    public async Task DisablingBetweenWorkerPreflightAndObservationDoesNotHoldPendingEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var runtime = new DisableAtAdmissionAccessor();
        using var worker = fixture.CreateWorker(runtime, TimeProvider.System);
        var token = TestContext.Current.CancellationToken;
        var original = Assert.IsType<GoalLedgerPendingWork>(await fixture.PendingAsync(token));
        Assert.True(await worker.ProcessOneAsync(token));
        Assert.Equal(0, fixture.Plugin.Calls);
        Assert.Equal(original, await fixture.PendingAsync(token));
        runtime.Reenable();
        // Fair cursor rotation wraps before revisiting the same scope.
        Assert.False(await worker.ProcessOneAsync(token));
        Assert.True(await worker.ProcessOneAsync(token));
        Assert.True(fixture.Plugin.Calls == 1, await fixture.AttemptDiagnosticsAsync(token));
        Assert.Null(await fixture.PendingAsync(token));
        Assert.Equal(1L, await fixture.SucceededAsync(token));
    }

    // Idle-conversation observation is discretionary: while TensorFold reports load
    // its evidence stays pending, with no provider call and no held attempt.
    [PostgreSqlFact]
    public async Task TensorFoldLoadKeepsIdleEvidencePendingUntilTheProviderIsIdle()
    {
        await using var fixture = await Fixture.CreateAsync(ProviderTypes.TensorFold);
        var snapshot = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":0,"requests_waiting":1}}""";
        var clock = new TensorFoldServerStatsTests.ManualClock();
        var stats = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(snapshot));
        var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(stats,
            NullLogger<TensorFoldServerStatsReader>.Instance, clock), NullLogger<BackgroundProviderLoadGate>.Instance, clock);
        var runtime = new MutableRuntimeSettingsAccessor
        {
            Value = new(4096, 900, 3600, 3, 4096, 8192, 0, GoalLedgerMode: "active")
        };
        using var worker = fixture.CreateWorker(runtime, TimeProvider.System, gate);
        var token = TestContext.Current.CancellationToken;
        var original = Assert.IsType<GoalLedgerPendingWork>(await fixture.PendingAsync(token));

        Assert.False(await worker.ProcessOneAsync(token));
        Assert.Equal(0, fixture.Plugin.Calls);
        Assert.Equal(original, await fixture.PendingAsync(token));
        Assert.Equal("No attempts", await fixture.AttemptDiagnosticsAsync(token));

        snapshot = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":0,"requests_waiting":0}}""";
        clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
        // Fair cursor rotation wraps before revisiting the same scope.
        Assert.False(await worker.ProcessOneAsync(token));
        Assert.True(await worker.ProcessOneAsync(token));
        Assert.True(fixture.Plugin.Calls == 1, await fixture.AttemptDiagnosticsAsync(token));
        Assert.Null(await fixture.PendingAsync(token));
        Assert.Equal(2, stats.Paths.Count);
    }

    private static async Task WaitUntil(Func<Task<bool>> condition, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (!await condition()) await Task.Delay(10, deadline.Token);
    }

    private sealed class DisableAtAdmissionAccessor : IRuntimeSettingsAccessor
    {
        private int reads;
        private bool reenabled;
        internal void Reenable() => reenabled = true;
        public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new RuntimeSettings(4096, 900, 3600, 3, 4096, 8192, 0,
                GoalLedgerMode: reenabled || ++reads == 1 ? "active" : "disabled"));
        }
    }

    private sealed class Fixture(string schema, string connectionString, IConfiguration configuration,
        ProviderConfig provider, Guid owner) : IAsyncDisposable
    {
        internal readonly CompletionPlugin Plugin = new(provider.Type);
        internal readonly GoalLedgerWakeSignal Wake = new();
        internal readonly MemoryIndexWakeSignal IndexWake = new();
        private AssistantDeltaBroadcaster? broadcaster;
        // Raises Wake and IndexWake, as the server's broadcaster does.
        internal AssistantDeltaBroadcaster Broadcaster => broadcaster ??= new(new DurableConversationChangeSignals(Wake, IndexWake));
        internal IConfiguration Configuration => configuration;
        internal string ConnectionString => connectionString;
        internal Guid Owner => owner;
        internal Guid ProviderId => provider.Id;
        internal static async Task<Fixture> CreateAsync(string? providerType = null)
        {
            var schema = "goal_dynamic_" + Guid.NewGuid().ToString("N");
            var cs = new NpgsqlConnectionStringBuilder(InstanceScope.ConnectionString!) { SearchPath = schema }.ConnectionString;
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection))
                await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            var configuration = PostgresTestSupport.Configuration(cs, "dynamic-worker", "Dynamic worker");
            try
            {
                var owner = await TestDatabase.InitializeAsync(configuration);
                var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                    .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken));
                if (providerType is not null) provider = provider with { Type = providerType };
                await using var isolated = new NpgsqlConnection(cs);
                await isolated.OpenAsync(TestContext.Current.CancellationToken);
                await using var insert = new NpgsqlCommand("""
                    UPDATE providers SET type=@type WHERE id=@provider;
                    UPDATE provider_defaults SET default_goal_ledger_provider_id=@provider WHERE owner_user_id IS NULL;
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Dynamic worker','Keep goals.');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Existing pending work');
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,'user','Implement the requested feature.');
                    """, isolated);
                insert.Parameters.AddWithValue("provider", provider.Id);
                insert.Parameters.AddWithValue("type", provider.Type);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("agent", Guid.NewGuid());
                insert.Parameters.AddWithValue("conversation", Guid.NewGuid());
                await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                return new(schema, cs, configuration, provider, owner.Id);
            }
            catch
            {
                await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
                throw;
            }
        }
        internal GoalLedgerPendingWorker CreateWorker(IRuntimeSettingsAccessor runtime, TimeProvider time,
            BackgroundProviderLoadGate? gate = null, TimeSpan? idleFallback = null)
        {
            var database = new DatabaseInitializationReadiness(); database.MarkReady();
            var readiness = new ServerRecoveryReadiness(); readiness.MarkRunsRecovered(); readiness.MarkJobsRecovered();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Disabled, new HashSet<Guid>(), new HashSet<Guid>()),
                new(configuration), new Registry(provider), new([Plugin]), Broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, runtime);
            var worker = new GoalLedgerPendingWorker(configuration, database, readiness, observer, time,
                NullLogger<GoalLedgerPendingWorker>.Instance, new Registry(provider), gate, wake: Wake);
            if (idleFallback is { } fallback) worker.IdleFallback = fallback;
            return worker;
        }
        internal async Task<GoalLedgerPendingWork?> PendingAsync(CancellationToken token) =>
            (await GoalLedgerPendingWorker.ReadPendingAsync(connectionString, owner, Guid.Empty, token)).Work;
        internal async Task<string> AttemptDiagnosticsAsync(CancellationToken token)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT coalesce(string_agg(status || ': ' || coalesce(error,''), '; '),'No attempts') FROM conversation_goal_ledger_updates", connection);
            return (string)(await command.ExecuteScalarAsync(token))!;
        }
        internal async Task<long> SucceededAsync(CancellationToken token)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM conversation_goal_ledger_updates WHERE status='succeeded'", connection);
            return (long)(await command.ExecuteScalarAsync(token))!;
        }
        public async ValueTask DisposeAsync()
        {
            broadcaster?.Dispose();
            Wake.Dispose();
            IndexWake.Dispose();
            await using var pool = new NpgsqlConnection(connectionString);
            NpgsqlConnection.ClearPool(pool);
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class Registry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultGoalLedgerAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
    }

    private sealed class CompletionPlugin(string type) : IProviderPlugin, IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability, IProviderFunctionSubmissionCapability
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Worker fixture",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.FunctionSubmission, []);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 8192), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => GetMetadataAsync(provider, cancellationToken);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken)
        {
            Assert.Empty(tools);
            return Task.FromResult(100);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false,
                Function: PersistentGoalLedgerContract.SubmissionFunction), options);
            return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken) => throw new InvalidOperationException("Expected private function submission.");
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false,
                Function: PersistentGoalLedgerContract.SubmissionFunction), options with { Attribution = null });
            Assert.Equal(ProviderCallPurpose.GoalLedger, options.Attribution?.Purpose);
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HarnessTextCompletion(GoalLedgerTestDelta.FromPrompt(messages[1].Content!,
                "Implement the requested feature", "Finish the work"), HarnessFinishReason.Completed, new(100, 30, 130)));
        }
    }
}
