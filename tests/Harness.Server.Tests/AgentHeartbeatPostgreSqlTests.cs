using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// An agent's heartbeat (docs/execution.md#agent-heartbeat): one cron job per agent that never overlaps, collapses and drops missed
/// beats, waits for its provider, stays quiet when there is nothing to report, pauses itself after repeated failures, and is
/// changed only through the agent's settings.
/// </summary>
public sealed class AgentHeartbeatPostgreSqlTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly IReadOnlyDictionary<Guid, bool> None = new Dictionary<Guid, bool>();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Fixture(string Cs, IConfiguration Configuration, Guid Owner, Guid Agent, ProviderConfig Provider, CronJobStore Jobs,
        HeartbeatStore Heartbeats, CronDelivery Delivery)
    {
        internal HeartbeatInput Input(string prompt = "Look at the build server.", bool enabled = true, int interval = 3_600, ActiveHours? hours = null,
            Guid? conversation = null, Guid? binding = null) => new(enabled, prompt, interval, hours, Provider, Provider.Model, null, conversation, binding);

        internal async Task<CronJobRecord> SaveAsync(HeartbeatInput input, long? revision = null, DateTime? now = null)
        {
            var saved = await Heartbeats.SaveAsync(Owner, Agent, input, revision, now ?? DateTime.UtcNow, Token);
            Assert.Equal(CronMutationStatus.Succeeded, saved.Status);
            return saved.Job!;
        }

        internal async Task<CronJobRecord> JobAsync() => (await Jobs.GetHeartbeatAsync(Owner, Agent, Token))!;

        /// <summary>One look of the scheduler, with the heartbeats' provider having room or not.</summary>
        internal async Task<CronSchedulerAction> TickAsync(DateTime now, bool room = true) =>
            await Jobs.ProcessOneAsync(Owner, now, Token, new Dictionary<Guid, bool> { [(await JobAsync()).Id] = room });

        /// <summary>Runs one beat now and ends it like this.</summary>
        internal async Task<Guid> BeatAsync(string status, string? reply, string? error = null)
        {
            Assert.Equal(CronMutationStatus.Succeeded, (await Heartbeats.RunNowAsync(Owner, Agent, DateTime.UtcNow, Token)).Status);
            var run = (await JobAsync()).LastRun!.Id;
            await EndAsync(run, status, reply, error);
            return run;
        }

        internal Task EndAsync(Guid run, string status, string? reply, string? error = null) => ExecuteAsync(Cs, """
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            SELECT gen_random_uuid(),owner_user_id,conversation_id,id,1,'assistant',@reply::text FROM runs WHERE id=@run AND @reply::text IS NOT NULL;
            UPDATE runs SET status=@status, error=@error::text, started_at=created_at, completed_at=clock_timestamp() WHERE id=@run;
            """, ("run", run), ("reply", (object?)reply ?? DBNull.Value), ("status", status), ("error", (object?)error ?? DBNull.Value));

        internal async Task DeliverAllAsync()
        {
            while (await Delivery.DeliverNextAsync(Owner, Token) == CronDelivery.Outcome.Decided) { }
        }

        internal async Task<string[]> EventsAsync() => await TextsAsync(
            "SELECT kind FROM user_notification_events WHERE owner_user_id=@owner ORDER BY id", ("owner", Owner));

        internal async Task<string> PromptAsync(Guid run) => (await TextsAsync("SELECT content FROM messages WHERE run_id=@run AND run_sequence=0", ("run", run))).Single();

        internal async Task<string[]> TextsAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var texts = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) texts.Add(reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString()!);
            return [.. texts];
        }

        internal async Task<Guid> ConversationAsync(string title = "Planning")
        {
            var conversation = Guid.NewGuid();
            await ExecuteAsync(Cs, "INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,@title)",
                ("conversation", conversation), ("owner", Owner), ("agent", Agent), ("title", title));
            return conversation;
        }
    }

    private static async Task<Fixture> CreateAsync(string name)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"heartbeat-{name}-{Guid.NewGuid():N}", "Heartbeat");
        var owner = (await TestDatabase.InitializeAsync(configuration)).Id;
        var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner, Token))!;
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Watcher','Work carefully.')", ("agent", agent), ("owner", owner));
        var jobs = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(),
            new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), NullLogger<ConversationDeletionSettlement>.Instance), NewYork);
        return new(cs, configuration, owner, agent, provider, jobs, new(configuration, jobs, NewYork), new(configuration));
    }

    [PostgreSqlFact]
    public async Task ABeatRunsOncePerIntervalNeverOverlapsAndMissedBeatsAreNotMadeUp()
    {
        var f = await CreateAsync("schedule");
        try
        {
            var start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            var job = await f.SaveAsync(f.Input(interval: 600), now: start);
            Assert.Equal(start.AddMinutes(10), job.NextRunAt);
            Assert.True(job.Isolated);
            Assert.False((await f.TickAsync(start.AddMinutes(9))).Progressed);
            // Due, but nobody asked the provider: a scheduler without the heartbeats' check leaves it alone.
            Assert.False((await f.Jobs.ProcessOneAsync(f.Owner, start.AddMinutes(10), Token)).Progressed);

            // Down for five hours: one beat, and the next one an interval on the old phase.
            var late = start.AddHours(5).AddMinutes(3);
            var run = Assert.NotNull((await f.TickAsync(late)).QueuedRunId);
            Assert.Equal(late.AddMinutes(7), (await f.JobAsync()).NextRunAt);
            Assert.False((await f.TickAsync(late)).Progressed);

            // Beats that come due while it still runs are skipped, not kept for afterwards.
            Assert.Null((await f.TickAsync(late.AddMinutes(8))).QueuedRunId);
            job = await f.JobAsync();
            Assert.Equal((false, late.AddMinutes(17)), (job.Pending, job.NextRunAt));
            Assert.Equal((CronMutationStatus.Active, Guid.Empty), await f.Heartbeats.RunNowAsync(f.Owner, f.Agent, late, Token));
            await f.EndAsync(run, "succeeded", "NO_REPLY");
            Assert.False((await f.TickAsync(late.AddMinutes(9))).Progressed);
            Assert.NotNull((await f.TickAsync(late.AddMinutes(17))).QueuedRunId);
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task ADueBeatWaitsForAFreePlaceAndBehindAQueuedRunAndIsThenOneBeat()
    {
        var f = await CreateAsync("room");
        try
        {
            var start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            await f.SaveAsync(f.Input(interval: 300), now: start);
            var due = start.AddMinutes(5);
            // No place: held, and not looked at again before the recheck.
            Assert.Equal(new CronSchedulerAction(true), await f.TickAsync(due, room: false));
            var job = await f.JobAsync();
            Assert.Equal((true, due + BackgroundProviderLoadGate.RecheckDelay), (job.Pending, job.Heartbeat!.HeldUntil));
            Assert.False((await f.TickAsync(due.AddSeconds(10))).Progressed);
            Assert.DoesNotContain(f.Owner, (await f.Jobs.ReadScheduleAsync(due.AddSeconds(10), TimeSpan.FromSeconds(5), Token)).DueOwners);
            Assert.Contains(f.Owner, (await f.Jobs.ReadScheduleAsync(due + BackgroundProviderLoadGate.RecheckDelay, TimeSpan.FromSeconds(5), Token)).DueOwners);

            // Held over two more beats: still one.
            for (var minute = 1; minute <= 11; minute++) await f.TickAsync(due.AddMinutes(minute), room: false);
            // A place is free, but someone's run waits for this provider: that one goes first.
            var conversation = await f.ConversationAsync();
            var waiting = Guid.NewGuid();
            await ExecuteAsync(f.Cs, "INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued')",
                ("run", waiting), ("owner", f.Owner), ("conversation", conversation));
            var action = await f.TickAsync(due.AddMinutes(12));
            Assert.Equal((true, (Guid?)null), (action.Progressed, action.QueuedRunId));
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='succeeded',started_at=created_at,completed_at=clock_timestamp() WHERE id=@run", ("run", waiting));

            Assert.NotNull((await f.TickAsync(due.AddMinutes(13))).QueuedRunId);
            job = await f.JobAsync();
            Assert.Equal((false, (DateTime?)null, due.AddMinutes(15)), (job.Pending, job.Heartbeat!.HeldUntil, job.NextRunAt));
            Assert.Equal("1", Assert.Single(await f.TextsAsync("SELECT count(*) FROM cron_job_runs WHERE cron_job_id=@job", ("job", job.Id))));
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    // What the worker asks before it takes any lock: a provider with every place taken has no room for a heartbeat.
    [PostgreSqlFact]
    public async Task AdmissionAsksOncePerProviderAndTheWorkersPlacesDecide()
    {
        var f = await CreateAsync("admission");
        try
        {
            var http = new TensorFoldServerStatsTests.Handler(_ => new(System.Net.HttpStatusCode.ServiceUnavailable));
            var stats = new TensorFoldServerStatsReader(http, NullLogger<TensorFoldServerStatsReader>.Instance);
            using var wake = new RunWorkerWakeSignal();
            var places = new RunProviderPlaces(f.Configuration, stats, new(new OpenAiCompatibleContextService(http)), new(http), wake,
                NullLogger<RunProviderPlaces>.Instance);
            var admission = new HeartbeatAdmission(f.Configuration, new ProviderRegistryStore(f.Configuration), places,
                new(stats, NullLogger<BackgroundProviderLoadGate>.Instance), NullLogger<HeartbeatAdmission>.Instance);
            var start = DateTime.UtcNow.AddDays(-1);
            var first = await f.SaveAsync(f.Input(), now: start);
            Assert.Empty(await admission.CheckDueAsync(f.Owner, start, Token));

            // A second agent's heartbeat at the same provider waits its turn: one is looked at in each sweep.
            var second = Guid.NewGuid();
            await ExecuteAsync(f.Cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Second','Prompt')", ("agent", second), ("owner", f.Owner));
            Assert.Equal(CronMutationStatus.Succeeded, (await f.Heartbeats.SaveAsync(f.Owner, second, f.Input(), null, start.AddMinutes(1), Token)).Status);
            Assert.Equal(KeyValuePair.Create(first.Id, true), Assert.Single(await admission.CheckDueAsync(f.Owner, DateTime.UtcNow, Token)));

            var taken = Enumerable.Range(0, places.PerProvider).Select(_ => places.Take(f.Provider, subagent: false)).ToArray();
            Assert.Equal(KeyValuePair.Create(first.Id, false), Assert.Single(await admission.CheckDueAsync(f.Owner, DateTime.UtcNow, Token)));
            foreach (var place in taken) place.Dispose();
            Assert.True((await admission.CheckDueAsync(f.Owner, DateTime.UtcNow, Token)).Single().Value);

            // The provider's Requests at once counts for a beat too: one run fills a provider that is to serve one.
            await ExecuteAsync(f.Cs, "UPDATE providers SET configuration=configuration || '{\"requestsAtOnce\":1}' WHERE id=@provider", ("provider", f.Provider.Id));
            using (places.Take(f.Provider, subagent: false))
                Assert.False((await admission.CheckDueAsync(f.Owner, DateTime.UtcNow, Token)).Single().Value);
            Assert.True((await admission.CheckDueAsync(f.Owner, DateTime.UtcNow, Token)).Single().Value);
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task ActiveHoursHoldAcrossADaylightSavingChangeAndADowntime()
    {
        var f = await CreateAsync("hours");
        try
        {
            // Weekdays 09:00 to 17:00 in New York; saved on Friday 6 March 2026 at 16:30 EST, before the change to EDT on Sunday.
            var hours = new ActiveHours(new(9, 0), new(17, 0), CronSchedule.Weekdays);
            var friday = new DateTime(2026, 3, 6, 21, 30, 0, DateTimeKind.Utc);
            var job = await f.SaveAsync(f.Input(hours: hours), now: friday);
            Assert.Equal(hours, job.Heartbeat!.Hours);
            var monday = new DateTime(2026, 3, 9, 13, 0, 0, DateTimeKind.Utc); // 09:00 EDT
            Assert.Equal(monday, job.NextRunAt);

            // Harness was down from Monday morning to Monday night: that beat is dropped, not run at night.
            var night = new DateTime(2026, 3, 10, 2, 0, 0, DateTimeKind.Utc);
            Assert.Equal(new CronSchedulerAction(true), await f.TickAsync(night));
            job = await f.JobAsync();
            Assert.Equal((false, monday.AddDays(1)), (job.Pending, job.NextRunAt));
            Assert.Null(job.LastRun);
            Assert.False((await f.TickAsync(night)).Progressed);
            // A beat that is held until its hours end is dropped the same way.
            Assert.True((await f.TickAsync(monday.AddDays(1), room: false)).Progressed);
            Assert.True((await f.TickAsync(monday.AddDays(1).AddHours(9), room: true)).Progressed);
            job = await f.JobAsync();
            Assert.Equal((false, (DateTime?)null, (CronRunRecord?)null), (job.Pending, job.Heartbeat!.HeldUntil, job.LastRun));
            // Asked for by hand it runs at any hour, and the schedule goes on.
            var next = job.NextRunAt;
            Assert.Equal(CronMutationStatus.Succeeded, (await f.Heartbeats.RunNowAsync(f.Owner, f.Agent, night, Token)).Status);
            Assert.Equal(next, (await f.JobAsync()).NextRunAt);
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task AQuietBeatNotifiesNobodyAReportOnceAndTheNextBeatKnowsOnlyTheLastReport()
    {
        var f = await CreateAsync("quiet");
        try
        {
            await f.SaveAsync(f.Input());
            var first = await f.BeatAsync("succeeded", " NO_REPLY\n");
            await f.DeliverAllAsync();
            Assert.Empty(await f.EventsAsync());
            Assert.Equal("nothing", (await f.JobAsync()).LastRun!.Delivery);

            var reporting = await f.BeatAsync("succeeded", "Build 7 failed: a missing package.");
            Assert.Equal(await f.PromptAsync(first), await f.PromptAsync(reporting));
            await f.DeliverAllAsync();
            await f.DeliverAllAsync();
            Assert.Equal(["turn_completed"], await f.EventsAsync());

            // The next beats are told of that report; later quiet ones and long ones do not make the prompt grow.
            for (var beat = 0; beat < 3; beat++)
            {
                var later = await f.PromptAsync(await f.BeatAsync("succeeded", "NO_REPLY"));
                Assert.StartsWith(await f.PromptAsync(first), later, StringComparison.Ordinal);
                Assert.EndsWith("It said:]\nBuild 7 failed: a missing package.", later, StringComparison.Ordinal);
            }
            await f.BeatAsync("succeeded", new string('x', 50_000));
            var bounded = await f.PromptAsync(await f.BeatAsync("succeeded", "NO_REPLY"));
            Assert.DoesNotContain("Build 7", bounded, StringComparison.Ordinal);
            Assert.InRange(bounded.Length, AgentHeartbeat.MaximumReportLength, AgentHeartbeat.MaximumReportLength + 1_500);
            // Every beat has a context of its own.
            Assert.Equal("0", Assert.Single(await f.TextsAsync("""
                SELECT count(*) FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id JOIN cron_jobs j ON j.conversation_id=r.conversation_id
                WHERE j.agent_id=@agent AND (s.kind<>'isolated' OR s.root_run_id<>r.id)
                """, ("agent", f.Agent))));

            // A save starts anew: the report may have been about something else, or not be meant for the new place.
            await f.SaveAsync(f.Input("Look at the mail."), (await f.JobAsync()).Revision);
            Assert.Equal("Look at the mail." + AgentHeartbeat.RunNote, await f.PromptAsync(await f.BeatAsync("succeeded", "NO_REPLY")));
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task FiveFailuresInARowSwitchItOffWithOneNotification()
    {
        var f = await CreateAsync("failures");
        try
        {
            await f.SaveAsync(f.Input());
            async Task FailAsync(int count)
            {
                for (var beat = 0; beat < count; beat++) { await f.BeatAsync("failed", null, "The provider refused the key."); await f.DeliverAllAsync(); }
            }
            await FailAsync(4);
            await f.BeatAsync("succeeded", "NO_REPLY");
            // One the user stopped neither counts nor breaks the series.
            await FailAsync(2);
            await f.BeatAsync("cancelled", null);
            await FailAsync(2);
            var job = await f.JobAsync();
            Assert.Null(job.PausedAt);
            Assert.Empty(await f.EventsAsync());

            await FailAsync(1);
            job = await f.JobAsync();
            Assert.NotNull(job.PausedAt);
            Assert.Equal("failures", job.Heartbeat!.PauseReason);
            Assert.Equal(["turn_failed"], await f.EventsAsync());
            // Off: nothing is due any more. By hand it can still be tried, and one more failure is not another notification.
            Assert.False((await f.TickAsync(DateTime.UtcNow.AddDays(1))).Progressed);
            await FailAsync(1);
            Assert.Equal(["turn_failed"], await f.EventsAsync());

            // Switched on again, it has five tries again.
            job = await f.SaveAsync(f.Input(), job.Revision);
            Assert.Equal((null, null), (job.PausedAt, job.Heartbeat!.PauseReason));
            await FailAsync(4);
            Assert.Null((await f.JobAsync()).PausedAt);
            // Should the delivery not have come to it, the scheduler switches it off before the next beat.
            await f.BeatAsync("failed", null, "The provider refused the key.");
            Assert.Equal(new CronSchedulerAction(true), await f.TickAsync(DateTime.UtcNow.AddHours(2)));
            Assert.NotNull((await f.JobAsync()).PausedAt);
            await f.DeliverAllAsync();
            Assert.Equal(["turn_failed", "turn_failed"], await f.EventsAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task AReportAppearsInTheChosenConversationAndOnlyAPlaceOfTheAgentsOwnIsAccepted()
    {
        var f = await CreateAsync("destination");
        try
        {
            var target = await f.ConversationAsync();
            var job = await f.SaveAsync(f.Input(conversation: target));
            Assert.Equal((target, "Planning"), (job.Heartbeat!.ConversationId!.Value, job.Origin!.Title));
            await f.BeatAsync("succeeded", "Build 7 failed.");
            await f.DeliverAllAsync();
            var notice = Assert.Single(await f.TextsAsync("SELECT content FROM messages WHERE conversation_id=@c AND role='user'", ("c", target)));
            Assert.StartsWith(AgentHeartbeat.NoticeHeader + "\nRan: ", notice, StringComparison.Ordinal);
            Assert.EndsWith("\n\nBuild 7 failed.", notice, StringComparison.Ordinal);
            // The notice's own turn notifies; the beat does not do it again.
            Assert.Equal([target.ToString()], await f.TextsAsync("SELECT conversation_id FROM user_notification_events WHERE owner_user_id=@owner", ("owner", f.Owner)));

            // Its own conversation, a scheduled job's and another agent's are no place for reports, nor is a stranger's.
            var revision = (await f.JobAsync()).Revision;
            var own = (await f.JobAsync()).ConversationId;
            foreach (var refused in new[] { own, Guid.NewGuid() })
                Assert.Equal((CronMutationStatus.Invalid, "conversation_unavailable"), Refusal(await f.Heartbeats.SaveAsync(f.Owner, f.Agent, f.Input(conversation: refused), revision, DateTime.UtcNow, Token)));
            Assert.Equal([target], (await f.Heartbeats.ReadAsync(f.Owner, f.Agent, Token))!.Conversations.Select(choice => choice.Id));

            // A beat that still runs when the place changes was not written for the new one: its report stays in Run history.
            Assert.Equal(CronMutationStatus.Succeeded, (await f.Heartbeats.RunNowAsync(f.Owner, f.Agent, DateTime.UtcNow, Token)).Status);
            var running = (await f.JobAsync()).LastRun!.Id;
            var other = await f.ConversationAsync("Other");
            await f.SaveAsync(f.Input(conversation: other), revision);
            await f.EndAsync(running, "succeeded", "Private to the first place.");
            await f.DeliverAllAsync();
            Assert.Empty(await f.TextsAsync("SELECT content FROM messages WHERE conversation_id=@c", ("c", other)));

            // A deleted place loses no report: it is in Run history, with a notification.
            await ExecuteAsync(f.Cs, "DELETE FROM conversations WHERE id=@c", ("c", other));
            var events = (await f.EventsAsync()).Length;
            await f.BeatAsync("succeeded", "Build 8 failed.");
            await f.DeliverAllAsync();
            Assert.Equal("unavailable", (await f.JobAsync()).LastRun!.Delivery);
            Assert.Equal(events + 1, (await f.EventsAsync()).Length);
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }

        static (CronMutationStatus, string?) Refusal(CronMutationResult result) => (result.Status, result.Code);
    }

    [PostgreSqlFact]
    public async Task OnlyItsOwnSettingsChangeAHeartbeatAndAccountsAreApart()
    {
        var f = await CreateAsync("owner");
        var stranger = await CreateAsync("stranger");
        try
        {
            var job = await f.SaveAsync(f.Input(enabled: false));
            Assert.NotNull(job.PausedAt);
            // One per agent; a second first save, or one from an old page, is refused.
            Assert.Equal(CronMutationStatus.Conflict, (await f.Heartbeats.SaveAsync(f.Owner, f.Agent, f.Input(), null, DateTime.UtcNow, Token)).Status);
            Assert.Equal(CronMutationStatus.Conflict, (await f.Heartbeats.SaveAsync(f.Owner, f.Agent, f.Input(), job.Revision + 1, DateTime.UtcNow, Token)).Status);

            var input = new CronJobInput("Something else.", 60, 60, false, false, f.Provider, f.Provider.Model, null);
            Assert.Equal(CronMutationStatus.Heartbeat, (await f.Jobs.UpdateAsync(f.Owner, job.Id, job.Revision, input, DateTime.UtcNow, Token)).Status);
            Assert.Equal(CronMutationStatus.Heartbeat, await f.Jobs.DeleteAsync(f.Owner, job.Id, Token));
            Assert.Equal(CronMutationStatus.Heartbeat, await f.Jobs.SetPausedAsync(f.Owner, job.Id, false, DateTime.UtcNow, Token));
            Assert.Equal(CronMutationStatus.Heartbeat, await f.Jobs.RunNowAsync(f.Owner, job.Id, DateTime.UtcNow, Token));
            Assert.Equal(job.Revision, (await f.JobAsync()).Revision);

            Assert.Null(await stranger.Heartbeats.ReadAsync(stranger.Owner, f.Agent, Token));
            Assert.Equal(CronMutationStatus.NotFound, (await stranger.Heartbeats.SaveAsync(stranger.Owner, f.Agent, stranger.Input(), job.Revision, DateTime.UtcNow, Token)).Status);
            Assert.Equal(CronMutationStatus.NotFound, (await stranger.Heartbeats.RunNowAsync(stranger.Owner, f.Agent, DateTime.UtcNow, Token)).Status);
            // Neither can one account's conversation take another's reports.
            var foreign = await f.ConversationAsync();
            Assert.Equal(CronMutationStatus.Invalid, (await stranger.Heartbeats.SaveAsync(stranger.Owner, stranger.Agent, stranger.Input(conversation: foreign), null, DateTime.UtcNow, Token)).Status);

            // Off, it can still be run by hand.
            Assert.Equal(CronMutationStatus.Succeeded, (await f.Heartbeats.RunNowAsync(f.Owner, f.Agent, DateTime.UtcNow, Token)).Status);
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner, stranger.Owner); }
    }

    [PostgreSqlFact]
    public async Task OldBeatsAreRemovedButNotTheLastReport()
    {
        var f = await CreateAsync("old");
        try
        {
            await f.SaveAsync(f.Input());
            var report = await f.BeatAsync("succeeded", "Build 7 failed.");
            for (var beat = 0; beat < 3; beat++) await f.BeatAsync("succeeded", "NO_REPLY");
            await f.DeliverAllAsync();
            await ExecuteAsync(f.Cs, """
                UPDATE runs SET created_at=created_at-interval '40 days',started_at=started_at-interval '40 days',completed_at=completed_at-interval '40 days'
                WHERE owner_user_id=@owner
                """, ("owner", f.Owner));
            var recent = await f.BeatAsync("succeeded", "NO_REPLY");
            var ordinary = await f.ConversationAsync();
            await ExecuteAsync(f.Cs, """
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at,completed_at)
                VALUES(gen_random_uuid(),@owner,@conversation,'succeeded',now()-interval '90 days',now()-interval '90 days',now()-interval '90 days')
                """, ("owner", f.Owner), ("conversation", ordinary));
            var cutoff = DateTime.UtcNow.AddDays(-AgentHeartbeat.RunRetentionDays);
            Assert.Equal(2, await HeartbeatStore.RemoveOldBeatsAsync(f.Cs, f.Owner, cutoff, 2, Token));
            Assert.Equal(1, await HeartbeatStore.RemoveOldBeatsAsync(f.Cs, f.Owner, cutoff, 2, Token));
            Assert.Equal(0, await HeartbeatStore.RemoveOldBeatsAsync(f.Cs, f.Owner, cutoff, 2, Token));
            var conversation = (await f.JobAsync()).ConversationId;
            Assert.Equal(new[] { report, recent }.Select(id => id.ToString()).Order(), (await f.TextsAsync("SELECT id FROM runs WHERE conversation_id=@c", ("c", conversation))).Order());
            Assert.Equal("4", Assert.Single(await f.TextsAsync("SELECT count(*) FROM messages WHERE conversation_id=@c", ("c", conversation))));
            Assert.Single(await f.TextsAsync("SELECT id FROM runs WHERE conversation_id=@c", ("c", ordinary)));
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryJobAndIsTheSameWhenRepeated()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"heartbeat-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, Token)).Id;
        var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner, Token))!;
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Agent','Prompt')", ("agent", agent), ("owner", owner));
        var jobs = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(),
            new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), NullLogger<ConversationDeletionSettlement>.Instance), NewYork);
        var job = (await jobs.CreateAsync(owner, agent, new("Check the mail.", 3_600, 60, false, false, provider, provider.Model, null), DateTime.UtcNow, Token)).Job!;
        var fresh = await CatalogAsync(cs);

        await ExecuteAsync(cs, SchemaSixtyTwoRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyTwoRestore.Sql);
        Assert.Equal(62, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, Token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(fresh, await CatalogAsync(cs));
        }
        var kept = Assert.Single((await jobs.ListAsync(owner, agent, Token))!);
        Assert.Equal((job.Id, job.Revision, job.NextRunAt, null), (kept.Id, kept.Revision, kept.NextRunAt, kept.Heartbeat));
        // An ordinary job has no active hours, and an agent has one heartbeat.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, "UPDATE cron_jobs SET active_days=1"));
    }

    // Dreaming, skill learning and the semantic index each spend model calls on what they read.
    [PostgreSqlFact]
    public async Task ABeatIsNoMaterialForBackgroundLearning()
    {
        var f = await CreateAsync("learning");
        try
        {
            await f.SaveAsync(f.Input());
            await f.BeatAsync("succeeded", "Build 7 failed.");
            var ordinary = await f.ConversationAsync();
            await ExecuteAsync(f.Cs, "INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'user','I like tea.')",
                ("owner", f.Owner), ("conversation", ordinary));
            Assert.Equal([ordinary.ToString()], await f.TextsAsync($"""
                SELECT DISTINCT m.conversation_id FROM messages m LEFT JOIN runs r ON r.id=m.run_id
                WHERE m.owner_user_id=@owner AND {MemoryMaintenanceStore.DreamMessageEligibleSql("m", "r", "'infinity'::timestamptz")}
                """, ("owner", f.Owner)));
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }
}
