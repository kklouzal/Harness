using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Workers reach private rows one owner at a time (spec 8.3): fair across active owners, with
// recovery reaching every owner, and with disabled accounts starting nothing.
public sealed class WorkerOwnerScanPostgreSqlTests
{
    [Fact]
    public void RotationResumesPastTheLastServedOwnerAndWraps()
    {
        Guid[] owners = [Id(1), Id(2), Id(3)];
        var rotation = new OwnerRotation();
        Assert.Equal(owners, rotation.Order(owners));
        rotation.Served(Id(2));
        Assert.Equal([Id(3), Id(1), Id(2)], rotation.Order(owners));
        rotation.Served(Id(3));
        Assert.Equal(owners, rotation.Order(owners));
        // An owner gone from the directory still resumes at its place in the order.
        rotation.Served(Id(2));
        Assert.Equal([Id(3), Id(1)], rotation.Order([Id(1), Id(3)]));
        Assert.Empty(rotation.Order([]));

        static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    }

    [PostgreSqlFact]
    public async Task RunClaimsTakeTurnsAcrossOwnersAndNeverStartADisabledOwnersRun()
    {
        await using var fixture = await Scan.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var busy = await fixture.OwnerAsync("busy");
        var other = await fixture.OwnerAsync("other");
        var disabled = await fixture.OwnerAsync("disabled");
        // The busy owner's backlog is the oldest, so a global first-in-first-out claim would serve it first.
        var busyRuns = new List<Guid>();
        for (var i = 0; i < 3; i++) busyRuns.Add(await fixture.QueuedRunAsync(busy, DateTime.UtcNow.AddHours(-1).AddMinutes(i)));
        var otherRun = await fixture.QueuedRunAsync(other, DateTime.UtcNow);
        var disabledRun = await fixture.QueuedRunAsync(disabled, DateTime.UtcNow.AddHours(-2));
        await fixture.DisableAsync(disabled);

        var settlement = new RunExecutionSettlement();
        var claimed = new List<RunExecutionSettlement.Execution>();
        try
        {
            for (var i = 0; i < 4; i++)
                claimed.Add(Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }, token)));
            Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }, token));
            var order = claimed.Select(execution => execution.Claim).ToArray();
            // The other owner waits at most one claim, whichever end of the rotation starts.
            Assert.Contains(order.Take(2), claim => claim.Id == otherRun);
            Assert.Contains(order.Take(2), claim => claim.OwnerUserId == busy);
            // Each owner's own runs stay first-in-first-out.
            Assert.Equal(busyRuns, order.Where(claim => claim.OwnerUserId == busy).Select(claim => claim.Id));
            Assert.Equal("queued", await fixture.RunStatusAsync(disabledRun));
        }
        finally { foreach (var execution in claimed) execution.Dispose(); }
    }

    [PostgreSqlFact]
    public async Task StartupRecoveryReachesEveryOwnerInAnyAccountState()
    {
        await using var fixture = await Scan.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var active = await fixture.OwnerAsync("active");
        var disabled = await fixture.OwnerAsync("disabled");
        var activeRun = await fixture.QueuedRunAsync(active, DateTime.UtcNow);
        var disabledRun = await fixture.QueuedRunAsync(disabled, DateTime.UtcNow);
        Assert.NotNull(await RunWorker.ClaimAsync(fixture.ConnectionString, token));
        Assert.NotNull(await RunWorker.ClaimAsync(fixture.ConnectionString, token));
        await fixture.DisableAsync(disabled);

        await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString, token);

        Assert.Equal("failed", await fixture.RunStatusAsync(activeRun));
        Assert.Equal("failed", await fixture.RunStatusAsync(disabledRun));
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE source_id=@id", ("id", activeRun)));
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM conversation_wakes WHERE source_id=@id", ("id", disabledRun)));
    }

    [PostgreSqlFact]
    public async Task WakeScheduleVisitsOnlyActiveOwnersWithDueWork()
    {
        await using var fixture = await Scan.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var due = await fixture.OwnerAsync("due");
        var later = await fixture.OwnerAsync("later");
        var disabled = await fixture.OwnerAsync("disabled");
        await fixture.OwnerAsync("idle");
        var now = DateTime.UtcNow;
        await fixture.WakeAsync(due, now.AddMinutes(-1));
        await fixture.WakeAsync(later, now.AddSeconds(3));
        await fixture.WakeAsync(disabled, now.AddMinutes(-5));
        await fixture.DisableAsync(disabled);
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(fixture.Configuration("idle"), signal);

        var schedule = await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token);
        Assert.Equal(due, Assert.Single(schedule.DueOwners));
        Assert.Equal(TimeSpan.Zero, schedule.Delay);
        var candidate = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(due, now, token));
        Assert.Equal(due, candidate.OwnerUserId);
        Assert.Null(await store.PeekDueAsync(later, now, token));

        // With nothing due, the delay is the nearest active owner's next wake.
        await fixture.DeleteWakesAsync(due);
        var waiting = await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token);
        Assert.Empty(waiting.DueOwners);
        // PostgreSQL keeps microseconds.
        Assert.InRange(waiting.Delay, TimeSpan.FromSeconds(3) - TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(3));
    }

    private sealed class Scan : IAsyncDisposable
    {
        private readonly string _schema;
        private readonly NpgsqlConnection _admin;
        private readonly Dictionary<Guid, (Guid Agent, Guid Conversation)> _owners = [];
        private int _sequence;
        internal string ConnectionString { get; }

        private Scan(string schema, string connectionString, NpgsqlConnection admin)
        {
            _schema = schema;
            ConnectionString = connectionString;
            _admin = admin;
        }

        internal static async Task<Scan> CreateAsync()
        {
            var schema = "worker_scan_" + Guid.NewGuid().ToString("N");
            var admin = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await admin.OpenAsync(TestContext.Current.CancellationToken);
            await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin))
                await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            var connectionString = new NpgsqlConnectionStringBuilder(PostgreSqlFactAttribute.ConnectionString!) { SearchPath = schema }.ConnectionString;
            return new(schema, connectionString, admin);
        }

        internal IConfiguration Configuration(string name) =>
            PostgresTestSupport.Configuration(ConnectionString, $"scan-{name}", name, "http://stub/prefix/", "test-model");

        internal async Task<Guid> OwnerAsync(string name)
        {
            var user = await TestDatabase.InitializeAsync(Configuration(name), TestContext.Current.CancellationToken);
            var agent = Guid.NewGuid();
            await ExecuteAsync("INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Worker','Prompt')",
                ("agent", agent), ("owner", user.Id));
            _owners[user.Id] = (agent, Guid.Empty);
            return user.Id;
        }

        private async Task<Guid> ConversationAsync(Guid owner)
        {
            var conversation = Guid.NewGuid();
            await ExecuteAsync("INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Scan')",
                ("conversation", conversation), ("owner", owner), ("agent", _owners[owner].Agent));
            return conversation;
        }

        // Each run in its own conversation: claims hold one run per conversation at a time.
        internal async Task<Guid> QueuedRunAsync(Guid owner, DateTime createdAt)
        {
            var conversation = await ConversationAsync(owner);
            var run = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at) VALUES(@run,@owner,@conversation,'queued',@created);
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Scan');
                """, ("run", run), ("owner", owner), ("conversation", conversation), ("created", createdAt));
            return run;
        }

        // An interrupted run's continuation notice, the autonomous runtime wake.
        internal async Task WakeAsync(Guid owner, DateTime wakeAt)
        {
            var conversation = await ConversationAsync(owner);
            var run = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at,error)
                VALUES(@run,@owner,@conversation,'failed',clock_timestamp(),clock_timestamp(),'Interrupted');
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                VALUES(gen_random_uuid(),@owner,@conversation,'runtime',@run,@content,@at);
                """, ("run", run), ("owner", owner), ("conversation", conversation), ("content", $"Wake {++_sequence}"), ("at", wakeAt));
        }

        internal Task DeleteWakesAsync(Guid owner) =>
            ExecuteAsync("DELETE FROM conversation_wakes WHERE owner_user_id=@owner", ("owner", owner));

        internal Task DisableAsync(Guid owner) => ExecuteAsync("UPDATE users SET state='disabled' WHERE id=@owner", ("owner", owner));

        internal Task<string> RunStatusAsync(Guid run) => ScalarAsync<string>("SELECT status FROM runs WHERE id=@id", ("id", run));

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }

        private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await using (var drop = new NpgsqlCommand($"DROP SCHEMA {_schema} CASCADE", _admin))
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            await _admin.DisposeAsync();
        }
    }
}
