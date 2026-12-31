using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>The one idle poll (BackgroundWorkWatch): what it reports, whom it signals, and how long the workers then wait.</summary>
public sealed class BackgroundWorkWatchPostgreSqlTests
{
    private const string EventSql = """
        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_conversation_id, native_user_id,
                native_message_id, content, status, available_at, lease_until, activity_reaction_cleanup_required)
            VALUES (gen_random_uuid(), @owner, @account, 'message:1', 'message', 'group', 'room', 'someone', '1', 'hello',
        """;
    private const string RunSql = """
        INSERT INTO runs (id, owner_user_id, conversation_id, status, provider_id, provider_name, provider_type, provider_model,
                provider_request_timeout_seconds, execution_scope_id, started_at, channel_origin_event_id, provider_wait_since,
                provider_wait_state, provider_wait_resume_at)
            VALUES (gen_random_uuid(), @owner, gen_random_uuid(), 
        """;
    private const string PushSql = """
        INSERT INTO web_push_deliveries (event_id, subscription_id, owner_user_id, next_attempt_at) VALUES (1, gen_random_uuid(), @owner, clock_timestamp())
        """;
    private const string RunProviderSql = ", gen_random_uuid(), 'Stub', 'llama.cpp', 'test-model', 120, gen_random_uuid(), clock_timestamp(), ";
    private const string JobSql = """
        INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command, status, started_at, device_id)
            VALUES (gen_random_uuid(), @owner, gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'make',
        """;

