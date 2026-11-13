using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    /// <summary>Dreaming's daily schedule on local days of the store's clock, here America/Chicago with its
    /// daylight-saving transitions: one run per conversation per local day, at the first scheduling pass
    /// after local midnight, never later that day and never twice.</summary>
    public sealed class MemoryDreamDaySchedulePostgreSqlCases
    {
        private static DateTime Utc(string value) =>
            DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

        private sealed record Scope(string ConnectionString, Guid Owner, Guid Agent, Guid Conversation);

        private static async Task<Scope> CreateScopeAsync(string name)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"{name}-{Guid.NewGuid():N}", name));
            var scope = new Scope(connectionString, owner.Id, Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(scope, """
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'day', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'day');
                """);
            return scope;
        }

        private static async Task ExecuteAsync(Scope scope, string sql, DateTime? at = null)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", scope.Owner);
            command.Parameters.AddWithValue("agent", scope.Agent);
            command.Parameters.AddWithValue("conversation", scope.Conversation);
            if (at is { } value) command.Parameters.AddWithValue("at", value);
            await command.ExecuteNonQueryAsync();
        }

        // A run-less user message is complete when written: Dream evidence at the next local midnight.
        private static Task AddMessageAsync(Scope scope, string createdAt) => ExecuteAsync(scope, """
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            VALUES (gen_random_uuid(), @owner, @conversation, 'user', 'A durable fact.', @at);
            """, Utc(createdAt));

        private static Task SettleAsync(Scope scope, string status, string completedAt) => ExecuteAsync(scope, $"""
            UPDATE memory_maintenance_runs
            SET status='{status}', completed_at=@at, updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND kind='dream' AND status IN ('pending','processing');
            """, Utc(completedAt));

        private static async Task<List<(DateTime Cutoff, string Status)>> DreamRunsAsync(Scope scope)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT cutoff_at, status FROM memory_maintenance_runs
                WHERE owner_user_id=@owner AND conversation_id=@conversation AND kind='dream'
                ORDER BY cutoff_at;
                """, connection);
            command.Parameters.AddWithValue("owner", scope.Owner);
            command.Parameters.AddWithValue("conversation", scope.Conversation);
            var runs = new List<(DateTime, string)>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) runs.Add((reader.GetDateTime(0), reader.GetString(1)));
            return runs;
        }

        private static async Task<IReadOnlyList<DateTime>> PassAsync(
            Scope scope, MaintenanceTestClock clock, MemoryMaintenanceStore store, string now)
        {
            clock.Now = new DateTimeOffset(Utc(now));
            await store.EnsureDueRunsAsync();
            return [.. (await DreamRunsAsync(scope)).Select(run => run.Cutoff)];
        }

        [PostgreSqlFact]
        public async Task DreamStartsAtLocalMidnightAcrossTheShortDaylightSavingDayAndCatchesUpOnce()
        {
            var scope = await CreateScopeAsync("dream-day-spring");
            var clock = MaintenanceTestClock.Manual("America/Chicago", default);
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            try
            {
                // Written 7 March 15:00 CST: finished after that day's start, so not that day's evidence.
                await AddMessageAsync(scope, "2026-03-07T21:00:00Z");
                Assert.Empty(await PassAsync(scope, clock, store, "2026-03-07T22:00:00Z"));
                // Evidence is judged at the day's start: no run at 23:59, however long the message has been written.
                Assert.Empty(await PassAsync(scope, clock, store, "2026-03-08T05:59:00Z"));

                // 8 March 00:00:30 CST: the first pass of the day runs it, cut off at local midnight.
                Assert.Equal([Utc("2026-03-08T06:00:00Z")], await PassAsync(scope, clock, store, "2026-03-08T06:00:30Z"));
                Assert.Single(await PassAsync(scope, clock, store, "2026-03-08T06:01:30Z"));
                await SettleAsync(scope, "succeeded", "2026-03-08T06:10:00Z");
                // The message is still undreamed (the run was settled without work), so it stays due;
                // later that local day (23:30 CDT) it still gets no second run.
                Assert.Single(await PassAsync(scope, clock, store, "2026-03-09T04:30:00Z"));

                // 9 March 00:00:10 CDT, 23 hours after the previous cutoff: the next run.
                Assert.Equal([Utc("2026-03-08T06:00:00Z"), Utc("2026-03-09T05:00:00Z")],
                    await PassAsync(scope, clock, store, "2026-03-09T05:00:10Z"));
                await SettleAsync(scope, "succeeded", "2026-03-09T05:20:00Z");

                // Down from then until 12 March 10:00 CDT: one catch-up run for the current day only.
                var afterDowntime = await PassAsync(scope, clock, store, "2026-03-12T15:00:00Z");
                Assert.Equal(Utc("2026-03-12T05:00:00Z"), afterDowntime[^1]);
                Assert.Equal(3, afterDowntime.Count);
                Assert.Equal(3, (await PassAsync(scope, clock, store, "2026-03-12T15:01:00Z")).Count);
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        [PostgreSqlFact]
        public async Task DreamWaitsThroughTheLongDaylightSavingDayAndAFailureWaitsForTheNextDay()
        {
            var scope = await CreateScopeAsync("dream-day-fall");
            var clock = MaintenanceTestClock.Manual("America/Chicago", default);
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            try
            {
                await AddMessageAsync(scope, "2026-10-30T12:00:00Z");
                // 1 November 00:00 CDT.
                Assert.Equal([Utc("2026-11-01T05:00:00Z")], await PassAsync(scope, clock, store, "2026-11-01T05:00:10Z"));
                await SettleAsync(scope, "succeeded", "2026-11-01T05:30:00Z");
                // 1 November 23:30 CST is 24.5 hours later but still the same 25-hour local day.
                Assert.Single(await PassAsync(scope, clock, store, "2026-11-02T05:30:00Z"));
                // 2 November 00:00 CST.
                Assert.Equal(Utc("2026-11-02T06:00:00Z"), (await PassAsync(scope, clock, store, "2026-11-02T06:00:10Z"))[^1]);

                // That run spills past the next midnight and fails there (3 November 00:30 CST):
                // the failure holds the conversation until the following local midnight.
                await SettleAsync(scope, "failed", "2026-11-03T06:30:00Z");
                Assert.Equal(2, (await PassAsync(scope, clock, store, "2026-11-03T07:00:00Z")).Count);
                Assert.Equal(2, (await PassAsync(scope, clock, store, "2026-11-04T05:59:00Z")).Count);
                Assert.Equal(Utc("2026-11-04T06:00:00Z"), (await PassAsync(scope, clock, store, "2026-11-04T06:00:10Z"))[^1]);
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        // Maintenance status tells the owner when a conversation is next dreamed and why not sooner
        // (MemoryDreamForecast). Its answer must be the run the scheduler then creates, at each step.
        [PostgreSqlFact]
        public async Task TheStatusForecastNamesTheRunTheSchedulerCreates()
        {
            var scope = await CreateScopeAsync("dream-day-forecast");
            var clock = MaintenanceTestClock.Manual("America/Chicago", default);
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            async Task<(MemoryMaintenanceStore.DreamTranscriptStatus Transcript, MemoryDreamForecast.Forecast Forecast)> ForecastAsync(string now)
            {
                clock.Now = new DateTimeOffset(Utc(now));
                var transcript = Assert.Single((await store.GetStatusAsync(scope.Owner, scope.Agent)).Transcripts);
                return (transcript, store.DreamForecast(transcript));
            }
            try
            {
                // Written 7 March 15:00 CST, after that day's start: dreamed at 8 March 00:00 CST (no message age).
                await AddMessageAsync(scope, "2026-03-07T21:00:00Z");
                var fresh = await ForecastAsync("2026-03-07T22:00:00Z");
                Assert.Equal(1, fresh.Transcript.NewMessages);
                Assert.Equal(Utc("2026-03-07T21:00:00Z"), fresh.Transcript.NewMessagesEligibleAt);
                Assert.Equal(new(MemoryDreamForecast.NextMidnight, Utc("2026-03-08T06:00:00Z")), fresh.Forecast);
                Assert.Empty(await PassAsync(scope, clock, store, "2026-03-07T22:00:00Z"));

                // Evidence is judged at the day's start: still the next midnight just before it.
                Assert.Equal(new(MemoryDreamForecast.NextMidnight, Utc("2026-03-08T06:00:00Z")),
                    (await ForecastAsync("2026-03-08T05:59:00Z")).Forecast);
                Assert.Empty(await PassAsync(scope, clock, store, "2026-03-08T05:59:00Z"));

                // After midnight and before the scheduling scan: due; the scan creates the forecast run.
                Assert.Equal(new(MemoryDreamForecast.Due, null), (await ForecastAsync("2026-03-08T06:00:10Z")).Forecast);
                Assert.Equal([Utc("2026-03-08T06:00:00Z")], await PassAsync(scope, clock, store, "2026-03-08T06:00:30Z"));
                Assert.Equal(new(MemoryDreamForecast.Queued, null), (await ForecastAsync("2026-03-08T06:01:00Z")).Forecast);

                // A failure waits for the next local midnight, 23 hours later across the daylight-saving change.
                await SettleAsync(scope, "failed", "2026-03-08T06:10:00Z");
                var failed = await ForecastAsync("2026-03-08T12:00:00Z");
                Assert.Equal("failed", failed.Transcript.LastRunStatus);
                Assert.Equal(new(MemoryDreamForecast.AfterFailure, Utc("2026-03-09T05:00:00Z")), failed.Forecast);
                Assert.Single(await PassAsync(scope, clock, store, "2026-03-09T04:59:00Z"));
                Assert.Equal(Utc("2026-03-09T05:00:00Z"), (await PassAsync(scope, clock, store, "2026-03-09T05:00:10Z"))[^1]);

                // A succeeded run that left the message undreamed: it is assessed again at the next midnight.
                await SettleAsync(scope, "succeeded", "2026-03-09T05:20:00Z");
                Assert.Equal(new(MemoryDreamForecast.NextMidnight, Utc("2026-03-10T05:00:00Z")),
                    (await ForecastAsync("2026-03-09T12:00:00Z")).Forecast);
                Assert.Equal(2, (await PassAsync(scope, clock, store, "2026-03-10T04:59:00Z")).Count);
                Assert.Equal(Utc("2026-03-10T05:00:00Z"), (await PassAsync(scope, clock, store, "2026-03-10T05:00:10Z"))[^1]);
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        // The status reads each conversation's backlog, its not-yet-reviewed part and the agent's total in one
        // pass over the messages: a reviewed message is not backlog, a message on an open page is backlog but
        // not new, and a conversation is listed for backlog, an open page or an active run.
        [PostgreSqlFact]
        public async Task TheStatusCountsBacklogAndNewMessagesPerConversationAndInTotal()
        {
            var scope = await CreateScopeAsync("dream-day-counts");
            var clock = MaintenanceTestClock.Manual("America/Chicago", new DateTimeOffset(Utc("2026-07-10T15:00:00Z")));
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            Guid reviewed = Guid.NewGuid(), paged = Guid.NewGuid(), fresh = Guid.NewGuid(), young = Guid.NewGuid();
            Guid done = Guid.NewGuid(), doneMessage = Guid.NewGuid(), queued = Guid.NewGuid(), idle = Guid.NewGuid();
            Guid run = Guid.NewGuid(), closedPage = Guid.NewGuid(), openPage = Guid.NewGuid(), donePage = Guid.NewGuid(), queuedRun = Guid.NewGuid();
            try
            {
                await using (var connection = new NpgsqlConnection(scope.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES
                            (@done, @owner, @agent, 'done'), (@queued, @owner, @agent, 'queued'), (@idle, @owner, @agent, 'idle');
                        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at) VALUES
                            (@reviewed, @owner, @conversation, 'user', 'Reviewed three times.', '2026-07-01T00:00:00Z'),
                            (@paged, @owner, @conversation, 'assistant', 'On an open page.', '2026-07-02T00:00:00Z'),
                            (@fresh, @owner, @conversation, 'user', 'New and old enough.', '2026-07-08T00:00:00Z'),
                            (@young, @owner, @conversation, 'user', 'New and young.', '2026-07-10T14:00:00Z'),
                            (@done_message, @owner, @done, 'user', 'Reviewed three times.', '2026-07-01T00:00:00Z');
                        INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at,
                            completed_at, created_at, updated_at) VALUES
                            (@run, @owner, @agent, @conversation, 'dream', 'succeeded', '2026-07-09T05:00:00Z',
                             '2026-07-09T05:10:00Z', '2026-07-09T05:00:00Z', '2026-07-09T05:10:00Z');
                        INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at)
                        VALUES (@queued_run, @owner, @agent, @queued, 'dream', 'pending', '2026-07-10T05:00:00Z');
                        INSERT INTO memory_dream_pages (id, owner_user_id, agent_id, conversation_id, current_stage,
                            stage_one_completed_at, stage_two_completed_at, stage_three_completed_at, completed_at, available_at) VALUES
                            (@closed_page, @owner, @agent, @conversation, 3, '2026-07-07T05:10:00Z', '2026-07-08T05:10:00Z', '2026-07-09T05:10:00Z', '2026-07-09T05:10:00Z', '2026-07-09T05:00:00Z'),
                            (@done_page, @owner, @agent, @done, 3, '2026-07-07T05:10:00Z', '2026-07-08T05:10:00Z', '2026-07-09T05:10:00Z', '2026-07-09T05:10:00Z', '2026-07-09T05:00:00Z'),
                            (@open_page, @owner, @agent, @conversation, 2, '2026-07-09T05:10:00Z', NULL, NULL, NULL, '2026-07-11T05:00:00Z');
                        INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id) VALUES
                            (@closed_page, 0, @reviewed), (@open_page, 0, @paged), (@done_page, 0, @done_message);
                        INSERT INTO memory_dream_receipts (source_message_id, owner_user_id, agent_id, maintenance_run_id,
                            outcome, content_hash, projection_version, stage, page_id)
                        SELECT message.id, @owner, @agent, @run, 'processed', sha256(convert_to(message.content, 'UTF8')), @projection,
                               stage.number, CASE message.id WHEN @reviewed THEN @closed_page WHEN @paged THEN @open_page ELSE @done_page END
                        FROM messages message CROSS JOIN (VALUES (1), (2), (3)) stage(number)
                        WHERE message.id IN (@reviewed, @done_message) OR (message.id=@paged AND stage.number=1);
                        """, connection);
                    foreach (var (name, value) in new (string, Guid)[]
                    {
                        ("owner", scope.Owner), ("agent", scope.Agent), ("conversation", scope.Conversation), ("done", done), ("queued", queued),
                        ("idle", idle), ("reviewed", reviewed), ("paged", paged), ("fresh", fresh), ("young", young), ("done_message", doneMessage),
                        ("run", run), ("queued_run", queuedRun), ("closed_page", closedPage), ("open_page", openPage), ("done_page", donePage),
                    }) seed.Parameters.AddWithValue(name, value);
                    seed.Parameters.AddWithValue("projection", AttachmentIndexProjection.Version);
                    await seed.ExecuteNonQueryAsync();
                }

                var status = await store.GetStatusAsync(scope.Owner, scope.Agent);
                // The paged, the old-enough and the young message; the reviewed ones and the empty conversations add none.
                Assert.Equal(3, status.DreamBacklog);
                Assert.Equal(["day", "queued"], status.Transcripts.Select(transcript => transcript.Title));
                var working = status.Transcripts[0];
                Assert.Equal((3L, 2L, 1L), (working.BacklogMessages, working.NewMessages, working.OpenPages));
                // The first new message is evidence from its turn's end (8 July 00:00 UTC): no message age.
                Assert.Equal(Utc("2026-07-08T00:00:00Z"), working.NewMessagesEligibleAt);
                Assert.Equal(("succeeded", Utc("2026-07-09T05:10:00Z")), (working.LastRunStatus, working.LastRunAt));
                // The 9 July run left it unreviewed, so the 10 July scan owes the conversation a run.
                Assert.Equal(new(MemoryDreamForecast.Due, null), store.DreamForecast(working));
                var waiting = status.Transcripts[1];
                Assert.Equal((0L, 0L, "pending"), (waiting.BacklogMessages, waiting.NewMessages, waiting.ActiveStatus));
                Assert.Equal(new(MemoryDreamForecast.Queued, null), store.DreamForecast(waiting));
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        // A reviewed page waits a night for its next review; a running run is reported as such.
        [Fact]
        public void TheForecastExplainsPagesAndActiveRuns()
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
            var now = Utc("2026-07-10T15:00:00Z");
            MemoryMaintenanceStore.DreamTranscriptStatus Transcript(DateTime? pageAt, string? active = null, DateTime? assessed = null) =>
                new(Guid.NewGuid(), "t", 3, pageAt is null ? 0 : 1, 0, pageAt is null ? 0 : 1, 0, pageAt, null, active,
                    LastAssessmentAt: assessed);
            // Stage one finished in the run cut off at 10 July 00:00 CDT: stage two is due at 11 July 00:00 CDT.
            Assert.Equal(new(MemoryDreamForecast.NextStage, Utc("2026-07-11T05:00:00Z")),
                MemoryDreamForecast.For(Transcript(Utc("2026-07-11T05:00:00Z"), assessed: Utc("2026-07-10T05:00:00Z")), now, zone));
            // A page due at an odd time of day (the former rolling schedule) waits for the first midnight after it.
            Assert.Equal(new(MemoryDreamForecast.NextStage, Utc("2026-07-11T05:00:00Z")),
                MemoryDreamForecast.For(Transcript(Utc("2026-07-10T19:30:00Z")), now, zone));
            Assert.Equal(new(MemoryDreamForecast.Running, null), MemoryDreamForecast.For(Transcript(now, "processing"), now, zone));
            Assert.Equal(new(MemoryDreamForecast.None, null), MemoryDreamForecast.For(Transcript(null), now, zone));
        }

        // A run still pending or processing at midnight holds that day's run until it finishes; then the
        // day's run follows at the next scan, cut off at that day's start, and only once.
        [PostgreSqlFact]
        public async Task ARunActiveAcrossMidnightIsFollowedByThatDaysRunOnce()
        {
            var scope = await CreateScopeAsync("dream-day-spill");
            var clock = MaintenanceTestClock.Manual("America/Chicago", default);
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            try
            {
                await AddMessageAsync(scope, "2026-07-10T12:00:00Z");
                Assert.Equal([Utc("2026-07-12T05:00:00Z")], await PassAsync(scope, clock, store, "2026-07-12T05:00:10Z"));
                // Still pending at 13 July 00:00 CDT.
                Assert.Single(await PassAsync(scope, clock, store, "2026-07-13T05:00:10Z"));
                await SettleAsync(scope, "succeeded", "2026-07-13T05:40:00Z");
                Assert.Equal([Utc("2026-07-12T05:00:00Z"), Utc("2026-07-13T05:00:00Z")],
                    await PassAsync(scope, clock, store, "2026-07-13T05:41:00Z"));
                Assert.Equal(2, (await PassAsync(scope, clock, store, "2026-07-13T05:42:00Z")).Count);
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        // State written by the rolling 24-hour schedule (cutoff 8 July 19:30 CDT): its legacy stage-one receipt
        // is due in the catch-up run the deploy scan creates (cut off at 9 July 00:00 CDT); its stage-two page,
        // due at the old cutoff plus 24 hours, waits for the first midnight after that and is then loaded.
        [PostgreSqlFact]
        public async Task RollingScheduleStateBecomesDueAtLocalMidnights()
        {
            var scope = await CreateScopeAsync("dream-day-transition");
            var clock = MaintenanceTestClock.Manual("America/Chicago", default);
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            Guid legacyMessage = Guid.NewGuid(), pageMessage = Guid.NewGuid(), page = Guid.NewGuid();
            try
            {
                await using (var connection = new NpgsqlConnection(scope.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                        VALUES (@legacy_message, @owner, @conversation, 'user', 'A fact dreamed once.', '2026-07-01T00:00:00Z'),
                               (@page_message, @owner, @conversation, 'user', 'A fact on a page.', '2026-07-01T01:00:00Z');
                        INSERT INTO memory_maintenance_runs (
                            id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at,
                            completed_at, created_at, updated_at)
                        VALUES (@run, @owner, @agent, @conversation, 'dream', 'succeeded', '2026-07-09T00:30:00Z',
                            '2026-07-09T00:50:00Z', '2026-07-09T00:30:00Z', '2026-07-09T00:50:00Z');
                        INSERT INTO memory_dream_receipts (
                            source_message_id, owner_user_id, agent_id, maintenance_run_id,
                            outcome, content_hash, projection_version, stage, created_at)
                        SELECT id, @owner, @agent, @run, 'processed',
                            sha256(convert_to(content, 'UTF8')), @projection, 1, '2026-07-09T00:40:00Z'
                        FROM messages WHERE id=@legacy_message;
                        INSERT INTO memory_dream_pages (
                            id, owner_user_id, agent_id, conversation_id, current_stage,
                            stage_one_completed_at, available_at)
                        VALUES (@page, @owner, @agent, @conversation, 2, '2026-07-09T00:45:00Z', '2026-07-10T00:30:00Z');
                        INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id)
                        VALUES (@page, 0, @page_message);
                        """, connection);
                    seed.Parameters.AddWithValue("owner", scope.Owner);
                    seed.Parameters.AddWithValue("agent", scope.Agent);
                    seed.Parameters.AddWithValue("conversation", scope.Conversation);
                    seed.Parameters.AddWithValue("legacy_message", legacyMessage);
                    seed.Parameters.AddWithValue("page_message", pageMessage);
                    seed.Parameters.AddWithValue("page", page);
                    seed.Parameters.AddWithValue("run", Guid.NewGuid());
                    seed.Parameters.AddWithValue("projection", AttachmentIndexProjection.Version);
                    await seed.ExecuteNonQueryAsync();
                }

                async Task<MemoryMaintenanceStore.MaintenanceRun> ClaimDreamAsync()
                {
                    while (true)
                    {
                        var claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                        if (claimed.Kind == MemoryMaintenanceStore.MaintenanceKind.Dream) return claimed;
                        Assert.True(await store.CompleteAsync(claimed));
                    }
                }

                // Deployed 9 July 14:00 CDT: one catch-up run for the day that has started.
                Assert.Equal(Utc("2026-07-09T05:00:00Z"), (await PassAsync(scope, clock, store, "2026-07-09T19:00:00Z"))[^1]);
                var catchUp = await ClaimDreamAsync();
                var legacy = await store.LoadDreamMessageBatchAsync(catchUp, 10, legacyStageOne: true);
                Assert.Equal([legacyMessage], legacy.Messages.Select(message => message.Id));
                Assert.Null(await store.LoadDueDreamPageAsync(catchUp));
                Assert.True(await store.CompleteAsync(catchUp));

                // The page came due at 19:30 that evening; it waits for midnight, then is loaded.
                Assert.Equal(2, (await PassAsync(scope, clock, store, "2026-07-10T01:00:00Z")).Count);
                Assert.Equal(Utc("2026-07-10T05:00:00Z"), (await PassAsync(scope, clock, store, "2026-07-10T05:00:10Z"))[^1]);
                var midnight = await ClaimDreamAsync();
                var due = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(midnight));
                Assert.Equal((page, 2), (due.Id, due.Stage));
                Assert.True(await store.CompleteAsync(midnight));
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        // Messages written with the same timestamp (the column default is clock_timestamp(), so only
        // explicit writes tie) are dreamed in the transcript's own order, (created_at, id), as the run
        // context loaders read it (ConversationContextService), every time.
        [PostgreSqlFact]
        public async Task DreamBatchesFollowTranscriptOrderWhenTimestampsTie()
        {
            var scope = await CreateScopeAsync("dream-order-tie");
            var clock = MaintenanceTestClock.Manual("America/Chicago", default);
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            try
            {
                for (var index = 0; index < 6; index++) await AddMessageAsync(scope, "2026-07-01T12:00:00Z");
                Assert.Single(await PassAsync(scope, clock, store, "2026-07-03T05:00:10Z"));
                MemoryMaintenanceStore.MaintenanceRun run;
                while ((run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync())).ConversationId != scope.Conversation)
                    Assert.True(await store.CompleteAsync(run));
                var transcript = new List<Guid>();
                await using (var connection = new NpgsqlConnection(scope.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT id FROM messages WHERE conversation_id=@conversation ORDER BY created_at, id;
                        """, connection);
                    command.Parameters.AddWithValue("conversation", scope.Conversation);
                    await using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) transcript.Add(reader.GetGuid(0));
                }
                Assert.Equal(6, transcript.Count);
                Assert.Equal(transcript, (await store.LoadDreamMessageBatchAsync(run, 10)).Messages.Select(message => message.Id));
                // Paged in twos with the (created_at, id) cursor, the same order without loss or repetition.
                var paged = new List<Guid>();
                MemoryMaintenanceStore.DreamMessageBatch batch;
                do
                {
                    batch = await store.LoadDreamMessageBatchAsync(run, 2,
                        paged.Count == 0 ? null : Utc("2026-07-01T12:00:00Z"), paged.Count == 0 ? null : paged[^1]);
                    paged.AddRange(batch.Messages.Select(message => message.Id));
                } while (batch.HasMore);
                Assert.Equal(transcript, paged);
                Assert.True(await store.CompleteAsync(run));
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }

        // Consolidation keeps the same daily cycle: one window per local day, opened at its first
        // pass, even when the previous day's window finished after midnight.
        [PostgreSqlFact]
        public async Task ConsolidationOpensOneWindowPerLocalDay()
        {
            var scope = await CreateScopeAsync("consolidation-day");
            var clock = MaintenanceTestClock.Shared;
            var store = new MemoryMaintenanceStore(scope.ConnectionString, clock);
            async Task<long> WindowsAsync()
            {
                await using var connection = new NpgsqlConnection(scope.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT count(*) FROM memory_maintenance_runs WHERE owner_user_id=@owner AND kind='consolidate';
                    """, connection);
                command.Parameters.AddWithValue("owner", scope.Owner);
                return (long)(await command.ExecuteScalarAsync())!;
            }
            try
            {
                await store.EnsureDueRunsAsync();
                Assert.Equal(1L, await WindowsAsync());
                await ExecuteAsync(scope, """
                    UPDATE memory_maintenance_runs SET status='succeeded', completed_at=clock_timestamp(),
                        updated_at=clock_timestamp(), consolidation_complete=TRUE
                    WHERE owner_user_id=@owner AND kind='consolidate';
                    """);
                // Today's window is done: none until the next local day.
                await store.EnsureDueRunsAsync();
                Assert.Equal(1L, await WindowsAsync());

                // Yesterday's window that finished today does not hold today's.
                await ExecuteAsync(scope, """
                    UPDATE memory_maintenance_runs SET created_at=@at - interval '1 minute'
                    WHERE owner_user_id=@owner AND kind='consolidate';
                    """, clock.DayStart);
                await store.EnsureDueRunsAsync();
                Assert.Equal(2L, await WindowsAsync());

                // A window that failed today holds the next one until the next local day.
                await ExecuteAsync(scope, """
                    UPDATE memory_maintenance_runs SET status='failed', completed_at=clock_timestamp(),
                        updated_at=clock_timestamp(), created_at=@at - interval '1 minute'
                    WHERE owner_user_id=@owner AND kind='consolidate';
                    """, clock.DayStart);
                await store.EnsureDueRunsAsync();
                Assert.Equal(2L, await WindowsAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(scope.ConnectionString, scope.Owner); }
        }
    }
}
