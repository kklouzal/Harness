using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class InterruptedRunRecoveryTests
{
    [PostgreSqlFact]
    public async Task StartupRecoveryQueuesOneDurableContinuationWithOriginalChannelOrigin()
    {
        var fixture = await CreateFixtureAsync();
        try
        {
            await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
            await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
            await VerifyRecoveryAsync(fixture);

            using var signal = new ConversationWakeSignal();
            var store = new ConversationWakeStore(fixture.Configuration, signal);
            var queued = await store.TryQueueDueRunAsync(
                fixture.Owner, fixture.Conversation, "llama.cpp", fixture.Origin,
                DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.NotNull(queued);
            Assert.Null(await store.TryQueueDueRunAsync(
                fixture.Owner, fixture.Conversation, "llama.cpp", fixture.Origin,
                DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken));
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT r.channel_origin_event_id, r.status, m.content,
                       w.delivery_kind, w.delivered_run_id
                FROM runs r
                JOIN messages m ON m.run_id=r.id AND m.run_sequence=0
                JOIN conversation_wakes w ON w.source_id=@original AND w.kind='runtime'
                WHERE r.id=@queued;
                """, connection);
            command.Parameters.AddWithValue("original", fixture.Run);
            command.Parameters.AddWithValue("queued", queued!.RunId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(fixture.Origin, reader.GetGuid(0));
            Assert.Equal("queued", reader.GetString(1));
            Assert.Contains(fixture.Run.ToString(), reader.GetString(2), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("turn", reader.GetString(3));
            Assert.Equal(queued.RunId, reader.GetGuid(4));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner); }
    }

    [PostgreSqlFact]
    public async Task ShutdownRecoveryPersistsWakeBeforeStartupAndDoesNotDuplicateIt()
    {
        var fixture = await CreateFixtureAsync();
        try
        {
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, fixture.Run,
                "Server stopped while this run was executing.", resume: RunWorker.RunResume.AfterInterruption);
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, fixture.Run,
                "Server stopped while this run was executing.", resume: RunWorker.RunResume.AfterInterruption);
            await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
            await VerifyRecoveryAsync(fixture);
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner); }
    }

    [PostgreSqlTheory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task EnvironmentLossRecoversAgainOnlyAfterProgressAndADifferentCommand(
        bool madeProgress, bool sameCommand, bool shouldContinue)
    {
        var fixture = await CreateFixtureAsync();
        try
        {
            const string lost = "Harness lost contact with the execution environment while a command was running.";
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            // A passive runtime notice handed to the ordinary turn at a boundary does not make it a resumed turn.
            await using (var notice = new NpgsqlCommand("""
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,
                    delivered_at,delivery_kind,delivered_run_id)
                VALUES (gen_random_uuid(),@owner,@conversation,'runtime',gen_random_uuid(),'Runtime notice.',
                    clock_timestamp(),clock_timestamp() + interval '1 second','boundary',@run);
                """, connection))
            {
                notice.Parameters.AddWithValue("owner", fixture.Owner);
                notice.Parameters.AddWithValue("conversation", fixture.Conversation);
                notice.Parameters.AddWithValue("run", fixture.Run);
                Assert.Equal(1, await notice.ExecuteNonQueryAsync());
            }
            await RecordExecAsync(fixture.Run, "first operation", succeeded: false, sequence: 1);
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, fixture.Run, lost,
                resume: RunWorker.RunResume.AfterEnvironmentLoss);
            await using (var wake = new NpgsqlCommand(
                "SELECT content FROM conversation_wakes WHERE source_id=@run AND kind='runtime'", connection))
            {
                wake.Parameters.AddWithValue("run", fixture.Run);
                var content = (string)(await wake.ExecuteScalarAsync())!;
                Assert.StartsWith(RunWorker.EnvironmentLossRecoveryNotice, content, StringComparison.Ordinal);
                Assert.Contains(OwnerPodTemplate.ExecutionMemoryLimit, content, StringComparison.Ordinal);
                Assert.EndsWith(fixture.Run.ToString(), content, StringComparison.OrdinalIgnoreCase);
                Assert.InRange(content.Length, 1, ConversationWakeStore.MaximumContentCharacters);
            }

            using var signal = new ConversationWakeSignal();
            var store = new ConversationWakeStore(fixture.Configuration, signal);
            var continuation = await store.TryQueueDueRunAsync(
                fixture.Owner, fixture.Conversation, "llama.cpp", fixture.Origin,
                DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.NotNull(continuation);

            await using (var start = new NpgsqlCommand(
                "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run", connection))
            {
                start.Parameters.AddWithValue("run", continuation!.RunId);
                Assert.Equal(1, await start.ExecuteNonQueryAsync());
            }
            if (madeProgress)
                await RecordExecAsync(continuation.RunId, "verified work", succeeded: true, sequence: 1);
            await RecordExecAsync(continuation.RunId, sameCommand ? "first operation" : "later operation",
                succeeded: false, sequence: 2);
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, continuation.RunId, lost,
                resume: RunWorker.RunResume.AfterEnvironmentLoss);
            await using var verify = new NpgsqlCommand("""
                SELECT status, (SELECT count(*) FROM conversation_wakes WHERE source_id=@run)
                FROM runs WHERE id=@run;
                """, connection);
            verify.Parameters.AddWithValue("run", continuation.RunId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("failed", reader.GetString(0));
            Assert.Equal(shouldContinue ? 1L : 0L, reader.GetInt64(1));
            await reader.DisposeAsync();
            var next = await store.TryQueueDueRunAsync(fixture.Owner, fixture.Conversation, "llama.cpp",
                fixture.Origin, DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(shouldContinue, next is not null);
            if (next is not null)
            {
                await using var start = new NpgsqlCommand(
                    "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run", connection);
                start.Parameters.AddWithValue("run", next.RunId);
                Assert.Equal(1, await start.ExecuteNonQueryAsync());
                await RecordExecAsync(next.RunId, "verified later work", succeeded: true, sequence: 1);
                await RecordExecAsync(next.RunId, "first operation", succeeded: false, sequence: 2);
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, next.RunId, lost,
                    resume: RunWorker.RunResume.AfterEnvironmentLoss);
                Assert.Null(await store.TryQueueDueRunAsync(fixture.Owner, fixture.Conversation, "llama.cpp",
                    fixture.Origin, DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken));
            }

            async Task RecordExecAsync(Guid run, string text, bool succeeded, int sequence)
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_tool_name,provider_turn_id,provider_arguments_json,command,status,exit_code,requested_at,started_at,completed_at)
                    SELECT gen_random_uuid(),owner_user_id,agent_id,id,@run,@seq,@seq,@seq::text,'exec',gen_random_uuid(),
                        jsonb_build_object('command',@command)::text,@command,
                        CASE WHEN @succeeded THEN 'succeeded' ELSE 'running' END,
                        CASE WHEN @succeeded THEN 0 END,statement_timestamp(),statement_timestamp(),
                        CASE WHEN @succeeded THEN statement_timestamp() END
                    FROM conversations WHERE id=@conversation
                    """, connection);
                insert.Parameters.AddWithValue("run", run);
                insert.Parameters.AddWithValue("seq", sequence);
                insert.Parameters.AddWithValue("command", text);
                insert.Parameters.AddWithValue("succeeded", succeeded);
                insert.Parameters.AddWithValue("conversation", fixture.Conversation);
                Assert.Equal(1, await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner); }
    }

    [PostgreSqlFact]
    public async Task RecoveryDoesNotResurrectCancelledCompletedQueuedOrOrdinarilyFailedRuns()
    {
        foreach (var status in new[] { "cancelled", "succeeded", "queued", "failed" })
        {
            var fixture = await CreateFixtureAsync();
            try
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var update = new NpgsqlCommand(
                    "UPDATE runs SET status=@status WHERE id=@run", connection))
                {
                    update.Parameters.AddWithValue("status", status);
                    update.Parameters.AddWithValue("run", fixture.Run);
                    Assert.Equal(1, await update.ExecuteNonQueryAsync());
                }
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, fixture.Run,
                    "Server stopped while this run was executing.", resume: RunWorker.RunResume.AfterInterruption);
                await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
                await using var verify = new NpgsqlCommand("""
                    SELECT status, (SELECT count(*) FROM conversation_wakes WHERE source_id=@run)
                    FROM runs WHERE id=@run;
                    """, connection);
                verify.Parameters.AddWithValue("run", fixture.Run);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(status, reader.GetString(0));
                Assert.Equal(0L, reader.GetInt64(1));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner); }
        }
        var ordinary = await CreateFixtureAsync();
        try
        {
            await RunWorker.MarkFailedAsync(ordinary.ConnectionString, ordinary.Owner, ordinary.Run, "Provider error.");
            await RunWorker.FailInterruptedRunsAsync(ordinary.ConnectionString);
            await using var connection = new NpgsqlConnection(ordinary.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM conversation_wakes WHERE source_id=@run", connection);
            command.Parameters.AddWithValue("run", ordinary.Run);
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(ordinary.ConnectionString, ordinary.Owner); }
    }

    [PostgreSqlFact]
    public async Task CronRecoveryRemainsSchedulerOwnedAndPreservesCancellationRequests()
    {
        foreach (var cancelled in new[] { false, true })
        {
            foreach (var startup in new[] { false, true })
            {
                var fixture = await CreateFixtureAsync(isolated: true);
                try
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync();
                    await using (var insert = new NpgsqlCommand("""
                        INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,
                            interval_seconds,max_run_duration_seconds,isolated,next_run_at)
                        SELECT @job,owner_user_id,agent_id,id,'Do scheduled work.',60,60,true,
                            clock_timestamp()+interval '1 hour' FROM conversations WHERE id=@conversation;
                        INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                        SELECT id,@run,owner_user_id,agent_id,conversation_id,clock_timestamp()
                        FROM cron_jobs WHERE id=@job;
                        UPDATE cron_job_runs SET cancellation_requested_at=clock_timestamp()
                        WHERE run_id=@run AND @cancelled;
                        """, connection))
                    {
                        insert.Parameters.AddWithValue("job", Guid.NewGuid());
                        insert.Parameters.AddWithValue("conversation", fixture.Conversation);
                        insert.Parameters.AddWithValue("run", fixture.Run);
                        insert.Parameters.AddWithValue("cancelled", cancelled);
                        await insert.ExecuteNonQueryAsync();
                    }
                    if (startup)
                        await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
                    else
                        await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.Owner, fixture.Run,
                            "Server stopped while this run was executing.", resume: RunWorker.RunResume.AfterInterruption);
                    await using var verify = new NpgsqlCommand("""
                        SELECT status,error,(SELECT count(*) FROM conversation_wakes WHERE source_id=@run)
                        FROM runs WHERE id=@run;
                        """, connection);
                    verify.Parameters.AddWithValue("run", fixture.Run);
                    await using var reader = await verify.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(cancelled ? "cancelled" : "failed", reader.GetString(0));
                    Assert.Equal(cancelled, reader.IsDBNull(1));
                    Assert.Equal(0L, reader.GetInt64(2));
                }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner); }
            }
        }
    }

    private static async Task VerifyRecoveryAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT r.status, r.completed_at >= r.started_at,
                   c.provider_continuation_id, c.provider_continuation_fingerprint,
                   w.owner_user_id, w.conversation_id, w.channel_origin_event_id,
                   w.content, w.delivered_at
            FROM runs r JOIN execution_scopes c ON c.id=r.execution_scope_id
            JOIN conversation_wakes w ON w.source_id=r.id AND w.kind='runtime'
            WHERE r.id=@run;
            """, connection);
        command.Parameters.AddWithValue("run", fixture.Run);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("failed", reader.GetString(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.IsDBNull(2));
        Assert.True(reader.IsDBNull(3));
        Assert.Equal(fixture.Owner, reader.GetGuid(4));
        Assert.Equal(fixture.Conversation, reader.GetGuid(5));
        Assert.Equal(fixture.Origin, reader.GetGuid(6));
        var content = reader.GetString(7);
        Assert.Contains(fixture.Run.ToString(), content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("side effects", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cancelled", content, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(content.Length, 1, ConversationWakeStore.MaximumContentCharacters);
        Assert.True(reader.IsDBNull(8));
        Assert.False(await reader.ReadAsync());
    }

    private static async Task<Fixture> CreateFixtureAsync(bool isolated = false)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"run-recovery-{Guid.NewGuid():N}", "Recovery Test");
        var owner = await TestDatabase.InitializeAsync(config);
        var fixture = new Fixture(cs, config, owner.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt)
                VALUES(@agent,@owner,'Recovery agent','Work carefully.');
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                SELECT @conversation,@owner,@agent,'Recovery test',id,model
                FROM providers WHERE id=harness_effective_chat_provider(@owner);
                UPDATE execution_scopes SET provider_continuation_id='old-continuation',
                    provider_continuation_fingerprint=repeat('a',64)
                WHERE conversation_id=@conversation AND kind='ordinary';
                INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                SELECT @run,@owner,@conversation,'isolated',@run WHERE @isolated;
                -- Interrupted in its native turn: the thread may hold any part of it.
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,execution_scope_id,provider_continuation_id)
                VALUES(@run,@owner,@conversation,'running',clock_timestamp(),CASE WHEN @isolated THEN @run ELSE NULL END,'old-continuation');
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Continue the implementation.');
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Recovery origin','cloak','{}'::jsonb,'authenticated',TRUE);
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,
                    conversation_kind,native_scope_id,native_conversation_id,native_user_id,
                    native_message_id,native_group_id,content,status,disposition,conversation_id,run_id)
                VALUES(@origin,@owner,@account,'message:recovery-origin','message','group','server',
                    'channel','allowed','recovery-origin','group','Continue the implementation.',
                    'admitted','turn_admitted',@conversation,@run);
                UPDATE runs SET channel_origin_event_id=@origin WHERE id=@run;
                """, connection);
            command.Parameters.AddWithValue("owner", fixture.Owner);
            command.Parameters.AddWithValue("agent", Guid.NewGuid());
            command.Parameters.AddWithValue("conversation", fixture.Conversation);
            command.Parameters.AddWithValue("run", fixture.Run);
            command.Parameters.AddWithValue("isolated", isolated);
            command.Parameters.AddWithValue("account", Guid.NewGuid());
            command.Parameters.AddWithValue("origin", fixture.Origin);
            await command.ExecuteNonQueryAsync();
            return fixture;
        }
        catch
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            throw;
        }
    }

    private sealed record Fixture(string ConnectionString, IConfiguration Configuration,
        Guid Owner, Guid Conversation, Guid Run, Guid Origin);
}
