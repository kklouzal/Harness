using System.Diagnostics;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// What an idle pass of each 2-second claim poll costs as the number of active accounts grows (review/whole-audit-20261106
/// schema-r2): the run workers' claim, the background job claim and the wake schedule read, with nothing queued and a
/// history of finished work behind every account. Opt-in, because it measures rather than asserts: HARNESS_POLL_BENCH=1.
/// Results go to the test output, and to HARNESS_POLL_BENCH_OUT when set.
/// </summary>
public sealed class IdleOwnerPollingBenchmark
{
    private const int Warmup = 20;
    private const int Iterations = 200;
    private const int RunsPerOwner = 2_000;
    private const int JobsPerOwner = 200;
    private const int WakesPerOwner = 200;

    [PostgreSqlFact]
    public async Task MeasureIdlePassesByOwnerCount()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HARNESS_POLL_BENCH") == "1", "Set HARNESS_POLL_BENCH=1 to measure.");
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(connectionString, "poll-bench-0", "Poll bench");
        var owners = new List<Guid> { (await TestDatabase.InitializeAsync(configuration, token)).Id };
        await SeedHistoryAsync(connectionString, owners[0], token);

        var workspaceRoot = Path.Combine(Path.GetTempPath(), "harness-poll-bench", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspaceRoot);
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        using var execWake = new ExecJobWakeSignal();
        using var worker = new ExecJobWorker(configuration, TestWorkspaces.Create(workspaceRoot).AgentRoots(), execWake,
            new ExecJobCancellationCoordinator(), readiness, new AssistantDeltaBroadcaster(), new TestOwnerRuntimes(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExecJobWorker>.Instance);
        using var wakeSignal = new ConversationWakeSignal();
        var wakes = new ConversationWakeStore(configuration, wakeSignal);
        var rotation = new OwnerRotation();

        var lines = new List<string> { $"owners,path,iterations,p50_ms,p90_ms,p99_ms,mean_ms" };
        foreach (var count in new[] { 1, 5, 20 })
        {
            while (owners.Count < count)
            {
                var owner = (await TestDatabase.ProvisionAsync(connectionString, $"poll-bench-{owners.Count}", "Poll bench", token)).Id;
                await SeedHistoryAsync(connectionString, owner, token);
                owners.Add(owner);
            }
            await AnalyzeAsync(connectionString, token);
            // One pooled statement with no owner: the round-trip floor every other path is measured against.
            lines.Add(await MeasureAsync(count, "select1", async () =>
            {
                await using var connection = await SystemDb.OpenAsync(connectionString, token);
                await using var probe = new NpgsqlCommand("SELECT 1", connection);
                await probe.ExecuteScalarAsync(token);
            }));
            lines.Add(await MeasureAsync(count, "runs", async () =>
                Assert.Null(await RunWorker.ClaimAsync(connectionString, token, [], [], [], rotation))));
            lines.Add(await MeasureAsync(count, "exec_jobs", async () => Assert.Null(await worker.ClaimAsync(token))));
            lines.Add(await MeasureAsync(count, "wakes", async () =>
                Assert.Empty((await wakes.ReadScheduleAsync(DateTime.UtcNow, TimeSpan.FromSeconds(5), token)).DueOwners)));
        }
        foreach (var line in lines) TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("HARNESS_POLL_BENCH_OUT") is { Length: > 0 } path) await File.WriteAllLinesAsync(path, lines, token);
        Directory.Delete(workspaceRoot, true);
    }

    private static async Task<string> MeasureAsync(int owners, string path, Func<Task> pass)
    {
        for (var i = 0; i < Warmup; i++) await pass();
        var samples = new double[Iterations];
        for (var i = 0; i < Iterations; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await pass();
            samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        Array.Sort(samples);
        static double At(double[] sorted, double q) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(q * sorted.Length) - 1)];
        return $"{owners},{path},{Iterations},{At(samples, 0.50):F3},{At(samples, 0.90):F3},{At(samples, 0.99):F3},{samples.Average():F3}";
    }

    // Finished work only: every queue the passes read is empty, as on an idle installation with a history.
    private static async Task SeedHistoryAsync(string connectionString, Guid owner, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var seed = new NpgsqlCommand("""
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Bench','');
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                SELECT @conversation,@owner,@agent,'Bench',id,model FROM providers WHERE owner_user_id IS NULL ORDER BY id LIMIT 1;
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at,created_at)
            SELECT gen_random_uuid(),@owner,@conversation,'succeeded',t,t,t
            FROM (SELECT clock_timestamp()-make_interval(mins => n) AS t FROM generate_series(1,@runs) n) s;
            WITH run AS (SELECT id FROM runs WHERE conversation_id=@conversation ORDER BY created_at LIMIT 1),
            tool AS (
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                    stdout,stderr,exit_code,requested_at,completed_at)
                SELECT gen_random_uuid(),@owner,@agent,@conversation,run.id,n,n,'bench-'||n,'true','succeeded',
                    '','',0,clock_timestamp(),clock_timestamp()
                FROM run, generate_series(1,@jobs) n
                RETURNING id,run_id)
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,status,
                started_at,completed_at,exit_code,process_settled_at)
            SELECT gen_random_uuid(),@owner,@agent,@conversation,tool.run_id,tool.id,'true','succeeded',
                clock_timestamp(),clock_timestamp(),0,clock_timestamp()
            FROM tool;
            WITH run AS (SELECT id FROM runs WHERE conversation_id=@conversation ORDER BY created_at LIMIT 1)
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,
                created_at,delivered_at,delivery_kind,delivered_run_id)
            SELECT gen_random_uuid(),@owner,@conversation,'timer',gen_random_uuid(),'Bench wake',now()-interval '1 hour',
                now()-interval '1 hour',now(),'turn',run.id
            FROM run, generate_series(1,@wakes) n;
            """, connection);
        seed.Parameters.AddWithValue("owner", owner);
        seed.Parameters.AddWithValue("agent", Guid.NewGuid());
        seed.Parameters.AddWithValue("conversation", Guid.NewGuid());
        seed.Parameters.AddWithValue("runs", RunsPerOwner);
        seed.Parameters.AddWithValue("jobs", JobsPerOwner);
        seed.Parameters.AddWithValue("wakes", WakesPerOwner);
        await seed.ExecuteNonQueryAsync(token);
    }

    private static async Task AnalyzeAsync(string connectionString, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var analyze = new NpgsqlCommand("ANALYZE users; ANALYZE runs; ANALYZE exec_jobs; ANALYZE conversation_wakes;", connection);
        await analyze.ExecuteNonQueryAsync(token);
    }
}