    // Each kind of waiting work, a row of it that is not due yet or belongs to nobody who can do it, and the statement that ends it.
    [PostgreSqlFact]
    public async Task EachKindOfWaitingWorkIsReportedWhileItWaitsAndNoLonger()
    {
        await using var rows = await Rows.CreateAsync();
        (BackgroundWork Work, string Waiting, string? NotYet, string Ended)[] kinds =
        [
            (BackgroundWork.ChannelRuns, RunSql + "'running'" + RunProviderSql + "gen_random_uuid(), NULL, NULL, NULL)",
                RunSql + "'running'" + RunProviderSql + "NULL, NULL, NULL, NULL)", "UPDATE runs SET status='succeeded', completed_at=clock_timestamp()"),
            (BackgroundWork.ChannelInbox, EventSql + "'received', clock_timestamp(), NULL, FALSE)",
                EventSql + "'received', clock_timestamp() + interval '1 hour', NULL, FALSE)", "UPDATE channel_inbound_events SET status='admitted'"),
            (BackgroundWork.ChannelInbox, EventSql + "'processing', clock_timestamp(), clock_timestamp() - interval '1 second', FALSE)",
                EventSql + "'processing', clock_timestamp(), clock_timestamp() + interval '1 hour', FALSE)", "UPDATE channel_inbound_events SET status='failed'"),
            (BackgroundWork.ReactionCleanup, EventSql + "'admitted', clock_timestamp(), NULL, TRUE)", null,
                "UPDATE channel_inbound_events SET activity_reaction_cleanup_required=FALSE"),
            (BackgroundWork.ReactionCleanup, EventSql + "'admitted', clock_timestamp(), NULL, TRUE)", null,
                "UPDATE channel_accounts SET enabled=FALSE"),
            (BackgroundWork.ChannelOutbox, OutboxSql("clock_timestamp()"), OutboxSql("clock_timestamp() + interval '1 hour'"),
                "UPDATE channel_outbox SET status='sent'"),
            // A text turn that has just failed, perhaps between two looks: its report to the room does not exist yet.
            (BackgroundWork.ChannelOutbox, FailedTurnSql("text", "clock_timestamp()"),
                FailedTurnSql("text", "clock_timestamp() - interval '1 hour'") + FailedTurnSql("voice", "clock_timestamp()"), """
                INSERT INTO channel_outbox (id, owner_user_id, account_id, conversation_kind, native_conversation_id, content, status, source_event_id, source_run_id)
                    SELECT gen_random_uuid(), @owner, @account, 'group', 'room', 'It failed.', 'sent', channel_origin_event_id, id FROM runs
                """),
            (BackgroundWork.ChannelVoiceOutbox, """
                INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, native_scope_id, native_conversation_id, content, status)
                    VALUES (gen_random_uuid(), @owner, @account, gen_random_uuid(), gen_random_uuid(), 'server', 'room', 'Hello.', 'queued')
                """, null, "UPDATE channel_voice_outbox SET status='played', completed_at=clock_timestamp()"),
            (BackgroundWork.ChannelTopology, """
                INSERT INTO channel_topology_events (id, account_id, event_key, kind, native_scope_id, occurred_at, status)
                    VALUES (gen_random_uuid(), @account, 'scope:1', 'scope_available', 'server', clock_timestamp(), 'received')
                """, null, "UPDATE channel_topology_events SET status='applied'"),
            (BackgroundWork.QueuedRuns, RunSql + "'queued'" + RunProviderSql + "NULL, NULL, NULL, NULL)", null,
                "UPDATE runs SET status='cancelled', completed_at=clock_timestamp()"),
            (BackgroundWork.QueuedRuns, RunSql + "'running'" + RunProviderSql + "NULL, clock_timestamp(), '{}', clock_timestamp() + interval '1 minute')",
                RunSql + "'running'" + RunProviderSql + "NULL, clock_timestamp(), '{}', NULL)",
                "UPDATE runs SET provider_wait_since=NULL, provider_wait_state=NULL, provider_wait_resume_at=NULL"),
            (BackgroundWork.QueuedJobs, JobSql + "'queued', NULL, NULL)", null, "UPDATE exec_jobs SET status='cancelled', completed_at=clock_timestamp()"),
            (BackgroundWork.DeviceJobs, JobSql + "'running', clock_timestamp(), gen_random_uuid())", JobSql + "'running', clock_timestamp(), NULL)",
                "UPDATE exec_jobs SET status='interrupted', completed_at=clock_timestamp()"),
            (BackgroundWork.Notifications, "INSERT INTO user_notification_events (owner_user_id, conversation_id, kind) VALUES (@owner, gen_random_uuid(), 'turn_completed')",
                null, "UPDATE user_notification_events SET published_at=clock_timestamp()"),
            (BackgroundWork.Notifications, QuestionSql("- interval '1 second'"), QuestionSql("+ interval '1 hour'"),
                "UPDATE pending_user_questions SET reminded_at=clock_timestamp()"),
            (BackgroundWork.Notifications, QuestionSql("- interval '1 second'"), null, "UPDATE users SET state='disabled'"),
            (BackgroundWork.Notifications, PushSql, null, "UPDATE web_push_deliveries SET delivered_at=clock_timestamp()"),
            (BackgroundWork.Notifications, PushSql, null, "UPDATE users SET state='disabled'"),
        ];
        Assert.Equal(BackgroundWork.None, (await rows.LookAsync()).Waiting);
        foreach (var (work, waiting, notYet, ended) in kinds)
        {
            if (notYet is not null)
            {
                await rows.ExecuteAsync(notYet);
                Assert.True((await rows.LookAsync()).Waiting == BackgroundWork.None, $"{work} was reported early.");
                await rows.ClearAsync();
            }
            await rows.ExecuteAsync(waiting);
            Assert.True((await rows.LookAsync()).Waiting == work, $"{work} was not reported alone.");
            await rows.ExecuteAsync(ended);
            Assert.True((await rows.LookAsync()).Waiting == BackgroundWork.None, $"{work} was still reported.");
            await rows.ClearAsync();
        }
        // Every kind was tried.
        Assert.Equal(Enum.GetValues<BackgroundWork>().Aggregate((all, work) => all | work), kinds.Aggregate(BackgroundWork.None, (all, kind) => all | kind.Work));

        static string OutboxSql(string available) => $"""
            INSERT INTO channel_outbox (id, owner_user_id, account_id, conversation_kind, native_conversation_id, content, status, available_at, source_event_id)
                VALUES (gen_random_uuid(), @owner, @account, 'group', 'room', 'Hello.', 'queued', {available}, gen_random_uuid())
            """;
        static string FailedTurnSql(string mode, string ended) => $"""
            WITH event AS (
                INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_conversation_id, native_user_id,
                        native_message_id, content, status, channel_mode)
                    VALUES (gen_random_uuid(), @owner, @account, 'message:{mode}', 'message', 'group', 'room', 'someone', '1', 'hello', 'admitted', '{mode}')
                    RETURNING id)
            INSERT INTO runs (id, owner_user_id, conversation_id, status, error, provider_id, provider_name, provider_type, provider_model,
                    provider_request_timeout_seconds, execution_scope_id, created_at, started_at, completed_at, channel_origin_event_id)
                SELECT gen_random_uuid(), @owner, gen_random_uuid(), 'failed', 'Refused.', gen_random_uuid(), 'Stub', 'llama.cpp', 'test-model',
                        120, gen_random_uuid(), {ended}, {ended}, {ended}, event.id FROM event;
            """;
        static string QuestionSql(string due) => $"""
            INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id, reminder_due_at)
                VALUES (gen_random_uuid(), @owner, gen_random_uuid(), gen_random_uuid(), clock_timestamp() {due})
            """;
    }

