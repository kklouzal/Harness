using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    /// <summary>Dreaming's stage 4 (DreamSkillStage, schema 30) and the schedule that came with it: a page continues from
    /// stage 3 to the skill stage only while skill learning is on, the conversation may be learned from and a window
    /// holding its messages was skipped by the evidence gate or is undecided; the stage decides Run, Skip or Wait once as
    /// it starts, writes no memory, and marks the skipped windows it flags for one-per-scope promotion. Full pages are
    /// dreamed at midnight; a conversation's partial tail only once it has been idle.</summary>
    public sealed class MemoryDreamSkillStagePostgreSqlCases
    {
        private const string Taught = "From now on, outline a scene in three beats before writing it, then check each beat against the brief.";

        private sealed record Scene(string ConnectionString, IConfiguration Configuration, Guid Owner, Guid Agent,
            Guid Conversation, Guid User, Guid Assistant, Guid Window, SkillStore Catalog, SkillLearningStore Learning) : IAsyncDisposable
        {
            internal async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
            {
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand(sql, connection);
                Bind(command, parameters);
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
            {
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand(sql, connection);
                Bind(command, parameters);
                return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
            }

            private void Bind(NpgsqlCommand command, (string Name, object Value)[] parameters)
            {
                command.Parameters.AddWithValue("owner", Owner);
                command.Parameters.AddWithValue("agent", Agent);
                command.Parameters.AddWithValue("conversation", Conversation);
                command.Parameters.AddWithValue("window", Window);
                command.Parameters.AddWithValue("day_start", MaintenanceTestClock.Shared.DayStart);
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            }

            // Another skill-learning window of the conversation's ordinary scope, holding the given messages.
            internal async Task<Guid> AddWindowAsync(string stage, string? flag, DateTime createdAt, params Guid[] messages)
            {
                var id = Guid.NewGuid();
                var state = JsonSerializer.Serialize(new SkillLearningState(
                    [.. messages.Select(message => new SkillLearningSource("message", message, createdAt, new string('a', 64)))],
                    [], 0, null, [], [], Flag: flag));
                await ExecuteAsync("""
                    INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state,created_at,updated_at)
                    SELECT @id,s.id,s.evidence_epoch,'shadow',@stage,@state::jsonb,@created,@created
                    FROM execution_scopes s WHERE s.conversation_id=@conversation AND s.kind='ordinary';
                    """, ("id", id), ("stage", stage), ("state", state), ("created", createdAt));
                return id;
            }

            internal async Task<(string Stage, string? Flag, string? Note)> WindowAsync(Guid window)
            {
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand(
                    "SELECT stage,state->>'Flag',state->>'Note' FROM skill_learning_jobs WHERE id=@id", connection);
                command.Parameters.AddWithValue("id", window);
                await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            }

            // The conversation's one Dream page: (stage, stage 3 done, stage 4 done, closed, available_at, stage-4 receipts).
            internal async Task<(int Stage, bool MemoryDone, bool SkillDone, bool Completed, DateTime AvailableAt, long SkillReceipts)> PageAsync()
            {
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT current_stage, stage_three_completed_at IS NOT NULL, stage_four_completed_at IS NOT NULL,
                           completed_at IS NOT NULL, available_at,
                           (SELECT count(*) FROM memory_dream_receipts receipt WHERE receipt.page_id=page.id AND receipt.stage=4)
                    FROM memory_dream_pages page WHERE conversation_id=@conversation;
                    """, connection);
                command.Parameters.AddWithValue("conversation", Conversation);
                await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                var page = ((int)reader.GetInt16(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3),
                    reader.GetDateTime(4), reader.GetInt64(5));
                Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
                return page;
            }

            public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
        }

        // A finished, idle exchange (the user teaches a writing method, the assistant applies it), one skill-learning
        // window holding both messages in the given stage and flag, and skill learning in the given mode.
        private static async Task<Scene> CreateSceneAsync(string name, string windowStage, string? windowFlag,
            SkillMode mode = SkillMode.Shadow)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(connectionString, $"{name}-{Guid.NewGuid():N}", name);
            var owner = (await TestDatabase.InitializeAsync(configuration)).Id;
            var catalog = new SkillStore(connectionString);
            var scene = new Scene(connectionString, configuration, owner, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), catalog, new SkillLearningStore(configuration, catalog));
            try
            {
                var at = MaintenanceTestClock.Shared.DayStart - MemoryMaintenanceStore.DreamIdlePeriod - TimeSpan.FromHours(2);
                await scene.ExecuteAsync("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Writer','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Scenes');
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at) VALUES
                        (@user,@owner,@conversation,'user',@taught,@at),
                        (@assistant,@owner,@conversation,'assistant','Beats: arrival, conflict, turn. Each matches the brief; here is the scene.',@at + interval '1 minute');
                    """, ("user", scene.User), ("assistant", scene.Assistant), ("taught", Taught), ("at", at));
                if (mode != SkillMode.Disabled) await catalog.SetModeAsync(owner, mode, TestContext.Current.CancellationToken);
                var window = await scene.AddWindowAsync(windowStage, windowFlag, at + TimeSpan.FromMinutes(2), scene.User, scene.Assistant);
                return scene with { Window = window };
            }
            catch
            {
                await scene.DisposeAsync();
                throw;
            }
        }

        // The memory stages return no edits; the skill stage returns the signals given (citing supplied handles).
        private static MemoryMaintenanceCoordinator SkillCoordinator(Scene scene, List<(int Stage, int Messages)> reviews,
            Func<int, object[]>? signals = null, List<string>? prefixes = null) =>
            Coordinator(scene.Owner, async request =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    return Admission(request);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var messages = body.RootElement.GetProperty("messages");
                using var source = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
                // Only Dreaming's reviews carry a stage task; anything else (consolidation) proposes nothing.
                if (DreamRequests.Stage(messages) is not int stage)
                    return Completion(new { edits = Array.Empty<object>() });
                var supplied = source.RootElement.GetProperty("messages").GetArrayLength();
                reviews.Add((stage, supplied));
                prefixes?.Add(messages[0].GetProperty("content").GetString() + "\u0000" + messages[1].GetProperty("content").GetString());
                if (stage != DreamSkillStage.Stage) return Completion(new { edits = Array.Empty<object>() });
                Assert.Equal(DreamSkillStage.Task, messages[2].GetProperty("content").GetString());
                return Completion(new { signals = signals?.Invoke(supplied) ?? [] });
            }, skillLearning: scene.Learning);

        private static async Task DrainAsync(Scene scene, MemoryMaintenanceCoordinator coordinator, Func<Task<bool>>? until = null)
        {
            for (var unit = 0; unit < 20; unit++)
            {
                if (await DreamRunStatusAsync(scene.Owner) == "succeeded" || (until is not null && await until())) return;
                await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);
            }
            Assert.Fail("The Dream run did not finish.");
        }

        private static object Signal(string kind, string note, params string[] evidence) =>
            new { kind, evidenceMessageIds = evidence, note };

        [PostgreSqlFact]
        public async Task AQualifyingPageContinuesToTheSkillStageInTheSameRunAndFlagsItsSkippedWindow()
        {
            await using var scene = await CreateSceneAsync("dream-skill-run", "done", SkillLearningStore.NoToolWorkFlag);
            var reviews = new List<(int Stage, int Messages)>();
            var prefixes = new List<string>();
            var coordinator = SkillCoordinator(scene, reviews,
                _ => [Signal("procedure_taught", "Outline a scene in three beats and check each against the brief.", "m1", "m2")], prefixes);

            await DrainAsync(scene, coordinator);

            // The three memory reviews and the skill review, back to back in one run; the page then closes.
            Assert.Equal([(1, 2), (2, 2), (3, 2), (4, 2)], reviews);
            // All four send the same contract and page source, byte for byte: only the stage task differs.
            Assert.Single(prefixes.Distinct());
            var page = await scene.PageAsync();
            Assert.Equal((4, true, true, true, 2L), (page.Stage, page.MemoryDone, page.SkillDone, page.Completed, page.SkillReceipts));
            Assert.Equal(MaintenanceTestClock.Shared.DayStart, page.AvailableAt);
            Assert.Equal(1L, await DreamRunCountAsync(scene.ConnectionString, scene.Conversation));

            // A prose kind may flag a window without tool work; it waits marked until promoted.
            Assert.Equal(("done", "queued:dreaming:procedure_taught", "Outline a scene in three beats and check each against the brief."),
                await scene.WindowAsync(scene.Window));
            var promoted = Assert.IsType<SkillLearningJob>(await scene.Learning.NextAsync(TestContext.Current.CancellationToken));
            Assert.Equal((scene.Window, "discovery", "shadow"), (promoted.Id, promoted.Stage, promoted.Mode));
            Assert.Equal("dreaming:procedure_taught", promoted.State.Flag);
            Assert.Equal("Outline a scene in three beats and check each against the brief.", promoted.State.Note);
            Assert.Equal([scene.User, scene.Assistant], promoted.State.Sources.Select(source => source.Id));
            Assert.True(SkillLearningWorker.ProseFlag(promoted.State.Flag) && SkillLearningWorker.UserStated(promoted.State.Flag));
        }

        // The stage decides once, as it starts: its own flags take the window out of the skipped set, so a page read in
        // several chunks is not asked again (and ended unread) half-way.
        [PostgreSqlFact]
        public async Task TheSkillStageIsDecidedOnceAsItStarts()
        {
            await using var scene = await CreateSceneAsync("dream-skill-once", "done", SkillLearningStore.PassedOverFlag);
            var reviews = new List<(int Stage, int Messages)>();
            var coordinator = SkillCoordinator(scene, reviews,
                supplied => [Signal("discovered_technique", "Check each planned beat against the brief before writing.", "m1")]);
            await DrainAsync(scene, coordinator, async () => await scene.ScalarAsync<long>(
                "SELECT count(*) FROM memory_dream_pages WHERE conversation_id=@conversation AND current_stage=4") == 1);
            // Hold the stage to one message per chunk (a retained retry window of stage 4, which schema 30 allows).
            await scene.ExecuteAsync("""
                UPDATE memory_dream_pages SET stage_chunk_limit=1, stage_retry_stage=4, stage_retry_until_item=2
                WHERE conversation_id=@conversation AND current_stage=4;
                """);

            await DrainAsync(scene, coordinator);

            Assert.Equal([(1, 2), (2, 2), (3, 2), (4, 1), (4, 1)], reviews);
            Assert.Equal("queued:dreaming:discovered_technique", (await scene.WindowAsync(scene.Window)).Flag);
            var page = await scene.PageAsync();
            Assert.Equal((4, true, true, 2L), (page.Stage, page.SkillDone, page.Completed, page.SkillReceipts));
        }

        // Without skill learning, from a conversation whose binding blocks memory lookups, or with no window left to
        // flag, a page ends after the memory review and never takes stage 4.
        [PostgreSqlFact]
        public async Task APageEndsAfterStageThreeWhenItsConversationDoesNotQualify()
        {
            foreach (var (name, stage, flag, mode, blocked) in new[]
            {
                ("dream-skill-disabled", "done", SkillLearningStore.PassedOverFlag, SkillMode.Disabled, false),
                ("dream-skill-evaluated", "done", (string?)null, SkillMode.Shadow, false),
                ("dream-skill-blocked", "done", SkillLearningStore.PassedOverFlag, SkillMode.Active, true),
            })
            {
                await using var scene = await CreateSceneAsync(name, stage, flag, mode);
                if (blocked)
                    await scene.ExecuteAsync("""
                        INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                        VALUES(@account,@owner,'Room account',@type,'{}','authenticated',TRUE);
                        INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                            conversation_kind,native_scope_id,native_conversation_id,multi_user)
                        VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',TRUE);
                        """, ("account", Guid.NewGuid()), ("type", CloakChannelAdapter.Type));
                var reviews = new List<(int Stage, int Messages)>();
                await DrainAsync(scene, SkillCoordinator(scene, reviews));
                Assert.Equal([(1, 2), (2, 2), (3, 2)], reviews);
                var page = await scene.PageAsync();
                Assert.Equal((3, true, false, true, 0L), (page.Stage, page.MemoryDone, page.SkillDone, page.Completed, page.SkillReceipts));
                Assert.Equal(flag, (await scene.WindowAsync(scene.Window)).Flag);
            }
        }

        // A window still waiting for the evidence gate makes the page continue to stage 4, which then waits a night (the
        // page stays open, reported as a skill review). Two days after the memory review it stops waiting and, with no
        // skipped window to flag, the page ends unread.
        [PostgreSqlFact]
        public async Task TheSkillStageWaitsForUndecidedWindowsAtMostTwoDays()
        {
            await using var scene = await CreateSceneAsync("dream-skill-wait", "discovery", null);
            var reviews = new List<(int Stage, int Messages)>();
            var coordinator = SkillCoordinator(scene, reviews);
            var store = new MemoryMaintenanceStore(scene.ConnectionString, MaintenanceTestClock.Shared);

            await DrainAsync(scene, coordinator);
            Assert.Equal([(1, 2), (2, 2), (3, 2)], reviews);
            var waiting = await scene.PageAsync();
            Assert.Equal((4, true, false, false, 0L), (waiting.Stage, waiting.MemoryDone, waiting.SkillDone, waiting.Completed, waiting.SkillReceipts));
            Assert.Equal(MaintenanceTestClock.Shared.DayStart.AddDays(1), waiting.AvailableAt);
            var status = await store.GetStatusAsync(scene.Owner, scene.Agent, TestContext.Current.CancellationToken);
            Assert.Equal((1L, 1L, 0L), (status.PendingDreamPages, status.StageFourPages, status.StageThreePages));
            var transcript = Assert.Single(status.Transcripts);
            Assert.Equal(1L, transcript.StageFourPages);
            Assert.Equal(new(MemoryDreamForecast.NextStage, MaintenanceTestClock.Shared.DayStart.AddDays(1)), store.DreamForecast(transcript));

            // Three days after the memory review, at a later night's run: the wait is over and nothing was skipped.
            await scene.ExecuteAsync("""
                UPDATE memory_dream_pages SET stage_one_completed_at=@day_start - interval '3 days',
                    stage_two_completed_at=@day_start - interval '3 days', stage_three_completed_at=@day_start - interval '3 days',
                    available_at=@day_start
                WHERE conversation_id=@conversation;
                UPDATE memory_maintenance_runs SET cutoff_at=cutoff_at - interval '24 hours 1 minute',
                    created_at=created_at - interval '24 hours 1 minute', completed_at=completed_at - interval '24 hours 1 minute'
                WHERE owner_user_id=@owner AND kind='dream';
                """);
            await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2L, await DreamRunCountAsync(scene.ConnectionString, scene.Conversation));
            await DrainAsync(scene, coordinator);
            Assert.Equal(3, reviews.Count);
            var ended = await scene.PageAsync();
            Assert.Equal((4, true, true, 0L), (ended.Stage, ended.SkillDone, ended.Completed, ended.SkillReceipts));
            Assert.Equal(("discovery", (string?)null), ((await scene.WindowAsync(scene.Window)).Stage, (await scene.WindowAsync(scene.Window)).Flag));
        }

        // Flags take only windows the gate skipped (a window without tool work only for a prose kind), each once, and
        // never in a conversation whose binding blocks memory lookups. Several flags in one scope are all kept and
        // promoted one at a time, oldest first, as the scope's previous window finishes.
        [PostgreSqlFact]
        public async Task FlagsMarkOnlySkippedWindowsAndArePromotedOnePerScope()
        {
            await using var scene = await CreateSceneAsync("dream-skill-flags", "done", SkillLearningStore.NoToolWorkFlag);
            var token = TestContext.Current.CancellationToken;
            var toolWork = await scene.AddWindowAsync("done", SkillLearningStore.PassedOverFlag,
                MaintenanceTestClock.Shared.DayStart - TimeSpan.FromHours(1), scene.Assistant);
            var evaluated = await scene.AddWindowAsync("done", null, MaintenanceTestClock.Shared.DayStart - TimeSpan.FromMinutes(30), scene.User);

            // error_fix needs tool work: it takes the passed-over window only.
            Assert.Equal(1, await scene.Learning.FlagWindowsAsync(scene.Owner, [scene.User, scene.Assistant], "error_fix", "Retry the failed export with a fix.", token));
            Assert.Equal("queued:dreaming:error_fix", (await scene.WindowAsync(toolWork)).Flag);
            Assert.Equal(SkillLearningStore.NoToolWorkFlag, (await scene.WindowAsync(scene.Window)).Flag);
            // A prose kind takes the window without tool work; a marked or evaluated window is not taken again.
            Assert.Equal(1, await scene.Learning.FlagWindowsAsync(scene.Owner, [scene.User], "correction", "Keep the corrected beat order.", token));
            Assert.Equal(0, await scene.Learning.FlagWindowsAsync(scene.Owner, [scene.User, scene.Assistant], "procedure_taught", "Again.", token));
            Assert.Equal((string?)null, (await scene.WindowAsync(evaluated)).Flag);

            // Two marked windows in one scope: the oldest is promoted, the other keeps its mark.
            var first = Assert.IsType<SkillLearningJob>(await scene.Learning.NextAsync(token));
            Assert.Equal((scene.Window, "dreaming:correction", "Keep the corrected beat order."), (first.Id, first.State.Flag, first.State.Note));
            Assert.Equal(1L, await scene.ScalarAsync<long>(
                "SELECT count(*) FROM skill_learning_jobs WHERE stage IN ('discovery','distill','review','publish') AND state->>'Flag' LIKE 'dreaming:%'"));
            Assert.Equal(("done", "queued:dreaming:error_fix"), ((await scene.WindowAsync(toolWork)).Stage, (await scene.WindowAsync(toolWork)).Flag));
            // Once the first evaluation finishes, the next selection promotes the second.
            await scene.Learning.SaveAsync(first, "done", first.State, token);
            var second = Assert.IsType<SkillLearningJob>(await scene.Learning.NextAsync(token));
            Assert.Equal((toolWork, "discovery", "dreaming:error_fix"), (second.Id, second.Stage, second.State.Flag));
            Assert.False(SkillLearningWorker.ProseFlag(second.State.Flag));

            // A conversation whose multi-user binding blocks memory lookups is never flagged.
            var blockedWindow = await scene.AddWindowAsync("done", SkillLearningStore.PassedOverFlag, MaintenanceTestClock.Shared.DayStart, scene.User);
            await scene.ExecuteAsync("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Room account',@type,'{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                    conversation_kind,native_scope_id,native_conversation_id,multi_user)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',TRUE);
                """, ("account", Guid.NewGuid()), ("type", CloakChannelAdapter.Type));
            Assert.Equal(0, await scene.Learning.FlagWindowsAsync(scene.Owner, [scene.User], "error_fix", "Blocked.", token));
            Assert.Equal(SkillLearningStore.PassedOverFlag, (await scene.WindowAsync(blockedWindow)).Flag);
        }

        // The tool outline beside an assistant message holds only the run's visible completed calls: a rewind that keeps an
        // earlier reply of the run on the page hides the run's later calls, and hidden content never reaches the model.
        [PostgreSqlFact]
        public async Task ToolOutlinesLeaveOutCallsARewindHid()
        {
            await using var scene = await CreateSceneAsync("dream-skill-outline", "done", SkillLearningStore.PassedOverFlag);
            var run = Guid.NewGuid();
            await scene.ExecuteAsync("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                VALUES(@run,@owner,@conversation,'succeeded',@day_start - interval '10 hours',@day_start - interval '10 hours');
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,
                    command,status,stdout,stderr,exit_code,requested_at,completed_at)
                SELECT gen_random_uuid(),@owner,@agent,@conversation,@run,n,n,'call-'||n,'step '||n,'succeeded','','',0,
                    @day_start - interval '10 hours',@day_start - interval '10 hours'
                FROM generate_series(1,3) n;
                UPDATE runs SET visible_through_sequence=2 WHERE id=@run;
                """, ("run", run));

            var outlines = await scene.Learning.DreamToolOutlinesAsync(scene.Owner, [run], TestContext.Current.CancellationToken);
            Assert.Equal("tool succeeded: step 1\ntool succeeded: step 2", outlines[run]);
        }

        // A full page (finished messages remain beyond it) is dreamed at midnight whatever the conversation is doing; the
        // partial tail only once the conversation has been idle DreamIdlePeriod at the cutoff.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFullPageIsDreamedTonightAndThePartialTailOnlyOnceTheConversationIsIdle(bool idle)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"dream-idle-tail-{Guid.NewGuid():N}", "Dream Idle Tail"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var ids = new List<Guid>();
                foreach (var content in new[] { new string('a', 15_000), new string('b', 6_000) })
                {
                    using var response = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new { content });
                    ids.Add((await response.Content.ReadFromJsonAsync<MessageResponse>())!.Id);
                }
                // The first message is long settled; the second was written an hour before midnight, or long before it.
                await AgeMessageAsync(connectionString, ids[0], MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromHours(3));
                await AgeMessageAsync(connectionString, ids[1], idle ? MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromHours(1) : TimeSpan.FromHours(1));

                // A prompt budget that holds one of the two messages per page.
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/props", StringComparison.Ordinal))
                        return Json("{\"default_generation_settings\":{\"n_ctx\":40960},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
                    if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                        return Json("{\"data\":[{\"id\":\"maintenance-model\",\"n_ctx\":40960,\"max_model_len\":40960}],\"models\":[{\"name\":\"maintenance-model\",\"capabilities\":[\"completion\"]}]}");
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Completion(new { edits = Array.Empty<object>() });
                    var body = await request.Content!.ReadAsStringAsync();
                    if (path.EndsWith("/apply-template", StringComparison.Ordinal))
                        return Json(JsonSerializer.Serialize(new { prompt = new string('p', body.Length) }));
                    if (path.EndsWith("/tokenize", StringComparison.Ordinal))
                        return Json(JsonSerializer.Serialize(new { count = body.Length * 2, tokens = new[] { 1 } }));
                    return Admission(request);
                });
                for (var unit = 0; unit < 32 && await DreamRunStatusAsync(owner.Id) != "succeeded"; unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);
                Assert.Equal("succeeded", await DreamRunStatusAsync(owner.Id));

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var paged = new NpgsqlCommand("""
                    SELECT item.source_message_id FROM memory_dream_page_messages item
                    JOIN memory_dream_pages page ON page.id=item.page_id
                    WHERE page.conversation_id=@conversation AND page.completed_at IS NOT NULL
                    ORDER BY page.created_at, item.ordinal;
                    """, connection);
                paged.Parameters.AddWithValue("conversation", conversation.Id);
                var dreamed = new List<Guid>();
                await using (var reader = await paged.ExecuteReaderAsync(TestContext.Current.CancellationToken))
                    while (await reader.ReadAsync(TestContext.Current.CancellationToken)) dreamed.Add(reader.GetGuid(0));
                Assert.Equal(idle ? ids : [ids[0]], dreamed);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
