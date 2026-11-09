using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The subagent, goal-pending and memory-index workers wait for wake signals, with a long idle fallback poll. Each test
// here sets that fallback to an hour, so the work it creates is picked up only through the signal (or the active
// cadence) under test: on the code before the signals, where nothing signals, each one times out.
internal static class WorkerWake
{
    internal static readonly TimeSpan NeverPoll = TimeSpan.FromHours(1);
    // Well above the 2 s active cadence and spacing, far below the fallback.
    internal static readonly TimeSpan Prompt = TimeSpan.FromSeconds(12);
    // Long enough for a started worker to finish its first pass and go idle.
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(1500);

    internal static async Task UntilAsync(Func<Task<bool>> condition, string what, CancellationToken token,
        Func<Task<string>>? diagnose = null)
    {
        var deadline = DateTime.UtcNow + Prompt;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Not picked up within {Prompt.TotalSeconds} s: {what}. {(diagnose is null ? "" : await diagnose())}");
            await Task.Delay(50, token);
        }
    }

    /// <summary>A private schema for a test that runs a worker visiting every account.</summary>
    internal sealed class Schema(string name, string connectionString) : IAsyncDisposable
    {
        internal string ConnectionString => connectionString;

        internal static async Task<Schema> CreateAsync(string prefix)
        {
            var name = prefix + "_" + Guid.NewGuid().ToString("N");
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var create = new NpgsqlCommand($"CREATE SCHEMA {name}", connection))
                await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            return new(name, new NpgsqlConnectionStringBuilder(InstanceScope.ConnectionString!) { SearchPath = name }.ConnectionString);
        }

        public async ValueTask DisposeAsync()
        {
            await using (var pool = new NpgsqlConnection(connectionString)) NpgsqlConnection.ClearPool(pool);
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {name} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}

public sealed partial class SubagentStoreTests
{
    private static SubagentWorker StartableWorker(Fixture f, SubagentWakeSignal wake)
    {
        var database = new DatabaseInitializationReadiness(); database.MarkReady();
        var runtime = new ServerRecoveryReadiness(); runtime.MarkRunsRecovered(); runtime.MarkJobsRecovered();
        return new(f.Store, database, runtime, NullLogger<SubagentWorker>.Instance, wake) { IdleFallback = WorkerWake.NeverPoll };
    }

