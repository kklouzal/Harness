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

    // Schema 5's listers: the memory-index, subagent and device-job
    // passes visit only the owners these name. Each names every owner its pass can find work for, in the account states
    // that pass serves, and no idle owner.
    [PostgreSqlFact]
    public async Task WorkerListersNameOnlyTheOwnersWithWorkInTheStatesTheirPassesServe()
    {
        await using var fixture = await Scan.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var busy = await fixture.OwnerAsync("busy");
        var disabled = await fixture.OwnerAsync("disabled");
        var idle = await fixture.OwnerAsync("idle");
        var device = Guid.NewGuid();
        foreach (var owner in new[] { busy, disabled, idle })
            await fixture.SqlAsync(owner, """
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Lister');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'user','Evidence');
                -- The message's index job, due (not quarantined).
                UPDATE memory_index_jobs SET quarantined_at=NULL,failure_kind=NULL,failure_code=NULL WHERE owner_user_id=@owner;
                """);
        // The idle owner's subagent is reported and has no notice, and its index job is done.
        await fixture.SubagentAsync(idle, reported: true, notice: false);
        await fixture.SqlAsync(idle, """
            DELETE FROM memory_index_jobs WHERE owner_user_id=@owner;
            """);
        // The busy owner's subagent is reported but live (resumable, retiring later), and a background job's notice in its
        // conversation is still to be delivered (schema 15: it wakes the member); the disabled owner's subagent is unreported,
        // and it has a device job still running.
        await fixture.SubagentAsync(busy, reported: true, notice: true, retired: false);
        await fixture.SubagentAsync(disabled, reported: false, notice: false);
        await fixture.SqlAsync(disabled, """
            INSERT INTO companion_devices (id, owner_user_id, state, hostname, platform, public_key_spki, spki_sha256, registered_at,
                    capability_summary)
                VALUES (@device, @owner, 'active', 'dev-01', 'linux', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), '{}'::jsonb);
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,
                    provider_turn_id,provider_tool_name,provider_arguments_json,command,status,requested_at,completed_at,exit_code)
                VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'bg',gen_random_uuid(),'exec','{}','exec','succeeded',
                    clock_timestamp(),clock_timestamp(),0);
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,status,
                    started_at,process_settled_at,device_id,device_job_id)
                VALUES(@tool,@owner,@agent,@conversation,@run,@tool,'make','running',clock_timestamp(),clock_timestamp(),@device,'job-1');
            """, ("device", device), ("run", Guid.NewGuid()), ("tool", Guid.NewGuid()));
        await fixture.DisableAsync(disabled);

        var cs = fixture.ConnectionString;
        Assert.Equal(new[] { busy }, await AccountDirectory.OwnersWithMemoryIndexJobsAsync(cs, token));
        // The subagent pass retires the busy owner's live member later and reports the disabled owner's; the wake scheduler's
        // pass delivers the member's job notice (its lister names every active owner with an undelivered wake).
        Assert.Equal(new[] { busy, disabled }.Order(), (await AccountDirectory.OwnersWithSubagentWorkAsync(cs, token)).Order());
        Assert.Equal(new[] { busy }, await AccountDirectory.OwnersWithPendingWakesAsync(cs, token));
        Assert.Equal(new[] { disabled }, await fixture.ScalarAsync<Guid[]>("SELECT array_agg(id) FROM harness_owners_with_device_jobs() AS id"));
    }

    // Schema 70's listers: remote storage, upstream work, the delivery of scheduled runs, and their schedule. An idle server
    // asks one of these instead of opening every account.
    [PostgreSqlFact]
    public async Task SlowWorkersVisitOnlyTheOwnersTheirWorkBelongsTo()
    {
        await using var fixture = await Scan.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var remote = await fixture.OwnerAsync("remote");
        var fetching = await fixture.OwnerAsync("fetching");
        var pushing = await fixture.OwnerAsync("pushing");
        var scheduled = await fixture.OwnerAsync("scheduled");
        var disabled = await fixture.OwnerAsync("disabled");
        await fixture.OwnerAsync("idle");
        var cs = fixture.ConnectionString;
        // Rows as the listers read them; what they refer to does not matter here.
        await fixture.SqlAsync(remote, PostgresTestSupport.WithoutReferencesSql);
        const string Project = """
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit, storage_kind, storage_settings)
                VALUES (@conversation, @owner, 'Kiln', 'main', 'ready', repeat('a', 40), 'nfs', '{}');
            """;
        const string Upstream = """
            INSERT INTO project_upstreams (project_id, owner_user_id, repository_owner, repository_name, default_branch, branch_prefix, next_fetch_at)
                VALUES (@conversation, @owner, 'example', 'kiln', 'main', 'harness/', clock_timestamp() + @in);
            """;
        const string Cron = """
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at, deliver_to_origin)
                VALUES (@job, @owner, @agent, @conversation, 'Check the kiln.', 3600, 600, clock_timestamp() + interval '1 hour', TRUE);
            """;
        async Task ScheduledRunAsync(Guid owner, bool ended)
        {
            await fixture.SqlAsync(owner, Cron + """
                INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at, provider_id, provider_name,
                        provider_type, provider_model, provider_request_timeout_seconds, execution_scope_id)
                    VALUES (@run, @owner, @conversation, CASE WHEN @ended THEN 'succeeded' ELSE 'running' END, clock_timestamp(), clock_timestamp(),
                        CASE WHEN @ended THEN clock_timestamp() END, gen_random_uuid(), 'Stub', 'llama.cpp', 'test-model', 120, gen_random_uuid());
                INSERT INTO cron_job_runs (cron_job_id, run_id, owner_user_id, agent_id, conversation_id, scheduled_for)
                    VALUES (@job, @run, @owner, @agent, @conversation, clock_timestamp());
                """, ("job", Guid.NewGuid()), ("run", Guid.NewGuid()), ("ended", ended));
        }

        await fixture.SqlAsync(remote, Project);
        await fixture.SqlAsync(fetching, Upstream, ("in", TimeSpan.FromMinutes(-1)));
        await fixture.SqlAsync(scheduled, Upstream, ("in", TimeSpan.FromHours(1)));
        await fixture.SqlAsync(pushing, """
            INSERT INTO project_pull_requests (conversation_id, project_id, owner_user_id, remote_branch, pending_commit, next_push_at)
                VALUES (@conversation, gen_random_uuid(), @owner, 'harness/kiln', repeat('b', 40), clock_timestamp());
            """);
        await ScheduledRunAsync(scheduled, ended: true);
        await ScheduledRunAsync(remote, ended: false);
        await ScheduledRunAsync(disabled, ended: true);
        await fixture.SqlAsync(disabled, Project);
        await fixture.DisableAsync(disabled);

        Assert.Equal([remote], await AccountDirectory.OwnersWithRemoteProjectsAsync(cs, token));
        Assert.Equal(new[] { fetching, pushing }.Order(), (await AccountDirectory.OwnersWithDueUpstreamWorkAsync(cs, token)).Order());
        Assert.Equal([scheduled], await AccountDirectory.OwnersWithUndecidedCronRunsAsync(cs, token));
        Assert.Equal(new[] { remote, scheduled }.Order(), (await AccountDirectory.OwnersWithCronJobsAsync(cs, active: true, token)).Order());
        // Retirement cleans up in every account state.
        Assert.Equal(new[] { remote, scheduled, disabled }.Order(), (await AccountDirectory.OwnersWithCronJobsAsync(cs, active: false, token)).Order());
    }

    // The cron and wake schedule reads, which every idle pass runs for each owner, plan once per pooled connection and run on
    // that generic plan for every owner: PostgreSQL's own choice kept planning them
    // again for each owner with few rows, and planning cost more than running them.
    [PostgreSqlFact]
    public async Task IdleScheduleReadsRunOnOneGenericPlanForEveryOwner()
    {
        await using var fixture = await Scan.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var later = DateTime.UtcNow.AddHours(1);
        var owners = new List<Guid>();
        foreach (var name in new[] { "plan-a", "plan-b" })
        {
            owners.Add(await fixture.OwnerAsync(name));
            await fixture.WakeAsync(owners[^1], later);
            await fixture.CronJobAsync(owners[^1], later);
        }
        // One physical connection, so the reads' prepared statements are the ones this test inspects.
        var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString + ";Maximum Pool Size=1", "scan-plan", "plan");
        using var signal = new ConversationWakeSignal();
        var wakes = new ConversationWakeStore(configuration, signal);
        var cron = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(),
            new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
        for (var pass = 0; pass < 4; pass++)
        {
            Assert.Empty((await wakes.ReadScheduleAsync(DateTime.UtcNow, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.Empty((await cron.ReadScheduleAsync(DateTime.UtcNow, TimeSpan.FromSeconds(30), token)).DueOwners);
        }

        await using var connection = new NpgsqlConnection(OwnerDb.Resolve(configuration.GetConnectionString("Postgres")!));
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT statement LIKE '%wake_times%', statement LIKE '%MIN(wake.wake_at)%', generic_plans, custom_plans
            FROM pg_prepared_statements WHERE NOT from_sql
            """, connection);
        var plans = new List<(bool Cron, bool Wake, long Generic, long Custom)>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                plans.Add((reader.GetBoolean(0), reader.GetBoolean(1), reader.GetInt64(2), reader.GetInt64(3)));
        // Four passes over two owners: eight executions of each, none planned for its owner.
        Assert.Equal((8L, 0L), plans.Where(plan => plan.Cron).Select(plan => (plan.Generic, plan.Custom)).Single());
        Assert.Equal((8L, 0L), plans.Where(plan => plan.Wake).Select(plan => (plan.Generic, plan.Custom)).Single());
        await connection.CloseAsync();

        // The generic plans end with the scope's transaction, failed or not: the pool's one connection then plans as
        // before, with no owner.
        await using (var failing = await OwnerDb.GenericPlanScopeAsync(configuration.GetConnectionString("Postgres")!, owners[0], token))
        {
            await using var failure = new NpgsqlCommand("SELECT 1 / 0", failing.Connection);
            await Assert.ThrowsAsync<PostgresException>(() => failure.ExecuteScalarAsync(token));
        }
        await connection.OpenAsync(token);
        await using var settings = new NpgsqlCommand(
            "SELECT current_setting('plan_cache_mode') || ',' || COALESCE(current_setting('harness.owner_user_id', TRUE), '')", connection);
        Assert.Equal("auto,", await settings.ExecuteScalarAsync(token));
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

        internal async Task CronJobAsync(Guid owner, DateTime nextRunAt)
        {
            await ExecuteAsync("""
                INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'Check the kiln.', 3600, 600, @at)
                """, ("owner", owner), ("agent", _owners[owner].Agent), ("conversation", await ConversationAsync(owner)), ("at", nextRunAt));
        }

        // Runs in the owner's newest conversation, with @owner, @agent and @conversation bound.
        internal async Task SqlAsync(Guid owner, string sql, params (string Name, object Value)[] parameters)
        {
            if (_owners[owner].Conversation == Guid.Empty || sql.Contains("INSERT INTO conversations(", StringComparison.Ordinal))
                _owners[owner] = (_owners[owner].Agent, Guid.NewGuid());
            var (agent, conversation) = _owners[owner];
            await ExecuteAsync(sql, [.. parameters, ("owner", owner), ("agent", agent), ("conversation", conversation)]);
        }

        // A subagent of the owner's newest conversation; with a notice, an undelivered job notice waits in its conversation.
        // retired: by default a reported member has retired.
        internal async Task SubagentAsync(Guid owner, bool reported, bool notice, bool? retired = null)
        {
            Guid parentRun = Guid.NewGuid(), child = Guid.NewGuid(), childRun = Guid.NewGuid();
            await SqlAsync(owner, """
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                    VALUES (@parent_run, @owner, @conversation, 'succeeded', clock_timestamp(), clock_timestamp());
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                        provider_call_id, command, status, exit_code, started_at, completed_at)
                    VALUES (@tool, @owner, @agent, @conversation, @parent_run, 1, 1, 'call_1', 'subagent_create', 'succeeded', 0,
                        clock_timestamp(), clock_timestamp());
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@child, @owner, @agent, '[Subagent] Child');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at)
                    VALUES (@child_run, @owner, @child, 'succeeded', clock_timestamp());
                -- A reported child has also retired: a live member would be work (its retirement is due later).
                INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id,retired_at)
                    VALUES(@child_run,@owner,@conversation,@conversation,@child,'task-1','Child',@tool,CASE WHEN @retired THEN clock_timestamp() END);
                INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id,
                        child_conversation_id, member_id, settled_at, summary, reported_at)
                    SELECT @child_run, @owner, @conversation, @parent_run, execution_scope_id, @child, @child_run,
                        clock_timestamp(), 'Done.', CASE WHEN @reported THEN clock_timestamp() END
                    FROM runs WHERE id = @parent_run;
                INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at)
                    SELECT gen_random_uuid(), @owner, @child, 'exec_job', gen_random_uuid(), 'Job finished.', clock_timestamp() WHERE @notice;
                """, ("parent_run", parentRun), ("tool", Guid.NewGuid()), ("child", child), ("child_run", childRun),
                ("reported", reported), ("notice", notice), ("retired", retired ?? reported));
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