    [PostgreSqlFact]
    public async Task EveryWriteToAConfigurationRowChangesItsMarkAndNoOther()
    {
        await using var rows = await Rows.CreateAsync();
        var seen = await rows.LookAsync();
        Assert.Equal(seen, await rows.LookAsync());

        seen = await ChangesAsync(seen, "UPDATE users SET state='disabled' WHERE id=@owner", accounts: true);
        seen = await ChangesAsync(seen, "UPDATE channel_accounts SET revision=revision+1", channels: true);
        seen = await ChangesAsync(seen, """
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name, conversation_kind, native_conversation_id)
                VALUES (gen_random_uuid(), @owner, @account, gen_random_uuid(), gen_random_uuid(), 'Room', 'group', 'room')
            """, channels: true);
        seen = await ChangesAsync(seen, "UPDATE channel_bindings SET enabled=FALSE", channels: true);
        seen = await ChangesAsync(seen, "DELETE FROM channel_bindings", channels: true);
        seen = await ChangesAsync(seen, """
            INSERT INTO esphome_voice_devices (id, owner_user_id, name, host, port, agent_id, conversation_id, enabled, disabled_tools, active_memory,
                    active_memory_summarize, stop_phrases, encryption_key, revision)
                VALUES (gen_random_uuid(), @owner, 'Kitchen', '192.0.2.10', 6053, gen_random_uuid(), gen_random_uuid(), FALSE, '{}', FALSE, 'off', '{stop}', '\x00', gen_random_uuid())
            """, voiceDevices: true);
        await ChangesAsync(seen, "UPDATE esphome_voice_devices SET name='Hall'", voiceDevices: true);

        async Task<BackgroundWorkWatch.Observation> ChangesAsync(BackgroundWorkWatch.Observation before, string sql, bool accounts = false,
            bool channels = false, bool voiceDevices = false)
        {
            await rows.ExecuteAsync(sql);
            var after = await rows.LookAsync();
            Assert.Equal((accounts, channels, voiceDevices),
                (after.Accounts != before.Accounts, after.Channels != before.Channels, after.VoiceDevices != before.VoiceDevices));
            return after;
        }
    }