    // With nothing outstanding the worker is idle; a new delegation is the only in-process producer of an outstanding
    // child, so it signals, and the worker then keeps its active cadence until the child (here cancelled before it
    // started, with no signal of its own) is settled and reported.
    [PostgreSqlFact]
    public async Task ANewDelegationWakesTheIdleWorkerSoItsUnsignalledCancellationIsReported()
    {
        await using var schema = await WorkerWake.Schema.CreateAsync("subagent_wake");
        using var wake = new SubagentWakeSignal();
        await WithStore(async f =>
        {
            using var worker = StartableWorker(f, wake);
            await worker.StartAsync(f.Token);
            try
            {
                await Task.Delay(WorkerWake.Settle, f.Token);
                var child = await f.Create();
                await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
                await WorkerWake.UntilAsync(async () => await f.WakeCount(child.Id) == 1, "the cancelled child's report", f.Token);
                Assert.NotNull(await f.Scalar("SELECT settled_at FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }, schema.ConnectionString, wake);
    }

    // A job notice enqueued from a snapshot taken while the child ran, committed after the child was reported, stays in
    // the child's conversation; only the route moves it, and its producer signals once committed.
    [PostgreSqlFact]
    public async Task AChildJobNoticeCommittedAfterTheReportWakesTheIdleWorkerToRouteIt()
    {
        await using var schema = await WorkerWake.Schema.CreateAsync("subagent_notice");
        using var wake = new SubagentWakeSignal();
        await WithStore(async f =>
        {
            var child = await f.Create();
            var job = Guid.NewGuid();
            await f.Execute("""
                UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child;
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,command,status,exit_code,requested_at,started_at,completed_at)
                VALUES(@job,@owner,@agent,@child_conversation,@child,1,1,'detached-job','command','succeeded',0,
                    clock_timestamp(),clock_timestamp(),clock_timestamp());
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,
                    command,steer_on_complete,status,started_at,completed_at,error)
                VALUES(@job,@owner,@agent,@child_conversation,@child,@job,'command',true,'cancelled',
                    clock_timestamp(),clock_timestamp(),'Cancellation requested');
                """, ("child", child.Id), ("child_conversation", child.Conversation), ("job", job));
            using var conversationWake = new ConversationWakeSignal();
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"),
                conversationWake, subagentWake: wake);
            await using var connection = await f.Open();
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, f.Token);
            await using (var snapshot = new NpgsqlCommand("SELECT 1", connection, transaction))
                await snapshot.ExecuteScalarAsync(f.Token);
            await f.Finish(child, "succeeded", "Done.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(1L, await f.WakeCount(child.Id));
            using var worker = StartableWorker(f, wake);
            await worker.StartAsync(f.Token);
            try
            {
                await Task.Delay(WorkerWake.Settle, f.Token);
                Assert.True(await wakes.EnqueueExecCompletionAsync(connection, transaction, job, f.Parent.OwnerUserId,
                    child.Conversation, "command", "cancelled", DateTime.UtcNow, null, "Cancellation requested", 0, 0, f.Token));
                await transaction.CommitAsync(f.Token);
                wakes.ChildJobNoticeCommitted();
                await WorkerWake.UntilAsync(async () => await f.Scalar(
                    "SELECT conversation_id FROM conversation_wakes WHERE kind='exec_job' AND source_id=@job", ("job", job)) is Guid routed
                    && routed == f.Parent.ConversationId, "the routed job notice", f.Token);
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }, schema.ConnectionString, wake);
    }
}

public sealed partial class GoalLedgerDynamicWorkerTests
{
    private static MutableRuntimeSettingsAccessor ActiveMode() =>
        new() { Value = new(4096, 900, 3600, 3, 4096, 8192, 0, GoalLedgerMode: "active") };

    private static async Task<object?> ScalarAsync(string connectionString, string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(token);
    }

    private static async Task<string> DiagnoseAsync(Fixture fixture, CancellationToken token) =>
        $"Attempts: {await fixture.AttemptDiagnosticsAsync(token)}; ledgers: " + await ScalarAsync(fixture.ConnectionString,
            "SELECT string_agg(dirty_generation||'/'||observed_generation||'/'||failed_generation, ', ') FROM goal_ledgers", token);

    private const string HoldPendingEvidenceSql = "UPDATE goal_ledgers SET failed_generation=dirty_generation WHERE dirty_generation>observed_generation";

    // Durable conversation changes reach the worker through the broadcaster's notice (DurableConversationChangeSignals).
    [PostgreSqlFact]
    public async Task AConversationChangeNoticeWakesTheIdleWorker()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var worker = fixture.CreateWorker(ActiveMode(), TimeProvider.System, idleFallback: WorkerWake.NeverPoll);
        var token = TestContext.Current.CancellationToken;
        await worker.StartAsync(token);
        try
        {
            await WorkerWake.UntilAsync(async () => fixture.Plugin.Calls == 1 && await fixture.PendingAsync(token) is null, "the initial evidence", token);
            await Task.Delay(WorkerWake.Settle, token);
            var conversation = (Guid)(await ScalarAsync(fixture.ConnectionString, """
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,'user','Also add the tests.' FROM messages LIMIT 1
                RETURNING conversation_id;
                """, token))!;
            fixture.Broadcaster.NotifyDurableStateChanged(fixture.Owner, conversation);
            await WorkerWake.UntilAsync(() => Task.FromResult(fixture.Plugin.Calls == 2), "the new message's evidence", token, () => DiagnoseAsync(fixture, token));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    // A global provider change re-arms each owner's held evidence through ProviderMaintenanceWorker, which signals.
    [PostgreSqlFact]
    public async Task AGlobalProviderRetryWakesTheIdleWorkerForReArmedEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        await ScalarAsync(fixture.ConnectionString, HoldPendingEvidenceSql, token);
        using var worker = fixture.CreateWorker(ActiveMode(), TimeProvider.System, idleFallback: WorkerWake.NeverPoll);
        await worker.StartAsync(token);
        try
        {
            await Task.Delay(WorkerWake.Settle, token);
            Assert.Equal(0, fixture.Plugin.Calls);
            await ScalarAsync(fixture.ConnectionString, "INSERT INTO provider_maintenance_requests(provider_id) VALUES(NULL) ON CONFLICT DO NOTHING", token);
            using var broadcaster = new AssistantDeltaBroadcaster();
            await new ProviderMaintenanceWorker(fixture.Configuration,
                new ProviderRetirementProcessor(fixture.Configuration, broadcaster, NullLogger<ProviderRetirementProcessor>.Instance),
                new DatabaseInitializationReadiness(), NullLogger<ProviderMaintenanceWorker>.Instance, fixture.Wake).RetryGoalsAsync(token);
            await WorkerWake.UntilAsync(() => Task.FromResult(fixture.Plugin.Calls == 1), "the re-armed evidence", token, () => DiagnoseAsync(fixture, token));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    // A goal runtime-setting edit (the Settings store, the serving role in the instance context) re-arms held evidence
    // the same way: row-level security hides every ledger from its trigger, so the edit records the maintenance request,
    // whose owner-scoped retry then signals. Before, the trigger's own UPDATE matched no row and nothing woke.
    [PostgreSqlFact]
    public async Task ARuntimeGoalSettingEditReArmsHeldEvidenceThroughProviderMaintenanceAndWakesTheIdleWorker()
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        // Settles the request the fixture's default-provider change left, which would re-arm the evidence by itself.
        await PostgresTestSupport.RunProviderMaintenanceAsync(fixture.Configuration, token);
        await ScalarAsync(fixture.ConnectionString, HoldPendingEvidenceSql, token);
        using var worker = fixture.CreateWorker(ActiveMode(), TimeProvider.System, idleFallback: WorkerWake.NeverPoll);
        await worker.StartAsync(token);
        try
        {
            await Task.Delay(WorkerWake.Settle, token);
            Assert.Equal(0, fixture.Plugin.Calls);
            Assert.Equal(0L, await ScalarAsync(fixture.ConnectionString, "SELECT count(*) FROM provider_maintenance_requests", token));
            var settings = new RuntimeSettingsStore(fixture.Configuration);
            var current = await settings.GetAsync(token);
            Assert.NotNull(await PersistentGoalStorePostgreSqlTests.Save(settings,
                current with { GoalLedgerMaxTokens = current.GoalLedgerMaxTokens - 1 }, token));
            using var broadcaster = new AssistantDeltaBroadcaster();
            await new ProviderMaintenanceWorker(fixture.Configuration,
                new ProviderRetirementProcessor(fixture.Configuration, broadcaster, NullLogger<ProviderRetirementProcessor>.Instance),
                new DatabaseInitializationReadiness(), NullLogger<ProviderMaintenanceWorker>.Instance, fixture.Wake).RetryGoalsAsync(token);
            await WorkerWake.UntilAsync(() => Task.FromResult(fixture.Plugin.Calls == 1), "the re-armed evidence", token, () => DiagnoseAsync(fixture, token));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    // Evidence the provider-load gate deferred sits before its owner's rotation cursor. The pass after the recheck
    // delay scans past the cursor and finds nothing, so it rescans at the active interval, not the idle fallback.
    [PostgreSqlFact]
    public async Task EvidenceDeferredByProviderLoadIsRescannedAtTheActiveIntervalAfterTheRecheck()
    {
        await using var fixture = await Fixture.CreateAsync(ProviderTypes.TensorFold);
        var snapshot = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":0,"requests_waiting":1}}""";
        var clock = new TensorFoldServerStatsTests.ManualClock();
        var stats = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(snapshot));
        var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(stats,
            NullLogger<TensorFoldServerStatsReader>.Instance, clock), NullLogger<BackgroundProviderLoadGate>.Instance, clock);
        var time = new GoalLedgerRefreshSessionTests.ManualTimeProvider();
        using var worker = fixture.CreateWorker(ActiveMode(), time, gate, WorkerWake.NeverPoll);
        var token = TestContext.Current.CancellationToken;
        await worker.StartAsync(token);
        try
        {
            await WaitUntil(() => Task.FromResult(time.Due == BackgroundProviderLoadGate.RecheckDelay), token);
            Assert.Equal(0, fixture.Plugin.Calls);
            snapshot = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":0,"requests_waiting":0}}""";
            clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
            time.Advance(BackgroundProviderLoadGate.RecheckDelay);
            await WaitUntil(() => Task.FromResult(time.Due is not null && time.Due > BackgroundProviderLoadGate.RecheckDelay), token);
            Assert.Equal(BackgroundProviderLoadGate.RecheckDelay + GoalLedgerPendingWorker.ActiveInterval, time.Due);
            time.Advance(GoalLedgerPendingWorker.ActiveInterval);
            await WaitUntil(() => Task.FromResult(fixture.Plugin.Calls == 1), token);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    // Evidence waiting only for its conversation's run keeps the active cadence: the run's end, here a bare update with
    // no signal (as from a trigger), is picked up within it.
    [PostgreSqlFact]
    public async Task EvidenceBlockedByAnActiveRunIsObservedAfterAnUnsignalledRunEnd()
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                SELECT @run,m.owner_user_id,m.conversation_id,'queued',p.id,p.name,p.type,p.base_url,p.model,p.request_timeout_seconds,'{}'::jsonb
                FROM (SELECT owner_user_id,conversation_id FROM messages LIMIT 1) m
                JOIN providers p ON p.id=@provider;
                """, connection);
            insert.Parameters.AddWithValue("run", run);
            insert.Parameters.AddWithValue("provider", fixture.ProviderId);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(token));
        }
        Assert.Null(await fixture.PendingAsync(token));
        using var worker = fixture.CreateWorker(ActiveMode(), TimeProvider.System, idleFallback: WorkerWake.NeverPoll);
        await worker.StartAsync(token);
        try
        {
            await Task.Delay(WorkerWake.Settle, token);
            Assert.Equal(0, fixture.Plugin.Calls);
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(token);
                await using var end = new NpgsqlCommand("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run", connection);
                end.Parameters.AddWithValue("run", run);
                await end.ExecuteNonQueryAsync(token);
            }
            await WorkerWake.UntilAsync(() => Task.FromResult(fixture.Plugin.Calls == 1), "the unblocked evidence", token, () => DiagnoseAsync(fixture, token));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}

[Collection(InstanceScope.Name)]
public sealed class MemoryIndexWorkerWakeTests
{
    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new HttpRequestException("No embedding provider is reachable in this test.");
    }

    private static async Task WithWorkerAsync(Func<Guid, AssistantDeltaBroadcaster, Func<string, Task<object?>>, Task> test)
    {
        await using var schema = await WorkerWake.Schema.CreateAsync("index_wake");
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, "index-wake", "Index wake");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        var http = new NoHttp();
        var adapters = new ProviderAdapterCatalog([new LlamaCppProviderAdapter(new OpenAiCompatibleContextService(http),
            new ProviderStatusProbe(http), new OpenAiChatTransport(http), new OpenAiEmbeddingTransport(http), new LlamaCppRerankTransport(http))]);
        var store = new MemoryStore(configuration, new ProviderRegistryStore(configuration), adapters);
        var guard = new EmbeddingSpaceGuard(schema.ConnectionString, adapters, NullLogger<EmbeddingSpaceGuard>.Instance, TimeProvider.System);
        var readiness = new DatabaseInitializationReadiness(); readiness.MarkReady();
        using var goals = new GoalLedgerWakeSignal();
        using var wake = new MemoryIndexWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster(new DurableConversationChangeSignals(goals, wake));
        using var worker = new MemoryIndexWorker(store, guard, readiness, NullLogger<MemoryIndexWorker>.Instance, wake)
        {
            IdleFallback = WorkerWake.NeverPoll
        };
        var conversation = Guid.Empty;
        async Task<object?> Scalar(string sql)
        {
            await using var connection = new NpgsqlConnection(schema.ConnectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", owner.Id);
            command.Parameters.AddWithValue("conversation", conversation);
            return await command.ExecuteScalarAsync(token);
        }
        conversation = (Guid)(await Scalar("""
            WITH agent AS (INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(gen_random_uuid(),@owner,'Index','') RETURNING id)
            INSERT INTO conversations(id,owner_user_id,agent_id,title) SELECT gen_random_uuid(),@owner,id,'Index' FROM agent RETURNING id;
            """))!;
        await worker.StartAsync(token);
        try
        {
            await Task.Delay(WorkerWake.Settle, token);
            await test(conversation, broadcaster, Scalar);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private const string InsertMessageSql = """
        INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
        VALUES(gen_random_uuid(),@owner,@conversation,'user','Remember the deployment window.') RETURNING id;
        """;

    private static string AttemptedSql(Guid message) => $"""
        SELECT NOT EXISTS(SELECT 1 FROM memory_index_jobs WHERE source_message_id='{message}'
            AND attempts=0 AND quarantined_at IS NULL)
        """;

    // A message and its trigger-written index job are announced by the conversation's change notice.
    [PostgreSqlFact]
    public Task AConversationChangeNoticeWakesTheIdleWorkerForTheNewMessagesJob() =>
        WithWorkerAsync(async (conversation, broadcaster, scalar) =>
        {
            var token = TestContext.Current.CancellationToken;
            var message = (Guid)(await scalar(InsertMessageSql))!;
            broadcaster.NotifyDurableStateChanged(Guid.Empty, conversation);
            await WorkerWake.UntilAsync(async () => await scalar(AttemptedSql(message)) is true, "the new message's index job", token);
        });

    // A job in retry backoff is claimed when it becomes available, not at the idle fallback.
    [PostgreSqlFact]
    public Task AJobInRetryBackoffIsClaimedWhenDueWithoutASignal() =>
        WithWorkerAsync(async (conversation, broadcaster, scalar) =>
        {
            var token = TestContext.Current.CancellationToken;
            var message = (Guid)(await scalar(InsertMessageSql))!;
            await scalar($"UPDATE memory_index_jobs SET available_at=clock_timestamp()+interval '3 seconds' WHERE source_message_id='{message}'");
            // One signalled pass finds the job not yet due and learns when it will be.
            broadcaster.NotifyDurableStateChanged(Guid.Empty, conversation);
            await Task.Delay(TimeSpan.FromSeconds(2.5), token);
            Assert.Equal(false, await scalar(AttemptedSql(message)));
            await WorkerWake.UntilAsync(async () => await scalar(AttemptedSql(message)) is true, "the due job", token);
        });
}

[Collection(InstanceScope.Name)]
public sealed class WorkerWakeEndpointTests
{
    // The server's broadcaster raises both workers' signals on a conversation's durable change: here a run-less message.
    [PostgreSqlFact]
    public async Task ARunLessMessageSignalsTheGoalAndIndexWorkers()
    {
        var cs = InstanceScope.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"wake-message-{Guid.NewGuid():N}", "Wake message"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var goals = factory.Services.GetRequiredService<GoalLedgerWakeSignal>();
            var index = factory.Services.GetRequiredService<MemoryIndexWakeSignal>();
            await goals.WaitAsync(TimeSpan.Zero, token);
            await index.WaitAsync(TimeSpan.Zero, token);
            using var message = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                new { content = "Note this for later." }, token);
            message.EnsureSuccessStatusCode();
            Assert.True(await goals.WaitAsync(TimeSpan.Zero, token));
            Assert.True(await index.WaitAsync(TimeSpan.Zero, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
