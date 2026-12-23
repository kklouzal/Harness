using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The subagent and memory-index workers wait for wake signals, with a long idle fallback poll. Each test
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
}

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
        using var wake = new MemoryIndexWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster(wake);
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

public sealed class WorkerWakeEndpointTests
{
    // The server's broadcaster raises the worker's signal on a conversation's durable change: here a run-less message.
    [PostgreSqlFact]
    public async Task ARunLessMessageSignalsTheIndexWorker()
    {
        var cs = InstanceScope.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"wake-message-{Guid.NewGuid():N}", "Wake message"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var index = factory.Services.GetRequiredService<MemoryIndexWakeSignal>();
            await index.WaitAsync(TimeSpan.Zero, token);
            using var message = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                new { content = "Note this for later." }, token);
            message.EnsureSuccessStatusCode();
            Assert.True(await index.WaitAsync(TimeSpan.Zero, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
