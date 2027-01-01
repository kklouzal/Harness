using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationWakePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task VoiceWakeKeepsItsOriginAndRetiresAfterTheBindingChanges()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs, $"voice-wake-{Guid.NewGuid():N}", "Voice wake owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        using var cancellation = new RunCancellationCoordinator();
        using var deltas = new AssistantDeltaBroadcaster();
        var store = new ConversationWakeStore(config, signal);
        var voice = new EsphomeVoiceTurns(config, null!, null!, cancellation, deltas, null!);
        var (run, tool, conversation, agent, device, revision) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await InsertRunningToolAsync(cs, owner.Id, agent, conversation, run, tool);
        var child = await CreateChildAsync(config, cs, run, tool);
        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            INSERT INTO esphome_voice_devices (id,owner_user_id,agent_id,conversation_id,name,host,port,
                enabled,disabled_tools,active_memory,active_memory_summarize,stop_phrases,encryption_key,revision)
            VALUES (@device,@owner,@agent,@conversation,'Echo','192.168.241.201',6053,TRUE,
                ARRAY['exec'],FALSE,'off',ARRAY['stop'],'\x00',@revision);
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp(),esphome_voice_device_id=@device,
                esphome_voice_revision=@revision,esphome_voice_active_memory=FALSE,
                esphome_voice_active_memory_summarize='off',disabled_tools=ARRAY['exec'] WHERE id=@run;
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
            VALUES (gen_random_uuid(),@owner,@conversation,'timer',@tool,'Voice task follow-up',clock_timestamp());
            """, ("device", device), ("owner", owner.Id), ("agent", agent), ("conversation", conversation),
            ("revision", revision), ("run", run), ("tool", tool));

        // Run sequence is authoritative even if the clock moves backward across assistant messages.
        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,2,'assistant','Working on it.',now()),
                   (gen_random_uuid(),@owner,@conversation,@run,3,'assistant','Final reply.',now() - interval '1 second');
            """, ("owner", owner.Id), ("conversation", conversation), ("run", run));
        Assert.Equal(("succeeded", "Final reply."), await voice.ReadRunAsync(owner.Id, run, token));
        Assert.True(await voice.CurrentReplyAsync(owner.Id, device, revision, run, token));
        var due = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(DateTime.UtcNow, token));
        Assert.Equal(run, due.VoiceOriginRunId);
        var continuation = Assert.IsType<ConversationWakeQueuedRun>(await store.TryQueueDueRunAsync(
            owner.Id, conversation, due.ProviderType, due.ChannelOriginEventId, DateTime.UtcNow,
            token, due.ExecutionScopeId, due.VoiceOriginRunId));
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var check = new NpgsqlCommand("""
            SELECT status, esphome_voice_revision, disabled_tools, esphome_voice_active_memory,
                   esphome_voice_active_memory_summarize, harness_activation_live(@child),
                   r.autonomous_epoch=scope.autonomous_epoch
            FROM runs r JOIN execution_scopes scope ON scope.id=r.execution_scope_id WHERE r.id=@continuation
            """, connection);
        check.Parameters.AddWithValue("child", child);
        check.Parameters.AddWithValue("continuation", continuation.RunId);
        await using (var reader = await check.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(revision, reader.GetGuid(1));
            Assert.Equal(new[] { "exec" }, reader.GetFieldValue<string[]>(2));
            Assert.False(reader.GetBoolean(3));
            Assert.Equal("off", reader.GetString(4));
            Assert.True(reader.GetBoolean(5));
        }
        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            UPDATE esphome_voice_devices SET revision=gen_random_uuid() WHERE id=@device;
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
            VALUES (gen_random_uuid(),@owner,@conversation,'runtime',@continuation,'Stale follow-up',clock_timestamp());
            """, ("device", device), ("owner", owner.Id), ("conversation", conversation),
            ("continuation", continuation.RunId));
        Assert.False(await voice.CurrentReplyAsync(owner.Id, device, revision, run, token));
        await using (var stale = new NpgsqlCommand($"""
            SELECT {ConversationWakeStore.UnsuppressedWakeSql} FROM conversation_wakes wake
            WHERE wake.source_id=@source
            """, connection))
        {
            stale.Parameters.AddWithValue("source", continuation.RunId);
            Assert.Equal(false, await stale.ExecuteScalarAsync(token));
        }
        await voice.RetireUnsettledAsync(starting: false, token);
        await using (var reader = await check.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("cancelled", reader.GetString(0));
            Assert.False(reader.GetBoolean(5));
            Assert.True(reader.GetBoolean(6));
        }
        Assert.Null(await store.PeekDueAsync(DateTime.UtcNow, token));
    }

    [PostgreSqlFact]
    public async Task AVoiceDeviceTurnTakesItsReplyWhenTheRunsEndIsAnnounced()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs, $"voice-reply-{Guid.NewGuid():N}", "Voice reply owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var cancellation = new RunCancellationCoordinator();
        using var deltas = new AssistantDeltaBroadcaster();
        // Only an announcement moves the wait on: its poll is far beyond the test.
        var voice = new EsphomeVoiceTurns(config, null!, null!, cancellation, deltas, null!) { ReplyPoll = TimeSpan.FromHours(1) };
        var (run, tool, conversation, agent, device, revision) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await InsertRunningToolAsync(cs, owner.Id, agent, conversation, run, tool);
        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            INSERT INTO esphome_voice_devices (id,owner_user_id,agent_id,conversation_id,name,host,port,
                enabled,disabled_tools,active_memory,active_memory_summarize,stop_phrases,encryption_key,revision)
            VALUES (@device,@owner,@agent,@conversation,'Echo','192.168.241.202',6053,TRUE,
                ARRAY['exec'],FALSE,'off',ARRAY['stop'],'\x00',@revision);
            UPDATE runs SET esphome_voice_device_id=@device,esphome_voice_revision=@revision,
                esphome_voice_active_memory=FALSE,esphome_voice_active_memory_summarize='off',
                disabled_tools=ARRAY['exec'] WHERE id=@run;
            """, ("device", device), ("owner", owner.Id), ("agent", agent), ("conversation", conversation),
            ("revision", revision), ("run", run));
        var registration = new EsphomeVoiceRegistration(device, owner.Id, "Echo", "192.168.241.202", 6053, agent,
            conversation, true, ["exec"], false, "off", ["stop"], [0], revision);

        var reply = voice.WaitForReplyAsync(registration, run, token);
        // A tool's end is announced too: the run goes on, and so does the wait.
        deltas.NotifyDurableStateChanged(owner.Id, conversation);
        await Task.Delay(200, token);
        Assert.False(reply.IsCompleted);

        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,2,'assistant','The lamp is on.');
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
            """, ("owner", owner.Id), ("conversation", conversation), ("run", run));
        deltas.NotifyDurableStateChanged(owner.Id, conversation);
        Assert.Equal("The lamp is on.", await reply.WaitAsync(TimeSpan.FromSeconds(10), token));
    }

    [PostgreSqlFact]
    public async Task SubagentReportPreservesLongSummaryAndIsDeliveredOnceAtBoundary()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs, $"child-boundary-{Guid.NewGuid():N}", "Child boundary owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var run = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, Guid.NewGuid(), conversation, run, tool);
            var child = await CreateChildAsync(config, cs, run, tool);
            var report = "[Harness subagent result]\n" + new string('x', 7_000);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await ConversationWakeStore.EnqueueSubagentCompletionAsync(connection, transaction, child, report, token);
                await ConversationWakeStore.EnqueueSubagentCompletionAsync(connection, transaction, child, report, token);
                await transaction.CommitAsync(token);
            }
            // A second startup must accept already-persisted child records and
            // long subagent wakes, without narrowing their migration constraints.
            Assert.Equal(owner.Id, (await TestDatabase.InitializeAsync(config)).Id);
            var claim = await ClaimAsync(cs, run);
            var delivered = Assert.IsType<ConversationWakeBoundaryDelivery>(
                await store.TryDeliverAtProviderBoundaryAsync(claim, DateTime.UtcNow, token));
            Assert.Equal(1, delivered.Count);
            Assert.Contains(report, delivered.Content, StringComparison.Ordinal);
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(claim, DateTime.UtcNow, token));
            await using var verify = new NpgsqlCommand("""
                SELECT count(*) FROM conversation_wakes WHERE source_id=@child AND delivery_kind='boundary';
                """, connection);
            verify.Parameters.AddWithValue("child", child);
            Assert.Equal(1L, await verify.ExecuteScalarAsync(token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task SubagentReportCanSteerAndWakeIdleParentWithoutRevivingChild()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"child-wake-{Guid.NewGuid():N}", "Child wake owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var run = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, Guid.NewGuid(), conversation, run, tool);
            var child = await CreateChildAsync(config, cs, run, tool);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await ConversationWakeStore.EnqueueSubagentCompletionAsync(connection, transaction, child, "Child complete with verified result.", token);
                await transaction.CommitAsync(token);
            }
            var due = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(DateTime.UtcNow, token));
            Assert.Equal(conversation, due.ConversationId);
            Assert.Equal("subagent", Assert.Single(due.Wakes).Kind);
            var reserved = await store.ReserveSteeringAsync(owner.Id, due.Wakes[0].Id, run, token);
            Assert.Equal("Child complete with verified result.", reserved);
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(await ClaimAsync(cs, run), DateTime.UtcNow, token));
            // A reservation not received before the parent ends stays durable and
            // may become the next parent turn; it must never start another child.
            await using (var finish = new NpgsqlCommand("""
                UPDATE runs SET status='succeeded',started_at=COALESCE(started_at,created_at),completed_at=clock_timestamp()
                    WHERE id=ANY(@runs);
                UPDATE runs SET status='failed',error='Expected child failure' WHERE id=@child;
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                    SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',id,
                        'Child runtime failure notice',clock_timestamp() FROM runs WHERE id=@child;
                """, connection))
            {
                finish.Parameters.AddWithValue("runs", new[] { run, child });
                finish.Parameters.AddWithValue("child", child);
                await finish.ExecuteNonQueryAsync(token);
            }
            var queued = Assert.IsType<ConversationWakeQueuedRun>(await store.TryQueueDueRunAsync(
                owner.Id, conversation, "llama.cpp", null, DateTime.UtcNow, token));
            Assert.Equal(conversation, queued.ConversationId);
            Assert.Null(await store.PeekDueAsync(DateTime.UtcNow, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // A due wake's owner came from a snapshot of active accounts. Queuing its run reads the account again under FOR KEY SHARE, as
    // a run claim does (ledger ML2): it waits for a disablement in progress and then queues nothing.
    [PostgreSqlFact]
    public async Task AWakeWaitsForADisablementInProgressAndQueuesNoRunAfterIt()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"wake-disabled-{Guid.NewGuid():N}", "Wake disabled owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var (run, tool, conversation) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, Guid.NewGuid(), conversation, run, tool);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var settle = new NpgsqlCommand("""
                    UPDATE tool_executions SET status='succeeded', exit_code=0, completed_at=clock_timestamp() WHERE id=@tool;
                    UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                        VALUES (gen_random_uuid(),@owner,@conversation,'runtime',@run,'Runtime notice',clock_timestamp());
                    """, connection);
                settle.Parameters.AddWithValue("tool", tool);
                settle.Parameters.AddWithValue("run", run);
                settle.Parameters.AddWithValue("owner", owner.Id);
                settle.Parameters.AddWithValue("conversation", conversation);
                await settle.ExecuteNonQueryAsync(token);
            }
            var runs = await AccountRowBarrier.RunsAsync(cs, owner.Id, token);

            await using var disabling = await AccountRowBarrier.DisableAsync(cs, owner.Id, token);
            var queue = store.TryQueueDueRunAsync(owner.Id, conversation, "llama.cpp", null, DateTime.UtcNow, token);
            await AccountRowBarrier.UntilWaitingAsync(cs, token);
            Assert.False(queue.IsCompleted);
            await disabling.CommitAsync(token);

            Assert.Null(await queue.WaitAsync(TimeSpan.FromSeconds(10), token));
            Assert.Equal(runs, await AccountRowBarrier.RunsAsync(cs, owner.Id, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ExplicitStopSuppressesLateSubagentReportAndRetainsEvidence()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"child-stop-{Guid.NewGuid():N}", "Child stop owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var run = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, Guid.NewGuid(), conversation, run, tool);
            var child = await CreateChildAsync(config, cs, run, tool);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                Assert.NotNull(await ConversationStop.StopRunAsync(connection, transaction, owner.Id, run, token));
                await ConversationWakeStore.EnqueueSubagentCompletionAsync(connection, transaction, child,
                    "Partial work remains available after cancellation.", token);
                await transaction.CommitAsync(token);
            }
            Assert.Null(await store.PeekDueAsync(DateTime.UtcNow, token));
            Assert.Null(await store.TryQueueDueRunAsync(owner.Id, conversation, "llama.cpp", null, DateTime.UtcNow, token));
            await using var verify = new NpgsqlCommand("""
                SELECT count(*) FROM conversation_wakes WHERE kind='subagent' AND source_id=@child AND delivered_at IS NULL;
                """, connection);
            verify.Parameters.AddWithValue("child", child);
            Assert.Equal(1L, await verify.ExecuteScalarAsync(token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task OneShotHistoryWaitsForChildExecutionSettlementAndDurableReport()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"child-one-shot-{Guid.NewGuid():N}", "Child one-shot owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var job = Guid.NewGuid();
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, agent, conversation, run, tool);
            var child = await CreateChildAsync(config, cs, run, tool);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var setup = new NpgsqlCommand("""
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,
                    max_run_duration_seconds,one_shot,one_shot_run_id,next_run_at)
                VALUES(@job,@owner,@agent,@conversation,'One shot parent',60,60,true,@run,clock_timestamp());
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                """, connection))
            {
                setup.Parameters.AddWithValue("job", job);
                setup.Parameters.AddWithValue("owner", owner.Id);
                setup.Parameters.AddWithValue("agent", agent);
                setup.Parameters.AddWithValue("conversation", conversation);
                setup.Parameters.AddWithValue("run", run);
                await setup.ExecuteNonQueryAsync(token);
            }
            var cron = new CronJobStore(config, new ConversationDeletionSettlement(config, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var scheduled = Assert.Single((await cron.ListAsync(owner.Id, agent, token))!);
            Assert.Equal(job, scheduled.Id);
            var retirementCutoff = DateTime.UtcNow.AddHours(1);
            async Task AssertRetirementBlockedAsync()
            {
                Assert.Null(await cron.RetireNextOneShotAsync(null, retirementCutoff, token));
                await using var retained = new NpgsqlCommand("SELECT count(*) FROM subagent_tasks WHERE id=@child", connection);
                retained.Parameters.AddWithValue("child", child);
                Assert.Equal(1L, await retained.ExecuteScalarAsync(token));
            }
            Assert.False((await cron.ProcessOneAsync(DateTime.UtcNow, token)).Progressed);
            await AssertRetirementBlockedAsync();
            Assert.Equal(CronMutationStatus.Active, await cron.DeleteAsync(owner.Id, job, token));
            await using (var finish = new NpgsqlCommand("""
                UPDATE runs SET status='succeeded',started_at=created_at,completed_at=clock_timestamp() WHERE id=@child;
                """, connection))
            {
                finish.Parameters.AddWithValue("child", child);
                await finish.ExecuteNonQueryAsync(token);
            }
            Assert.False((await cron.ProcessOneAsync(DateTime.UtcNow, token)).Progressed);
            await AssertRetirementBlockedAsync();
            Assert.Equal(CronMutationStatus.Active, await cron.DeleteAsync(owner.Id, job, token));
            await using (var settle = new NpgsqlCommand("UPDATE subagent_tasks SET settled_at=clock_timestamp() WHERE id=@child", connection))
            {
                settle.Parameters.AddWithValue("child", child);
                await settle.ExecuteNonQueryAsync(token);
            }
            Assert.False((await cron.ProcessOneAsync(DateTime.UtcNow, token)).Progressed);
            await AssertRetirementBlockedAsync();
            // A consumed terminal report has no remaining autonomous consumer.
            await using (var report = new NpgsqlCommand("""
                UPDATE subagent_tasks SET reported_at=clock_timestamp(),summary='Verified child outcome' WHERE id=@child;
                """, connection))
            {
                report.Parameters.AddWithValue("child", child);
                await report.ExecuteNonQueryAsync(token);
            }
            Assert.False((await cron.ProcessOneAsync(DateTime.UtcNow, token)).Progressed);
            var retired = Assert.IsType<CronRetirementAttempt>(await cron.RetireNextOneShotAsync(null, retirementCutoff, token));
            Assert.Equal(CronMutationStatus.Succeeded, retired.Outcome);
            Assert.Equal(job, retired.Cursor.Id);
            await using var verify = new NpgsqlCommand("SELECT count(*) FROM subagent_tasks WHERE id=@child", connection);
            verify.Parameters.AddWithValue("child", child);
            Assert.Equal(0L, await verify.ExecuteScalarAsync(token));
            await using var history = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM conversations WHERE agent_id=@agent AND owner_user_id=@owner),
                       (SELECT count(*) FROM runs WHERE id=ANY(@runs)),
                       (SELECT count(*) FROM cron_jobs WHERE id=@job);
                """, connection);
            history.Parameters.AddWithValue("agent", agent);
            history.Parameters.AddWithValue("owner", owner.Id);
            history.Parameters.AddWithValue("runs", new[] { run, child });
            history.Parameters.AddWithValue("job", job);
            await using var reader = await history.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(0L, reader.GetInt64(0));
            Assert.Equal(0L, reader.GetInt64(1));
            Assert.Equal(0L, reader.GetInt64(2));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // Plan section 8: a member's job notifies the member, running (at a boundary) or idle (it wakes it), never its parent.
    [PostgreSqlFact]
    public async Task ChildJobCompletionGoesToTheChildRunningOrIdle()
    {
        await VerifyChildJobCompletionRouteAsync(childTerminal: false);
        await VerifyChildJobCompletionRouteAsync(childTerminal: true);
    }

    private static async Task VerifyChildJobCompletionRouteAsync(bool childTerminal)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"child-job-{Guid.NewGuid():N}", "Child job owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var run = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var job = Guid.NewGuid();
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, agent, conversation, run, tool);
            var child = await CreateChildAsync(config, cs, run, tool);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            Guid childConversation;
            await using (var setup = new NpgsqlCommand("""
                UPDATE runs SET status=CASE WHEN @terminal THEN 'succeeded' ELSE 'running' END,
                    started_at=created_at,completed_at=CASE WHEN @terminal THEN clock_timestamp() ELSE NULL END
                    WHERE id=@child RETURNING conversation_id;
                """, connection))
            {
                setup.Parameters.AddWithValue("child", child);
                setup.Parameters.AddWithValue("terminal", childTerminal);
                childConversation = (Guid)(await setup.ExecuteScalarAsync(token))!;
            }
            await InsertCompletedExecJobAsync(cs, owner.Id, agent, childConversation, child, job, true);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await store.EnqueueExecCompletionAsync(connection, transaction, job, owner.Id, childConversation,
                    "printf complete", "succeeded", DateTime.UtcNow.AddMinutes(-1), 0, null, 8, 0, token);
                await transaction.CommitAsync(token);
            }
            var candidate = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(DateTime.UtcNow, token));
            Assert.Equal(childConversation, candidate.ConversationId);
            Assert.Equal(childTerminal ? null : child, candidate.ActiveRunId);
            var wake = Assert.Single(candidate.Wakes);
            Assert.Equal("exec_job", wake.Kind);
            if (!childTerminal) Assert.NotNull(await store.ReserveSteeringAsync(owner.Id, wake.Id, child, token));
            await using (var verify = new NpgsqlCommand("SELECT conversation_id FROM exec_jobs WHERE id=@job", connection))
            {
                verify.Parameters.AddWithValue("job", job);
                Assert.Equal(childConversation, await verify.ExecuteScalarAsync(token));
            }
            // If delivery was reserved for a live child but it ended first, the reservation ends with the run (as in any
            // conversation): the member is resumable, so the undelivered notice now wakes it.
            if (!childTerminal)
            {
                await using var finish = new NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@child", connection);
                finish.Parameters.AddWithValue("child", child);
                await finish.ExecuteNonQueryAsync(token);
                var idle = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(DateTime.UtcNow, token));
                Assert.Equal((childConversation, (Guid?)null), (idle.ConversationId, idle.ActiveRunId));
            }
            else
            {
                // A Stop of the root leaves the idle member's notice; whatever revokes the root's work revokes it too.
                await using (var transaction = await connection.BeginTransactionAsync(token))
                {
                    Assert.NotNull(await ConversationStop.StopRunAsync(connection, transaction, owner.Id, run, token));
                    await transaction.CommitAsync(token);
                }
                Assert.Equal(childConversation, (await store.PeekDueAsync(DateTime.UtcNow, token))?.ConversationId);
                await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs,
                    "UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE conversation_id=@conversation", ("conversation", conversation));
                Assert.Null(await store.PeekDueAsync(DateTime.UtcNow, token));
                await using var conversations = new NpgsqlCommand(
                    "SELECT count(*) FROM conversation_wakes WHERE source_id=@job AND conversation_id=@child_conversation", connection);
                conversations.Parameters.AddWithValue("job", job);
                conversations.Parameters.AddWithValue("child_conversation", childConversation);
                Assert.Equal(1L, await conversations.ExecuteScalarAsync(token));
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<Guid> CreateChildAsync(Microsoft.Extensions.Configuration.IConfiguration config,
        string connectionString, Guid parentRun, Guid creationTool)
    {
        using var cancellation = new RunCancellationCoordinator();
        using var wakeSignal = new ConversationWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var jobWake = new ExecJobWakeSignal();
        using var jobCancellation = new ExecJobCancellationCoordinator();
        // Only creation here: no retirement, so the job store's workspace is never touched.
        var children = new SubagentStore(config, cancellation, wakeSignal, broadcaster,
            new ExecJobStore(config, new WorkspaceSettings(Path.GetTempPath()).AgentRoots(), jobWake, broadcaster, jobCancellation));
        var parent = await ClaimAsync(connectionString, parentRun);
        var started = await SubagentTestSupport.CreateAndStartAsync(children, config, connectionString, parent, creationTool,
            "Review bounded work", "Inspect the assigned code and report evidence.", TestContext.Current.CancellationToken);
        return started.RunId;
    }

    private static ServerRecoveryReadiness RecoveredRuntime()
    {
        var readiness = new ServerRecoveryReadiness();
        readiness.MarkRunsRecovered();
        readiness.MarkJobsRecovered();
        return readiness;
    }

    [Fact]
    public async Task WakeWorkerDoesNotAccessWorkBeforeRuntimeRecoverySucceeds()
    {
        // An unusable database makes any premature work access fail distinctly.
        var configuration = PostgresTestSupport.Configuration(
            "unsupported_connection_option=value", "unused", "unused");
        using var wakeSignal = new ConversationWakeSignal();
        using var runSignal = new RunWorkerWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var database = new DatabaseInitializationReadiness();
        database.MarkReady();
        var runtime = new ServerRecoveryReadiness();
        using var worker = new ConversationWakeWorker(
            new ConversationWakeStore(configuration, wakeSignal), wakeSignal, runSignal,
            new RunSteeringCoordinator(), new ProviderPluginDescriptorCatalog([new TestChatPlugin()]),
            broadcaster, database, runtime, TimeProvider.System, NullLogger<ConversationWakeWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        runtime.MarkRunsRecovered();
        var failure = new InvalidOperationException("Detached job recovery failed.");
        runtime.MarkFailed(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.ExecuteTask!));
    }

    // A deadlock or a lost connection ended the worker, and with it the server and every active run. So did a restarting
    // PostgreSQL server, whose own code for the connections it ends Npgsql does not call transient.
    [PostgreSqlTheory]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    [InlineData(PostgresErrorCodes.AdminShutdown)]
    [InlineData(PostgresErrorCodes.CrashShutdown)]
    public async Task WakeWorkerSurvivesATransientDatabaseFailure(string sqlState)
    {
        var token = TestContext.Current.CancellationToken;
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"transient-wakes-{Guid.NewGuid():N}", "Transient owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var suffix = Guid.NewGuid().ToString("N");
        Guid agent = Guid.NewGuid(), conversation = Guid.NewGuid(), origin = Guid.NewGuid(), tool = Guid.NewGuid(), wake = Guid.NewGuid();
        using var signal = new ConversationWakeSignal();
        using var runSignal = new RunWorkerWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var database = new DatabaseInitializationReadiness();
        database.MarkReady();
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, agent, conversation, origin, tool);
            // The first delivery of this conversation's wake fails; a sequence survives the rollback.
            await using (var setup = new NpgsqlCommand($"""
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id='{origin}';
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                    VALUES ('{wake}','{owner.Id}','{conversation}','timer','{tool}','Survived',clock_timestamp()-interval '1 minute');
                CREATE SEQUENCE wake_failure_{suffix};
                GRANT USAGE ON SEQUENCE wake_failure_{suffix} TO PUBLIC;
                CREATE FUNCTION wake_failure_{suffix}() RETURNS trigger LANGUAGE plpgsql AS $body$ BEGIN
                    IF nextval('wake_failure_{suffix}')=1 THEN RAISE EXCEPTION 'Synthetic failure' USING ERRCODE='{sqlState}'; END IF;
                    RETURN NEW; END $body$;
                CREATE TRIGGER wake_failure_{suffix} BEFORE UPDATE ON conversation_wakes FOR EACH ROW
                    WHEN (NEW.id='{wake}') EXECUTE FUNCTION wake_failure_{suffix}();
                """, connection))
                await setup.ExecuteNonQueryAsync(token);
            using var worker = new ConversationWakeWorker(
                new ConversationWakeStore(config, signal), signal, runSignal, new RunSteeringCoordinator(),
                new ProviderPluginDescriptorCatalog([new TestChatPlugin()]), broadcaster, database, RecoveredRuntime(),
                TimeProvider.System, NullLogger<ConversationWakeWorker>.Instance);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await worker.StartAsync(timeout.Token);
            await using (var delivered = new NpgsqlCommand("SELECT delivered_at IS NOT NULL FROM conversation_wakes WHERE id=@wake", connection))
            {
                delivered.Parameters.AddWithValue("wake", wake);
                while (await delivered.ExecuteScalarAsync(timeout.Token) is not true)
                {
                    if (worker.ExecuteTask!.IsCompleted) await worker.ExecuteTask;
                    await Task.Delay(50, timeout.Token);
                }
            }
            await worker.StopAsync(timeout.Token);
            await using var attempts = new NpgsqlCommand($"SELECT last_value FROM wake_failure_{suffix}", connection);
            Assert.True((long)(await attempts.ExecuteScalarAsync(token))! >= 2);
        }
        finally
        {
            await using (var drop = new NpgsqlCommand($"""
                DROP TRIGGER IF EXISTS wake_failure_{suffix} ON conversation_wakes;
                DROP FUNCTION IF EXISTS wake_failure_{suffix}();
                DROP SEQUENCE IF EXISTS wake_failure_{suffix};
                """, connection))
                await drop.ExecuteNonQueryAsync(CancellationToken.None);
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task WakeCannotSteerOrJoinAnotherExecutionScope()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"scope-wakes-{Guid.NewGuid():N}", "Scope owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var origin = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var wake = Guid.NewGuid();
        var isolatedRun = Guid.NewGuid();
        var isolatedScope = Guid.NewGuid();
        var now = DateTime.UtcNow;
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, agent, conversation, origin, tool);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var setup = new NpgsqlCommand("""
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@origin;
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                VALUES (@wake,@owner,@conversation,'timer',@tool,'Ordinary task timer',@at);
                INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                VALUES (@scope,@owner,@conversation,'isolated',@run);
                INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,request_id,status,started_at)
                VALUES (@run,@owner,@conversation,@scope,'isolated-test','running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','Unrelated isolated task');
                """, connection))
            {
                setup.Parameters.AddWithValue("origin", origin);
                setup.Parameters.AddWithValue("owner", owner.Id);
                setup.Parameters.AddWithValue("conversation", conversation);
                setup.Parameters.AddWithValue("tool", tool);
                setup.Parameters.AddWithValue("wake", wake);
                setup.Parameters.AddWithValue("at", now.AddMinutes(-1));
                setup.Parameters.AddWithValue("scope", isolatedScope);
                setup.Parameters.AddWithValue("run", isolatedRun);
                await setup.ExecuteNonQueryAsync(token);
            }
            Assert.Null(await store.PeekDueAsync(now, token));
            Assert.Null(await store.ReserveSteeringAsync(owner.Id, wake, isolatedRun, token));
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(await ClaimAsync(cs, isolatedRun), now, token));
            await using (var finish = new NpgsqlCommand(
                "UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run", connection))
            {
                finish.Parameters.AddWithValue("run", isolatedRun);
                await finish.ExecuteNonQueryAsync(token);
            }
            var queued = Require(await store.TryQueueDueRunAsync(owner.Id, conversation, "llama.cpp", null, now, token));
            await using var verify = new NpgsqlCommand("""
                SELECT continuation.execution_scope_id=origin.execution_scope_id
                FROM runs continuation JOIN runs origin ON origin.id=@origin WHERE continuation.id=@run;
                """, connection);
            verify.Parameters.AddWithValue("origin", origin);
            verify.Parameters.AddWithValue("run", queued.RunId);
            Assert.Equal(true, await verify.ExecuteScalarAsync(token));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ExplicitStopRevokesExistingTimersAndLateJobNotificationsWithoutErasingEvidence()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"stop-wakes-{Guid.NewGuid():N}", "Stop owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        using var signal = new ConversationWakeSignal();
        var store = new ConversationWakeStore(config, signal);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        var tool = Guid.NewGuid();
        var job = Guid.NewGuid();
        var timer = Guid.NewGuid();
        var nextRun = Guid.NewGuid();
        var now = DateTime.UtcNow;
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, agent, conversation, run, tool);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                VALUES (@id,@owner,@conversation,'timer',@tool,'Continue task',@at);
                """, connection))
            {
                insert.Parameters.AddWithValue("id", timer);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation);
                insert.Parameters.AddWithValue("tool", tool);
                insert.Parameters.AddWithValue("at", now.AddMinutes(-1));
                await insert.ExecuteNonQueryAsync(token);
            }
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                Assert.NotNull(await ConversationStop.StopRunAsync(connection, transaction, owner.Id, run, token));
                await transaction.CommitAsync(token);
            }
            // Both job creation and completion notification happen after cancellation.
            await InsertCompletedExecJobAsync(cs, owner.Id, agent, conversation, run, job, true);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await store.EnqueueExecCompletionAsync(connection, transaction, job, owner.Id,
                    conversation, "printf complete", "succeeded", now.AddMinutes(-1), 0, null, 8, 0, token);
                await transaction.CommitAsync(token);
            }
            Assert.Null(await store.PeekDueAsync(now, token));
            Assert.Null(await store.TryQueueDueRunAsync(owner.Id, conversation, "llama.cpp", null, now, token));
            Assert.Equal(TimeSpan.FromSeconds(10), await store.NextWakeDelayAsync(now, TimeSpan.FromSeconds(10), token));
            await using (var resume = new NpgsqlCommand("""
                INSERT INTO runs(id,owner_user_id,conversation_id,request_id,status,started_at)
                VALUES (@run,@owner,@conversation,'explicit-resumption','running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','A new request');
                """, connection))
            {
                resume.Parameters.AddWithValue("run", nextRun);
                resume.Parameters.AddWithValue("owner", owner.Id);
                resume.Parameters.AddWithValue("conversation", conversation);
                await resume.ExecuteNonQueryAsync(token);
            }
            Assert.Null(await store.ReserveSteeringAsync(owner.Id, timer, nextRun, token));
            var claim = await ClaimAsync(cs, nextRun);
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(claim, now, token));
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(claim, now, token, passiveOnly: true));
            await using var evidence = new NpgsqlCommand($$"""
                SELECT count(*),count(delivered_at),count(*) FILTER(WHERE {{ConversationWakeStore.HoldsOneShotHistorySql}})
                FROM conversation_wakes wake WHERE conversation_id=@conversation;
                """, connection);
            evidence.Parameters.AddWithValue("conversation", conversation);
            await using var reader = await evidence.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(2L, reader.GetInt64(0));
            Assert.Equal(0L, reader.GetInt64(1));
            Assert.Equal(0L, reader.GetInt64(2));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RestartInterruptionWaitsForNaturalTurnButGenuineCompletionStillWakes()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"passive-restart-{Guid.NewGuid():N}", "Restart owner");
        var owner = await TestDatabase.InitializeAsync(config);
        using var signal = new ConversationWakeSignal();
        using var runSignal = new RunWorkerWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        var job = Guid.NewGuid();
        try
        {
            await InsertRunningToolAsync(cs, owner.Id, agent, conversation, run, Guid.NewGuid());
            await InsertCompletedExecJobAsync(cs, owner.Id, agent, conversation, run, job, false);
            var store = new ConversationWakeStore(config, signal);
            var now = DateTime.UtcNow;
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var update = new NpgsqlCommand("""
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                    UPDATE exec_jobs SET status='interrupted',exit_code=NULL,error='Server stopped' WHERE id=@job;
                    INSERT INTO conversation_wakes(id, owner_user_id, conversation_id, kind, source_id, content, wake_at)
                    SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',gen_random_uuid(),
                           '[Harness execution runtime started]',clock_timestamp()-interval '1 minute'
                    FROM exec_jobs WHERE id=@job;
                    """, connection, transaction);
                update.Parameters.AddWithValue("run", run);
                update.Parameters.AddWithValue("job", job);
                await update.ExecuteNonQueryAsync();
                await store.EnqueueExecCompletionAsync(connection, transaction, job, owner.Id, conversation,
                    "synthetic job", "interrupted", now.AddMinutes(-1), null, "Server stopped", 0, 0, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.Null(await store.PeekDueAsync(now, CancellationToken.None));
            Assert.Null(await store.TryQueueDueRunAsync(owner.Id, conversation, "llama.cpp", null, now, CancellationToken.None));
            Assert.Equal(TimeSpan.FromSeconds(10), await store.NextWakeDelayAsync(now, TimeSpan.FromSeconds(10), CancellationToken.None));
            var admission = new ConversationTurnAdmissionService(config,
                new ProviderPluginDescriptorCatalog([new TestChatPlugin()]), runSignal, broadcaster);
            var admitted = await admission.AdmitAsync(owner.Id, conversation, "New user request", "after-restart", null, CancellationToken.None);
            Assert.NotEqual(ConversationTurnAdmissionStatus.WakePending, admitted.Status);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var select = new NpgsqlCommand("SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", connection);
                select.Parameters.AddWithValue("id", conversation);
                var nextRun = Assert.IsType<Guid>(await select.ExecuteScalarAsync());
                await using var start = new NpgsqlCommand("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@id", connection);
                start.Parameters.AddWithValue("id", nextRun);
                await start.ExecuteNonQueryAsync();
                var claim = await ClaimAsync(cs, nextRun);
                var delivered = await store.TryDeliverAtProviderBoundaryAsync(claim, now.AddMinutes(1), CancellationToken.None);
                Assert.NotNull(delivered);
                Assert.Equal(2, delivered.Count);
                Assert.Contains("[Harness background job interrupted]", delivered.Content);
                Assert.Contains("Do not resume finished work", delivered.Content);
                Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(claim, now.AddMinutes(1), CancellationToken.None));
                await using var finish = new NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@id", connection);
                finish.Parameters.AddWithValue("id", nextRun);
                await finish.ExecuteNonQueryAsync();
            }
            var completedJob = Guid.NewGuid();
            // Use another conversation fixture to keep unique tool sequences intact.
            var otherConversation = Guid.NewGuid();
            var otherRun = Guid.NewGuid();
            var otherAgent = Guid.NewGuid();
            await InsertRunningToolAsync(cs, owner.Id, otherAgent, otherConversation, otherRun, Guid.NewGuid());
            await InsertCompletedExecJobAsync(cs, owner.Id, otherAgent, otherConversation, otherRun, completedJob, false);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var finish = new NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@id", connection, transaction);
                finish.Parameters.AddWithValue("id", otherRun);
                await finish.ExecuteNonQueryAsync();
                await store.EnqueueExecCompletionAsync(connection, transaction, completedJob, owner.Id, otherConversation,
                    "synthetic job", "succeeded", now.AddMinutes(-1), 0, null, 0, 0, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.NotNull(await store.TryQueueDueRunAsync(owner.Id, otherConversation, "llama.cpp", null, now, CancellationToken.None));
            Assert.Null(await store.TryQueueDueRunAsync(owner.Id, otherConversation, "llama.cpp", null, now, CancellationToken.None));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // Chat's "Paused until …" notice: the timer is readable with its reason by its owner only, and Cancel removes it.
    [PostgreSqlFact]
    public async Task ThePendingTimerIsReadWithItsReasonByItsOwnerAndCancelledOnce()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"wake-pending-{Guid.NewGuid():N}", "Wake Pending User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"wake-pending-other-{Guid.NewGuid():N}", "Other Wake User"));
        var (agentId, conversationId, runId, executionId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var wakeSignal = new ConversationWakeSignal();
        var token = TestContext.Current.CancellationToken;
        try
        {
            await InsertRunningToolAsync(connectionString, owner.Id, agentId, conversationId, runId, executionId);
            Assert.Equal((true, null), await ConversationWakeEndpoints.ReadPendingAsync(connectionString, owner.Id, conversationId, token));
            var now = DateTime.UtcNow;
            var scheduled = await new ConversationWakeStore(configuration, wakeSignal).ScheduleYieldAsync(
                await ClaimAsync(connectionString, runId), executionId,
                new YieldUntilTool.Arguments(3_600, null, "Check the deployment."), now, token);

            var (found, wake) = await ConversationWakeEndpoints.ReadPendingAsync(connectionString, owner.Id, conversationId, token);
            Assert.True(found);
            Assert.Equal((scheduled.WakeId, "Check the deployment."), (wake!.Id, wake.Reason));
            Assert.InRange(Math.Abs((wake.WakeAt - now.AddSeconds(3_600)).TotalMilliseconds), 0, 1);
            // Another account sees no such conversation and cannot cancel its timer.
            Assert.Equal((false, null), await ConversationWakeEndpoints.ReadPendingAsync(connectionString, other.Id, conversationId, token));
            Assert.False(await ConversationWakeEndpoints.CancelPendingAsync(connectionString, other.Id, conversationId, scheduled.WakeId, token));
            Assert.False(await ConversationWakeEndpoints.CancelPendingAsync(connectionString, owner.Id, Guid.NewGuid(), scheduled.WakeId, token));

            Assert.True(await ConversationWakeEndpoints.CancelPendingAsync(connectionString, owner.Id, conversationId, scheduled.WakeId, token));
            Assert.Equal((true, null), await ConversationWakeEndpoints.ReadPendingAsync(connectionString, owner.Id, conversationId, token));
            Assert.False(await ConversationWakeEndpoints.CancelPendingAsync(connectionString, owner.Id, conversationId, scheduled.WakeId, token));

            // The agent is told: a passive notice takes the timer's place. It starts no run, and the conversation's next turn
            // takes it at its input, once.
            var store = new ConversationWakeStore(configuration, wakeSignal);
            Assert.Null(await store.PeekDueAsync(owner.Id, now.AddHours(2), token));
            var claim = await ClaimAsync(connectionString, runId);
            var notice = await store.TryDeliverAtProviderBoundaryAsync(claim, DateTime.UtcNow.AddSeconds(5), token, passiveOnly: true);
            Assert.NotNull(notice);
            Assert.Contains(YieldUntilTool.CancelledContent(scheduled.WakeId), notice.Content, StringComparison.Ordinal);
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(claim, DateTime.UtcNow.AddSeconds(5), token, passiveOnly: true));

            Assert.Equal("Check it.", ConversationWakeEndpoints.Reason("[Harness timer elapsed]\nWake reason\nReason: Check it.\n\nContinue."));
            Assert.Null(ConversationWakeEndpoints.Reason("[Harness timer elapsed]\nNo reason line."));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    // A queued message and a timer on one conversation (docs/api.md#the-message-queue): the queue wins. The run that
    // paused itself ends, and that commit sends the person's queued message as the next turn, although the timer is
    // already due; the timer is kept (still shown as "Paused until …", still cancellable) and resumes the conversation
    // only once the queue has drained and the conversation is idle.
    [PostgreSqlFact]
    public async Task AQueuedMessageIsSentBeforeADueTimerWhichStaysPendingUntilTheQueueHasDrained()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"wake-queue-{Guid.NewGuid():N}", "Wake Queue User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var (agentId, conversationId, runId, executionId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var wakeSignal = new ConversationWakeSignal();
        var token = TestContext.Current.CancellationToken;
        async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync(token))!;
        }
        Task<Guid> ActiveRunAsync() => ScalarAsync<Guid>(
            "SELECT id FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running')", ("conversation", conversationId));
        Task<long> EndAsync(Guid run) => ScalarAsync<long>(
            "WITH ended AS (UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run RETURNING 1) SELECT count(*) FROM ended", ("run", run));
        try
        {
            await InsertRunningToolAsync(connectionString, owner.Id, agentId, conversationId, runId, executionId);
            var store = new ConversationWakeStore(configuration, wakeSignal);
            var now = DateTime.UtcNow;
            // The run pauses itself with a timer that is already due when it ends, and two messages wait behind it.
            var scheduled = await store.ScheduleYieldAsync(await ClaimAsync(connectionString, runId), executionId,
                new YieldUntilTool.Arguments(60, null, "Check the deployment."), now.AddHours(-1), token);
            await ScalarAsync<long>("""
                WITH queued AS (
                    INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,@run,entry.request_id,entry.content,'queued','pending',clock_timestamp()+entry.position*interval '1 millisecond'
                    FROM (VALUES ('queue-1','First follow-up',1),('queue-2','Second follow-up',2)) entry(request_id,content,position)
                    RETURNING 1)
                SELECT count(*) FROM queued
                """, ("owner", owner.Id), ("conversation", conversationId), ("run", runId));

            foreach (var (requestId, content) in new[] { ("queue-1", "First follow-up"), ("queue-2", "Second follow-up") })
            {
                Assert.Equal(1L, await EndAsync(await ActiveRunAsync()));
                // The queued message is the next turn; the due timer starts nothing while that turn is active and is not lost.
                var next = await ActiveRunAsync();
                Assert.Equal((requestId, false, content), (
                    await ScalarAsync<string>("SELECT request_id FROM runs WHERE id=@run", ("run", next)),
                    await ScalarAsync<bool>($"SELECT {(global::RunResponse.WakeSql("runs"))} FROM runs WHERE id=@run", ("run", next)),
                    await ScalarAsync<string>("SELECT content FROM messages WHERE run_id=@run AND run_sequence=0", ("run", next))));
                Assert.Null(await store.TryQueueDueRunAsync(owner.Id, conversationId, "llama.cpp", null, now, token));
                var (found, pending) = await ConversationWakeEndpoints.ReadPendingAsync(connectionString, owner.Id, conversationId, token);
                Assert.True(found);
                Assert.Equal((scheduled.WakeId, "Check the deployment."), (pending!.Id, pending.Reason));
            }

            // The queue has drained: the last turn's end starts nothing, and the timer now resumes the conversation as a wake turn.
            Assert.Equal(1L, await EndAsync(await ActiveRunAsync()));
            Assert.Equal(0L, await ScalarAsync<long>(
                "SELECT count(*) FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running')", ("conversation", conversationId)));
            var resumed = Require(await store.TryQueueDueRunAsync(owner.Id, conversationId, "llama.cpp", null, now, token));
            Assert.True(await ScalarAsync<bool>($"SELECT {(global::RunResponse.WakeSql("runs"))} FROM runs WHERE id=@run", ("run", resumed.RunId)));
            Assert.Equal((true, null), await ConversationWakeEndpoints.ReadPendingAsync(connectionString, owner.Id, conversationId, token));
            Assert.False(await ConversationWakeEndpoints.CancelPendingAsync(connectionString, owner.Id, conversationId, scheduled.WakeId, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task YieldIsAtomicPrioritizedAndAdmittedAsOneSilentFollowUpTurn()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"wake-{Guid.NewGuid():N}", "Wake Test User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        using var wakeSignal = new ConversationWakeSignal();
        using var runSignal = new RunWorkerWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        try
        {
            await InsertRunningToolAsync(
                connectionString, owner.Id, agentId, conversationId, runId, executionId);
            var store = new ConversationWakeStore(configuration, wakeSignal);
            var now = DateTime.UtcNow;
            var scheduled = await store.ScheduleYieldAsync(
                await ClaimAsync(connectionString, runId),
                executionId,
                new YieldUntilTool.Arguments(60, null, "Resume the deployment review."),
                now,
                TestContext.Current.CancellationToken);

            await using (var verify = new NpgsqlConnection(connectionString))
            {
                await verify.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT execution.status, execution.provider_result_content,
                           wake.kind, wake.wake_at, wake.delivered_at
                    FROM tool_executions execution
                    INNER JOIN conversation_wakes wake
                        ON wake.source_id=execution.id AND wake.kind='timer'
                    WHERE execution.id=@execution_id;
                    """, verify);
                command.Parameters.AddWithValue("execution_id", executionId);
                await using var reader = await command.ExecuteReaderAsync(
                    TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.Contains(scheduled.WakeId.ToString(), reader.GetString(1),
                    StringComparison.OrdinalIgnoreCase);
                Assert.Equal("timer", reader.GetString(2));
                Assert.InRange(
                    Math.Abs((reader.GetDateTime(3) - now.AddSeconds(60)).Ticks),
                    0,
                    TimeSpan.TicksPerMillisecond);
                Assert.True(reader.IsDBNull(4));
            }

            await MakeRunTerminalAndWakeDueAsync(
                connectionString, runId, scheduled.WakeId, now.AddMinutes(-1));
            var descriptors = new ProviderPluginDescriptorCatalog(
                [new TestChatPlugin()]);
            var admission = new ConversationTurnAdmissionService(
                configuration, descriptors, runSignal, broadcaster);
            var blocked = await admission.AdmitAsync(
                owner.Id, conversationId, "User message waiting behind the wake.",
                "queued-user", null, TestContext.Current.CancellationToken);
            Assert.Equal(ConversationTurnAdmissionStatus.WakePending, blocked.Status);

            var queued = await store.TryQueueDueRunAsync(
                owner.Id, conversationId, "llama.cpp", null, now,
                TestContext.Current.CancellationToken);
            Assert.NotNull(queued);
            await using (var verify = new NpgsqlConnection(connectionString))
            {
                await verify.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT run.status, message.role, message.content,
                           wake.delivery_kind, wake.delivered_run_id
                    FROM runs run
                    INNER JOIN messages message
                        ON message.run_id=run.id AND message.run_sequence=0
                    INNER JOIN conversation_wakes wake
                        ON wake.id=@wake_id
                    WHERE run.id=@run_id;
                    """, verify);
                command.Parameters.AddWithValue("wake_id", scheduled.WakeId);
                command.Parameters.AddWithValue("run_id", queued!.RunId);
                await using var reader = await command.ExecuteReaderAsync(
                    TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal("queued", reader.GetString(0));
                Assert.Equal("user", reader.GetString(1));
                Assert.Contains("Harness timer elapsed", reader.GetString(2),
                    StringComparison.Ordinal);
                Assert.Equal("turn", reader.GetString(3));
                Assert.Equal(queued.RunId, reader.GetGuid(4));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ExecCompletionCanBeObservedOrSteeredExactlyOnce()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"wake-exec-{Guid.NewGuid():N}", "Wake Exec User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        using var wakeSignal = new ConversationWakeSignal();
        try
        {
            await InsertRunningToolAsync(
                connectionString, owner.Id, agentId, conversationId, runId, executionId);
            await InsertCompletedExecJobAsync(
                connectionString, owner.Id, agentId, conversationId, runId,
                jobId, steerOnComplete: true);
            var store = new ConversationWakeStore(configuration, wakeSignal);
            var completedAt = DateTime.UtcNow.AddSeconds(-5);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(
                    TestContext.Current.CancellationToken);
                await store.EnqueueExecCompletionAsync(
                    connection, transaction, jobId, owner.Id, conversationId,
                    "printf complete", "succeeded", completedAt, 0, null, 8, 0,
                    TestContext.Current.CancellationToken);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }

            var candidate = await store.PeekDueAsync(
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.NotNull(candidate);
            Assert.Equal(runId, candidate!.ActiveRunId);
            Assert.Contains(jobId.ToString(), candidate.Wakes[0].Content,
                StringComparison.OrdinalIgnoreCase);

            var claim = await ClaimAsync(connectionString, runId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RunWorker.PersistStructuredToolCompletedAsync(
                connectionString, claim, Guid.NewGuid(), "terminal job read", "succeeded", null,
                TestContext.Current.CancellationToken, jobId));
            Assert.NotNull(await store.PeekDueAsync(
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken));
            // A failed persistence statement must roll back both result and observation.
            await Assert.ThrowsAsync<PostgresException>(() => RunWorker.PersistStructuredToolCompletedAsync(
                connectionString, claim, executionId, "terminal job read", "invalid-status", null,
                TestContext.Current.CancellationToken, jobId));
            Assert.NotNull(await store.PeekDueAsync(
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken));
            await RunWorker.PersistStructuredToolCompletedAsync(
                connectionString, claim, executionId, "terminal job read", "succeeded", null,
                TestContext.Current.CancellationToken, jobId);
            Assert.Null(await store.PeekDueAsync(
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken));

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT delivery_kind, delivered_run_id
                FROM conversation_wakes
                WHERE kind='exec_job' AND source_id=@job_id;
                """, verify);
            command.Parameters.AddWithValue("job_id", jobId);
            await using var reader = await command.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal("observed", reader.GetString(0));
            Assert.Equal(runId, reader.GetGuid(1));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ExecCompletionDefaultsToSafeProviderBoundaryInsteadOfNativeSteering()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"wake-boundary-{Guid.NewGuid():N}", "Wake Boundary User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        using var wakeSignal = new ConversationWakeSignal();
        try
        {
            await InsertRunningToolAsync(
                connectionString, owner.Id, agentId, conversationId, runId, Guid.NewGuid());
            await InsertCompletedExecJobAsync(
                connectionString, owner.Id, agentId, conversationId, runId,
                jobId, steerOnComplete: false);
            var store = new ConversationWakeStore(configuration, wakeSignal);
            var completedAt = DateTime.UtcNow.AddMinutes(-1);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(
                    TestContext.Current.CancellationToken);
                await store.EnqueueExecCompletionAsync(
                    connection, transaction, jobId, owner.Id, conversationId,
                    "printf boundary", "succeeded", completedAt, 0, null, 8, 0,
                    TestContext.Current.CancellationToken);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }

            Assert.Null(await store.PeekDueAsync(
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken));

            var delivery = await store.TryDeliverAtProviderBoundaryAsync(
                await ClaimAsync(connectionString, runId),
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.NotNull(delivery);
            Assert.Equal(1, delivery!.Count);
            Assert.Contains(jobId.ToString(), delivery.Content,
                StringComparison.OrdinalIgnoreCase);
            Assert.Null(await store.TryDeliverAtProviderBoundaryAsync(
                await ClaimAsync(connectionString, runId),
                completedAt.AddSeconds(2), TestContext.Current.CancellationToken));

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT wake.delivery_kind, wake.delivered_run_id,
                       message.role, message.content
                FROM conversation_wakes wake
                INNER JOIN messages message
                  ON message.run_id=@run_id AND message.run_sequence=0
                WHERE wake.source_id=@job_id;
                """, verify);
            command.Parameters.AddWithValue("run_id", runId);
            command.Parameters.AddWithValue("job_id", jobId);
            await using var reader = await command.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal("boundary", reader.GetString(0));
            Assert.Equal(runId, reader.GetGuid(1));
            Assert.Equal("user", reader.GetString(2));
            Assert.Contains("Harness event delivered between provider calls", reader.GetString(3),
                StringComparison.Ordinal);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task WakeTurnsPreserveAndSeparateChannelOriginProvenance()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"wake-origin-{Guid.NewGuid():N}", "Wake Origin User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var originEventId = Guid.NewGuid();
        using var wakeSignal = new ConversationWakeSignal();
        try
        {
            await InsertRunningToolAsync(
                connectionString, owner.Id, agentId, conversationId, runId, executionId);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO channel_accounts (
                        id, state_namespace, name, type, configuration,
                        authentication_state, enabled)
                    VALUES (@account, @owner, 'Wake origin', 'cloak', '{}'::jsonb,
                            'authenticated', TRUE);
                    INSERT INTO channel_inbound_events (
                        id, owner_user_id, account_id, event_key, kind,
                        conversation_kind, native_scope_id,
                        native_conversation_id, native_user_id,
                        native_message_id, native_group_id, content,
                        status, disposition, conversation_id, run_id)
                    VALUES (@origin, @owner, @account, 'message:wake-origin', 'message',
                            'group', 'server', 'channel', 'allowed',
                            'wake-origin', 'group', 'schedule work',
                            'admitted', 'turn_admitted', @conversation, @run);
                    UPDATE runs SET channel_origin_event_id=@origin WHERE id=@run;
                    """, connection);
                command.Parameters.AddWithValue("account", accountId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("origin", originEventId);
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("run", runId);
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            var store = new ConversationWakeStore(configuration, wakeSignal);
            var now = DateTime.UtcNow;
            var scheduled = await store.ScheduleYieldAsync(
                await ClaimAsync(connectionString, runId), executionId,
                new YieldUntilTool.Arguments(1, null, "Resume channel work."), now,
                TestContext.Current.CancellationToken);
            var webWakeId = Guid.NewGuid();
            var webJobId = Guid.NewGuid();
            await InsertCompletedExecJobAsync(connectionString, owner.Id, agentId,
                conversationId, runId, webJobId, false);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO conversation_wakes (
                        id, owner_user_id, conversation_id, kind, source_id,
                        content, wake_at)
                    VALUES (@id, @owner, @conversation, 'exec_job', @job,
                            '[Harness Web-origin event]', @wake_at);
                    UPDATE runs
                    SET status='succeeded', completed_at=clock_timestamp()
                    WHERE id=@run;
                    UPDATE conversation_wakes
                    SET wake_at=@channel_wake_at
                    WHERE id=@channel_wake;
                    """, connection);
                command.Parameters.AddWithValue("id", webWakeId);
                command.Parameters.AddWithValue("job", webJobId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("wake_at", now.AddMinutes(-1));
                command.Parameters.AddWithValue("run", runId);
                command.Parameters.AddWithValue("channel_wake", scheduled.WakeId);
                command.Parameters.AddWithValue("channel_wake_at", now.AddMinutes(-2));
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            var candidate = await store.PeekDueAsync(
                now, TestContext.Current.CancellationToken);
            Assert.NotNull(candidate);
            Assert.Equal(originEventId, candidate!.ChannelOriginEventId);
            Assert.Single(candidate.Wakes);
            var channelRun = Require(await store.TryQueueDueRunAsync(
                owner.Id, conversationId, "llama.cpp", originEventId, now,
                TestContext.Current.CancellationToken));

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT r.channel_origin_event_id,
                           (SELECT count(*) FROM conversation_wakes
                            WHERE delivered_run_id=r.id),
                           (SELECT delivered_at IS NULL FROM conversation_wakes
                            WHERE id=@web_wake)
                    FROM runs r WHERE r.id=@run;
                    """, connection);
                command.Parameters.AddWithValue("run", channelRun.RunId);
                command.Parameters.AddWithValue("web_wake", webWakeId);
                await using var reader = await command.ExecuteReaderAsync(
                    TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal(originEventId, reader.GetGuid(0));
                Assert.Equal(1L, reader.GetInt64(1));
                Assert.True(reader.GetBoolean(2));
            }

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    UPDATE runs
                    SET status='succeeded', completed_at=clock_timestamp()
                    WHERE id=@run;
                    """, connection);
                command.Parameters.AddWithValue("run", channelRun.RunId);
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var webCandidate = await store.PeekDueAsync(
                now, TestContext.Current.CancellationToken);
            Assert.NotNull(webCandidate);
            Assert.Null(webCandidate!.ChannelOriginEventId);
            var webRun = Require(await store.TryQueueDueRunAsync(
                owner.Id, conversationId, "llama.cpp", null, now,
                TestContext.Current.CancellationToken));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand(
                    "SELECT channel_origin_event_id FROM runs WHERE id=@run", connection);
                command.Parameters.AddWithValue("run", webRun.RunId);
                Assert.Equal(DBNull.Value, await command.ExecuteScalarAsync(
                    TestContext.Current.CancellationToken));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task WorkerSteersCapableActiveRunWithoutQueuingAnotherRun()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"wake-steer-{Guid.NewGuid():N}", "Wake Steer User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        using var wakeSignal = new ConversationWakeSignal();
        using var runSignal = new RunWorkerWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var steering = new RunSteeringCoordinator();
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        try
        {
            await InsertRunningToolAsync(
                connectionString, owner.Id, agentId, conversationId, runId, Guid.NewGuid());
            await InsertCompletedExecJobAsync(
                connectionString, owner.Id, agentId, conversationId, runId,
                jobId, steerOnComplete: true);
            var store = new ConversationWakeStore(configuration, wakeSignal);
            var completedAt = DateTime.UtcNow.AddMinutes(-1);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(
                    TestContext.Current.CancellationToken);
                await store.EnqueueExecCompletionAsync(
                    connection, transaction, jobId, owner.Id, conversationId,
                    new string('x', 298) + "😀 command", "succeeded", completedAt, 0,
                    new string('e', 298) + "😀 error", 7, 0,
                    TestContext.Current.CancellationToken);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }

            var candidate = await store.PeekDueAsync(DateTime.UtcNow, TestContext.Current.CancellationToken);
            var offered = Assert.Single(Assert.IsType<ConversationWakeCandidate>(candidate).Wakes);
            Assert.Contains("Command: " + new string('x', 298) + "…", offered.Content, StringComparison.Ordinal);
            Assert.Contains("Error: " + new string('e', 298) + "…", offered.Content, StringComparison.Ordinal);
            Assert.Equal(offered.Content, await store.ReserveSteeringAsync(owner.Id, offered.Id, runId, TestContext.Current.CancellationToken));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await store.EnqueueExecCompletionAsync(connection, transaction, jobId, owner.Id, conversationId,
                    "updated diagnostic", "succeeded", completedAt, 0, null, 99, 0, TestContext.Current.CancellationToken);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }
            Assert.Equal(offered.Content, await store.ReserveSteeringAsync(owner.Id, offered.Id, runId, TestContext.Current.CancellationToken));
            using var lane = steering.Register(runId);
            var worker = new ConversationWakeWorker(
                store,
                wakeSignal,
                runSignal,
                steering,
                new ProviderPluginDescriptorCatalog([new TestChatPlugin()]),
                broadcaster,
                readiness,
                RecoveredRuntime(),
                TimeProvider.System,
                NullLogger<ConversationWakeWorker>.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StartAsync(timeout.Token);
            await using (var instructions = lane.ReadAllAsync(timeout.Token).GetAsyncEnumerator())
            {
                Assert.True(await instructions.MoveNextAsync());
                Assert.Contains(jobId.ToString(), instructions.Current.Content,
                    StringComparison.OrdinalIgnoreCase);
                instructions.Current.Accept();
            }
            await WaitForDeliveryAsync(connectionString, jobId, "steer", timeout.Token);
            await worker.StopAsync(timeout.Token);

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT
                    (SELECT count(*) FROM runs
                     WHERE conversation_id=@conversation_id),
                    (SELECT content FROM messages
                     WHERE run_id=@run_id AND role='user');
                """, verify);
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("run_id", runId);
            await using var reader = await command.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Contains("Harness event delivered during this turn", reader.GetString(1),
                StringComparison.Ordinal);
        }
        finally
        {
            steering.Complete(runId);
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task InsertRunningToolAsync(
        string connectionString,
        Guid ownerUserId,
        Guid agentId,
        Guid conversationId,
        Guid runId,
        Guid executionId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent_id, @owner_user_id, 'Wake Agent', 'Work carefully.');

            INSERT INTO conversations (
                id, owner_user_id, agent_id, title, provider_id, selected_model)
            SELECT @conversation_id, @owner_user_id, @agent_id, 'Wake conversation',
                   id, model
            FROM providers
            WHERE id=harness_effective_chat_provider(@owner_user_id);

            INSERT INTO runs (
                id, owner_user_id, conversation_id, request_id, status,
                started_at)
            VALUES (
                @run_id, @owner_user_id, @conversation_id, 'wake-origin',
                'running', clock_timestamp());

            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id,
                run_sequence, role, content)
            VALUES (
                @message_id, @owner_user_id, @conversation_id, @run_id,
                0, 'user', 'Schedule a wake.');

            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, command, status,
                requested_at, started_at)
            VALUES (
                @execution_id, @owner_user_id, @agent_id, @conversation_id,
                @run_id, 1, 1, 'yield-call', 'yield_until', 'running',
                clock_timestamp(), clock_timestamp());
            """, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("message_id", Guid.NewGuid());
        command.Parameters.AddWithValue("execution_id", executionId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task InsertCompletedExecJobAsync(
        string connectionString,
        Guid ownerUserId,
        Guid agentId,
        Guid conversationId,
        Guid runId,
        Guid jobId,
        bool steerOnComplete)
    {
        var executionId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH lifecycle AS (SELECT clock_timestamp() AS value)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, command, status,
                stdout, stderr, exit_code, requested_at, started_at, completed_at)
            SELECT @execution_id, @owner_user_id, @agent_id, @conversation_id,
                   @run_id, 2, 2, 'background-call', 'printf complete',
                   'succeeded', '', '', 0, value, value, value
            FROM lifecycle;

            INSERT INTO exec_jobs (
                id, owner_user_id, agent_id, conversation_id,
                originating_run_id, tool_execution_id, command,
                steer_on_complete, status, started_at, completed_at, exit_code)
            VALUES (
                @job_id, @owner_user_id, @agent_id, @conversation_id,
                @run_id, @execution_id, 'printf complete',
                @steer_on_complete, 'succeeded', clock_timestamp(),
                clock_timestamp(), 0);
            """, connection);
        command.Parameters.AddWithValue("execution_id", executionId);
        command.Parameters.AddWithValue("job_id", jobId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("steer_on_complete", steerOnComplete);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static T Require<T>(T? value) where T : class
    {
        Assert.NotNull(value);
        return value!;
    }

    private static async Task<RunWorker.RunClaim> ClaimAsync(
        string connectionString,
        Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT run.id, run.owner_user_id, run.conversation_id,
                   run.provider_id, run.provider_name,
                   run.provider_type, run.provider_base_url, run.provider_model,
                   run.provider_reasoning_effort,
                   run.provider_request_timeout_seconds,
                   run.provider_configuration::text, conversation.agent_id, false
            FROM runs run
            INNER JOIN conversations conversation
                ON conversation.id=run.conversation_id
               AND conversation.owner_user_id=run.owner_user_id
            WHERE run.id=@run_id;
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        await using var reader = await command.ExecuteReaderAsync(
            TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(3), reader.GetString(4), reader.GetString(5),
            reader.IsDBNull(6) ? null : new Uri(reader.GetString(6)),
            reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
            TimeSpan.FromSeconds(reader.GetInt32(9)), reader.GetString(10),
            reader.GetGuid(11), reader.GetBoolean(12));
    }

    private static async Task MakeRunTerminalAndWakeDueAsync(
        string connectionString,
        Guid runId,
        Guid wakeId,
        DateTime dueAt)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs
            SET status='succeeded', completed_at=GREATEST(clock_timestamp(), started_at)
            WHERE id=@run_id;
            UPDATE conversation_wakes SET wake_at=@due_at WHERE id=@wake_id;
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("wake_id", wakeId);
        command.Parameters.AddWithValue("due_at", dueAt);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task WaitForDeliveryAsync(
        string connectionString,
        Guid sourceId,
        string deliveryKind,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT delivery_kind FROM conversation_wakes
                WHERE source_id=@source_id;
                """, connection);
            command.Parameters.AddWithValue("source_id", sourceId);
            if (await command.ExecuteScalarAsync(cancellationToken) is string value
                && value == deliveryKind)
                return;
            await Task.Delay(20, cancellationToken);
        }
    }

    internal sealed class TestChatPlugin :
        IProviderPlugin,
        IProviderChatCapability,
        IProviderTurnExecutor,
        IProviderPromptMetricsCapability,
        IProviderModelCatalogCapability,
        IProviderDeferredToolExecutionCapability,
        IProviderRunSteeringCapability
    {
        public string ProviderType => "llama.cpp";
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(
            "llama.cpp", "Test chat",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools |
            ProviderCapabilities.PromptMetrics |
            ProviderCapabilities.ModelCatalog |
            ProviderCapabilities.DeferredToolExecution |
            ProviderCapabilities.RunSteering,
            []);

        public Task<HarnessTurnResult> ExecuteTurnAsync(
            ProviderConfig provider,
            HarnessTurnRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
