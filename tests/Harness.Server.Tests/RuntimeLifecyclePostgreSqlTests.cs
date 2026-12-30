using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeLifecyclePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task LifecyclePersistsBeforeAckAndDeduplicatesAcrossServerObservationRestart()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"runtime-{Guid.NewGuid():N}", "Runtime Test");
        var owner = await TestDatabase.InitializeAsync(config);
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        using var signal = new ConversationWakeSignal();
        using var jobs = new ExecJobWakeSignal();
        using var cancel = new ExecJobCancellationCoordinator();
        using var broadcaster = new AssistantDeltaBroadcaster();
        try
        {
            await InsertScope(cs, owner.Id, agent, conversation, run);
            var store = new ConversationWakeStore(config, signal);
            var boot = new RuntimeIdentity(Guid.NewGuid(), DateTimeOffset.UtcNow);
            var item = new RuntimeLifecycleEvent(Guid.NewGuid(), 1, agent, conversation, "browser", "idle", boot.StartedAt);
            var runtime = new SnapshotRuntime(new(boot, 0, [item]));
            runtime.OnAck = async () =>
            {
                Assert.Equal(1L, await Scalar<long>(cs,
                    $"SELECT count(*) FROM conversation_wakes WHERE source_id=md5('runtime-event:{owner.Id:D}:' || @id::text)::uuid AND kind='runtime'", item.Id));
            };
            ExecJobWorker Worker() => new(config, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), jobs, cancel,
                new DatabaseInitializationReadiness(), broadcaster, new TestOwnerRuntimes(runtime, [owner.Id]),
                NullLogger<ExecJobWorker>.Instance, store, signal);
            using (var worker = Worker()) await worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken);
            using (var worker = Worker()) await worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, runtime.Acknowledgements);
            Assert.Equal(2L, await Scalar<long>(cs,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", conversation));
            Assert.Equal(owner.Id, await Scalar<Guid>(cs,
                $"SELECT owner_user_id FROM conversation_wakes WHERE source_id=md5('runtime-event:{owner.Id:D}:' || @id::text)::uuid", item.Id));
            var due = await store.PeekDueAsync(DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.Null(due); // Lifecycle notices wait for a natural provider boundary.
            Assert.Equal(2L, await Scalar<long>(cs,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND delivered_at IS NULL", conversation));
            Assert.Contains(boot.StartedAt.ToString("O"), await Scalar<string>(cs,
                "SELECT string_agg(content, E'\\n') FROM conversation_wakes WHERE conversation_id=@id", conversation), StringComparison.Ordinal);
            await store.EnqueueRuntimeEventsAsync(owner.Id, [item with { Id = Guid.NewGuid(), AgentId = Guid.NewGuid() }], TestContext.Current.CancellationToken);
            Assert.Equal(2L, await Scalar<long>(cs,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", conversation));
            runtime.Snapshot = new(boot, 0, [item with { Id = Guid.NewGuid(), Session = new string('x', 3_000) }]);
            using (var worker = Worker())
                await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, runtime.Acknowledgements);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // AC33: a runtime sits in a tenant Pod. What it names is checked against whose Pod it is.
    [PostgreSqlFact]
    public async Task AReportedEventWakesOnlyItsOwnersConversationAndCannotCollideOrScheduleAhead()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var firstConfig = PostgresTestSupport.Configuration(cs, $"runtime-{Guid.NewGuid():N}", "First");
        var first = await TestDatabase.InitializeAsync(firstConfig);
        var second = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"runtime-{Guid.NewGuid():N}", "Second"));
        var (firstAgent, firstConversation, firstRun) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (secondAgent, secondConversation, secondRun) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var signal = new ConversationWakeSignal();
        try
        {
            await InsertScope(cs, first.Id, firstAgent, firstConversation, firstRun);
            await InsertScope(cs, second.Id, secondAgent, secondConversation, secondRun);
            var store = new ConversationWakeStore(firstConfig, signal);
            var now = DateTimeOffset.UtcNow;
            var shared = Guid.NewGuid();

            // The first owner's runtime names the second owner's conversation: nothing happens there.
            await store.EnqueueRuntimeEventsAsync(first.Id,
                [new(Guid.NewGuid(), 1, secondAgent, secondConversation, "browser", "idle", now)], TestContext.Current.CancellationToken);
            Assert.Equal(0L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", secondConversation));
            Assert.Equal(0L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", firstConversation));

            // Its own conversation with another owner's agent is no match either.
            await store.EnqueueRuntimeEventsAsync(first.Id,
                [new(Guid.NewGuid(), 1, secondAgent, firstConversation, "browser", "idle", now)], TestContext.Current.CancellationToken);
            Assert.Equal(0L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", firstConversation));

            // One owner choosing an ID another owner's event uses suppresses nothing, and cannot schedule ahead.
            await store.EnqueueRuntimeEventsAsync(second.Id,
                [new(shared, 1, secondAgent, secondConversation, "browser", "idle", now)], TestContext.Current.CancellationToken);
            await store.EnqueueRuntimeEventsAsync(first.Id,
                [new(shared, 1, firstAgent, firstConversation, "browser", "idle", now.AddYears(5))], TestContext.Current.CancellationToken);
            Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", firstConversation));
            Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", secondConversation));
            Assert.True(await Scalar<bool>(cs, "SELECT wake_at <= clock_timestamp() FROM conversation_wakes WHERE conversation_id=@id", firstConversation));

            // The boot notice stays with its owner.
            await store.EnqueueRuntimeBootAsync(first.Id, new RuntimeIdentity(Guid.NewGuid(), now), 0, TestContext.Current.CancellationToken);
            Assert.Equal(2L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", firstConversation));
            Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", secondConversation));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, first.Id, second.Id); }
    }

    // Spec 13.2: the 5 s observation visits only runtimes already connected.
    [PostgreSqlFact]
    public async Task ObservationLeavesAStoppedRuntimeAlone()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"runtime-{Guid.NewGuid():N}", "Stopped");
        var owner = await TestDatabase.InitializeAsync(config);
        using var signal = new ConversationWakeSignal();
        using var jobs = new ExecJobWakeSignal();
        using var cancel = new ExecJobCancellationCoordinator();
        using var broadcaster = new AssistantDeltaBroadcaster();
        try
        {
            var owners = new TestOwnerRuntimes(new NoopExecRuntime());
            using var worker = new ExecJobWorker(config, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), jobs, cancel,
                new DatabaseInitializationReadiness(), broadcaster, owners,
                NullLogger<ExecJobWorker>.Instance, new ConversationWakeStore(config, signal), signal);
            await worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, owners.AcquireAttempts);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task RestartInterruptionIsDurableAndPassiveWithoutSteerOnComplete()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"runtime-interrupted-{Guid.NewGuid():N}", "Runtime Interrupted");
        var owner = await TestDatabase.InitializeAsync(config);
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid(); var job = Guid.NewGuid();
        using var signal = new ConversationWakeSignal();
        using var jobs = new ExecJobWakeSignal();
        using var cancel = new ExecJobCancellationCoordinator();
        using var broadcaster = new AssistantDeltaBroadcaster();
        try
        {
            await InsertScope(cs, owner.Id, agent, conversation, run);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO exec_jobs (id,owner_user_id,agent_id,conversation_id,originating_run_id,
                        tool_execution_id,command,steer_on_complete,status,started_at)
                    SELECT @job,owner_user_id,agent_id,conversation_id,run_id,id,'static-server',false,'running',clock_timestamp()
                    FROM tool_executions WHERE run_id=@run;
                    """, connection);
                command.Parameters.AddWithValue("job", job); command.Parameters.AddWithValue("run", run);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            var store = new ConversationWakeStore(config, signal);
            using var worker = new ExecJobWorker(config, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), jobs, cancel,
                new DatabaseInitializationReadiness(), broadcaster, new TestOwnerRuntimes(new SnapshotRuntime(new(RuntimeIdentity.Current, 0, []))),
                NullLogger<ExecJobWorker>.Instance, store, signal);
            await worker.ReconcileAtServerStartAsync();
            await worker.ReconcileAtServerStartAsync();
            Assert.Equal("interrupted", await Scalar<string>(cs, "SELECT status FROM exec_jobs WHERE id=@id", job));
            Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE source_id=@id", job));
            var due = await store.PeekDueAsync(DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.Null(due);
            Assert.Contains("interrupted", await Scalar<string>(cs,
                "SELECT content FROM conversation_wakes WHERE source_id=@id AND delivered_at IS NULL", job), StringComparison.Ordinal);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // The agent was told that the result of a command it no longer waits for arrives by itself. A restart that ends the command
    // is that result.
    [PostgreSqlFact]
    public async Task ARestartWakesTheAgentOnceForACommandThatHadMovedToTheBackground()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var config = PostgresTestSupport.Configuration(cs, $"moved-interrupted-{Guid.NewGuid():N}", "Moved Interrupted");
        var owner = await TestDatabase.InitializeAsync(config);
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid(); var job = Guid.NewGuid();
        using var signal = new ConversationWakeSignal();
        using var jobs = new ExecJobWakeSignal();
        using var cancel = new ExecJobCancellationCoordinator();
        using var broadcaster = new AssistantDeltaBroadcaster();
        try
        {
            await InsertScope(cs, owner.Id, agent, conversation, run);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO exec_jobs (id,owner_user_id,agent_id,conversation_id,originating_run_id,
                        tool_execution_id,command,steer_on_complete,moved,status,started_at)
                    SELECT @job,owner_user_id,agent_id,conversation_id,run_id,id,'make all',true,true,'running',clock_timestamp()
                    FROM tool_executions WHERE run_id=@run;
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                    """, connection);
                command.Parameters.AddWithValue("job", job); command.Parameters.AddWithValue("run", run);
                await command.ExecuteNonQueryAsync(token);
            }
            var store = new ConversationWakeStore(config, signal);
            using var worker = new ExecJobWorker(config, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), jobs, cancel,
                new DatabaseInitializationReadiness(), broadcaster, new TestOwnerRuntimes(new SnapshotRuntime(new(RuntimeIdentity.Current, 0, []))),
                NullLogger<ExecJobWorker>.Instance, store, signal);
            await worker.ReconcileAtServerStartAsync(token);

            var later = DateTime.UtcNow.AddSeconds(5);
            var due = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(owner.Id, later, token));
            var content = Assert.Single(due.Wakes).Content;
            Assert.StartsWith("[Harness background job interrupted]\n", content, StringComparison.Ordinal);
            Assert.Contains(ExecJobStore.JobOutputPath(conversation, job, "stdout.log"), content, StringComparison.Ordinal);
            Assert.Contains("it was not run again", content, StringComparison.Ordinal);
            Assert.NotNull(await store.TryQueueDueRunAsync(owner.Id, conversation, due.ProviderType, null, later, token));

            // Another restart finds nothing new to say.
            await worker.ReconcileAtServerStartAsync(token);
            Assert.Null(await store.TryQueueDueRunAsync(owner.Id, conversation, due.ProviderType, null, later, token));
            Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE source_id=@id", job));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task InsertScope(string cs, Guid owner, Guid agent, Guid conversation, Guid run)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Runtime agent','Work carefully.');
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
            SELECT @conversation,@owner,@agent,'Runtime test',id,model FROM providers
            WHERE id=harness_effective_chat_provider(@owner);
            INSERT INTO runs(id,owner_user_id,conversation_id,request_id,status,started_at)
            VALUES(@run,@owner,@conversation,'runtime-test','running',clock_timestamp());
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Keep working.');
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                provider_result_content,command,status,exit_code,requested_at,started_at,completed_at)
            VALUES(gen_random_uuid(),@owner,@agent,@conversation,@run,1,1,'browser',gen_random_uuid(),
                'playwright_page','{"action":"open","session":"browser"}',
                '{"status":"opened"}','playwright_page','succeeded',0,
                clock_timestamp(),clock_timestamp(),clock_timestamp());
            """, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("conversation", conversation); command.Parameters.AddWithValue("run", run);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(string cs, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private sealed class SnapshotRuntime(RuntimeLifecycleSnapshot snapshot) : IExecRuntime
    {
        internal RuntimeLifecycleSnapshot Snapshot = snapshot;
        internal Func<Task>? OnAck;
        internal int Acknowledgements;
        public Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken token) => Task.FromResult<RuntimeLifecycleSnapshot?>(Snapshot);
        public async Task AcknowledgeLifecycleAsync(Guid instance, long through, CancellationToken token)
        {
            Assert.Equal(Snapshot.Runtime.InstanceId, instance);
            Assert.Equal(Snapshot.Events[^1].Sequence, through);
            if (OnAck is not null) await OnAck();
            Acknowledgements++;
        }
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string c, TimeSpan t, Guid e, CancellationToken token, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid r, ExecInteractiveTool.Arguments args, int? limit, CancellationToken token) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid a, Guid runId, Guid c, PlaywrightPageTool.Arguments args, CancellationToken token) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid a, Guid r, Guid s, long o, int w, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid a, Guid r, CancellationToken token) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid a, Guid r, CancellationToken token) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken token) => throw new NotSupportedException();
    }
}