    // The serving role reads it although row-level security shows that role no private row without an owner.
    [PostgreSqlFact]
    public async Task TheServingRoleSeesThatWorkWaitsAndNothingOfIt()
    {
        await using var rows = await Rows.CreateAsync();
        await rows.ExecuteAsync(RunSql + "'queued'" + RunProviderSql + "NULL, NULL, NULL, NULL)");
        await using var connection = await SystemDb.OpenAsync(rows.RuntimeConnectionString, TestContext.Current.CancellationToken);
        await using (var direct = new NpgsqlCommand("SELECT count(*) FROM runs", connection))
            Assert.Equal(0L, await direct.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        await using var command = await BackgroundWorkWatch.PrepareAsync(connection, TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundWork.QueuedRuns, (await BackgroundWorkWatch.ReadAsync(command, TestContext.Current.CancellationToken)).Waiting);
    }

    [PostgreSqlFact]
    public async Task WatchedWorkersWaitForTheirSignalAndPollAgainWhenTheWatchEnds()
    {
        var token = TestContext.Current.CancellationToken;
        await using var rows = await Rows.CreateAsync();
        var signals = new Signals();
        using var watch = signals.Watch(rows.ConnectionString);
        var poll = TimeSpan.FromSeconds(2);
        Assert.Equal(poll, signals.Runs.Idle(poll));

        await watch.StartAsync(token);
        // Each worker looks once when the watch begins, on the interval it now has.
        foreach (var signal in signals.All) Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(30), token));
        foreach (var signal in signals.All) Assert.Equal(BackgroundWorkWatch.FallbackInterval, signal.Idle(poll));

        // Work that nobody signalled, as after a missed notification.
        await rows.ExecuteAsync(RunSql + "'queued'" + RunProviderSql + "NULL, NULL, NULL, NULL)");
        Assert.True(await signals.Runs.WaitAsync(TimeSpan.FromSeconds(20), token));
        Assert.False(await signals.Jobs.WaitAsync(TimeSpan.Zero, token));

        await watch.StopAsync(token);
        foreach (var signal in signals.All) Assert.Equal(poll, signal.Idle(poll));
        Assert.True(await signals.Jobs.WaitAsync(TimeSpan.Zero, token));
    }

    [Fact]
    public async Task ALookSignalsOnlyTheWorkersItConcerns()
    {
        var signals = new Signals();
        using var watch = signals.Watch("Host=unused.invalid;Database=unused");
        var idle = new BackgroundWorkWatch.Observation(BackgroundWork.None, "a", "c", "v");

        await AssertAsync(idle, idle);
        await AssertAsync(idle, idle with { Waiting = BackgroundWork.QueuedJobs }, signals.Jobs);
        // Waiting work is signalled again on every look: the worker may have been unable to take it.
        await AssertAsync(idle with { Waiting = BackgroundWork.QueuedJobs }, idle with { Waiting = BackgroundWork.QueuedJobs }, signals.Jobs);
        // Those who only have to know that it began or ended are not.
        var channelRun = idle with { Waiting = BackgroundWork.ChannelRuns };
        await AssertAsync(idle, channelRun, signals.Outbox, signals.VoiceOutbox, signals.Activity, signals.VoiceActivity, signals.Typing);
        await AssertAsync(channelRun, channelRun, signals.Outbox, signals.VoiceOutbox, signals.Activity, signals.VoiceActivity);
        await AssertAsync(channelRun, idle, signals.Outbox, signals.VoiceOutbox, signals.Activity, signals.VoiceActivity, signals.Typing);
        await AssertAsync(idle with { Waiting = BackgroundWork.DeviceJobs }, idle with { Waiting = BackgroundWork.DeviceJobs });
        await AssertAsync(idle, idle with { Channels = "c2" }, signals.ChannelRuntime);
        await AssertAsync(idle, idle with { VoiceDevices = "v2" }, signals.VoiceDevices);
        await AssertAsync(idle, idle with { Accounts = "a2" }, signals.ChannelRuntime, signals.VoiceDevices, signals.DeviceJobs);

        async Task AssertAsync(BackgroundWorkWatch.Observation last, BackgroundWorkWatch.Observation seen, params CoalescingWakeSignal[] expected)
        {
            watch.Distribute(last, seen);
            foreach (var signal in signals.All)
                Assert.Equal((signal.GetType().Name, expected.Contains(signal)),
                    (signal.GetType().Name, await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken)));
        }
    }

    private sealed class Signals
    {
        internal readonly RunWorkerWakeSignal Runs = new();
        internal readonly ExecJobWakeSignal Jobs = new();
        internal readonly DeviceJobWakeSignal DeviceJobs = new();
        internal readonly UserNotificationWakeSignal Notifications = new();
        internal readonly EsphomeVoiceChangeSignal VoiceDevices = new();
        internal readonly ChannelRuntimeWakeSignal ChannelRuntime = new();
        internal readonly ChannelInboxWakeSignal Inbox = new();
        internal readonly ChannelTransportWakeSignal Outbox = new();
        internal readonly ChannelVoiceOutboxWakeSignal VoiceOutbox = new();
        internal readonly ChannelTopologyWakeSignal Topology = new();
        internal readonly ChannelActivityWakeSignal Activity = new();
        internal readonly ChannelVoiceActivityWakeSignal VoiceActivity = new();
        internal readonly ChannelTypingWakeSignal Typing = new();

        internal CoalescingWakeSignal[] All =>
            [Runs, Jobs, DeviceJobs, Notifications, VoiceDevices, ChannelRuntime, Inbox, Outbox, VoiceOutbox, Topology, Activity, VoiceActivity, Typing];

        internal BackgroundWorkWatch Watch(string connectionString)
        {
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            return new(PostgresTestSupport.Configuration(connectionString, "watch", "Watch"), readiness, NullLogger<BackgroundWorkWatch>.Instance,
                Runs, Jobs, DeviceJobs, Notifications, VoiceDevices, ChannelRuntime, Inbox, Outbox, VoiceOutbox, Topology, Activity, VoiceActivity, Typing);
        }
    }

    // Rows as the function reads them, without what a real one refers to.
    private sealed class Rows : IAsyncDisposable
    {
        private readonly PrivatePostgresSchema _schema = new();
        private readonly Guid _account = Guid.NewGuid();
        private Guid _owner;
        private NpgsqlConnection _connection = null!;
        private NpgsqlCommand _look = null!;
        internal string ConnectionString => _schema.ConnectionString;
        internal string RuntimeConnectionString => _schema.RuntimeConnectionString;

        internal static async Task<Rows> CreateAsync()
        {
            var rows = new Rows();
            await rows._schema.InitializeAsync();
            rows._owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                rows.ConnectionString, $"watch-{Guid.NewGuid():N}", "Watch"), TestContext.Current.CancellationToken)).Id;
            rows._connection = new(new NpgsqlConnectionStringBuilder(rows.ConnectionString) { Pooling = false }.ConnectionString);
            await rows._connection.OpenAsync(TestContext.Current.CancellationToken);
            await rows.ExecuteAsync(PostgresTestSupport.WithoutReferencesSql);
            await rows.AddAccountAsync();
            rows._look = await BackgroundWorkWatch.PrepareAsync(rows._connection, TestContext.Current.CancellationToken);
            return rows;
        }

        internal Task<BackgroundWorkWatch.Observation> LookAsync() => BackgroundWorkWatch.ReadAsync(_look, TestContext.Current.CancellationToken);

        internal async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, _connection);
            if (sql.Contains("@owner", StringComparison.Ordinal)) command.Parameters.AddWithValue("owner", _owner);
            if (sql.Contains("@account", StringComparison.Ordinal)) command.Parameters.AddWithValue("account", _account);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        internal async Task ClearAsync()
        {
            await ExecuteAsync("""
                DELETE FROM runs; DELETE FROM exec_jobs; DELETE FROM channel_inbound_events; DELETE FROM channel_outbox; DELETE FROM channel_voice_outbox;
                DELETE FROM channel_topology_events; DELETE FROM user_notification_events; DELETE FROM pending_user_questions;
                DELETE FROM web_push_deliveries; DELETE FROM channel_accounts; UPDATE users SET state='active';
                """);
            await AddAccountAsync();
        }

        private Task AddAccountAsync() => ExecuteAsync("""
            INSERT INTO channel_accounts (id, name, type, authentication_state, enabled) VALUES (@account, 'Room', 'cloak', 'authenticated', TRUE)
            """);

        public async ValueTask DisposeAsync()
        {
            await _look.DisposeAsync();
            await _connection.DisposeAsync();
            await _schema.DisposeAsync();
        }
    }
}
