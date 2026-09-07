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
        var owner = await DatabaseInitializer.InitializeAsync(config);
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
                    "SELECT count(*) FROM conversation_wakes WHERE source_id=@id AND kind='runtime'", item.Id));
            };
            ExecJobWorker Worker() => new(config, new WorkspaceSettings(Path.GetTempPath()), jobs, cancel,
                new DatabaseInitializationReadiness(), broadcaster, runtime,
                NullLogger<ExecJobWorker>.Instance, store, signal);
            using (var worker = Worker()) await worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken);
            using (var worker = Worker()) await worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, runtime.Acknowledgements);
            Assert.Equal(2L, await Scalar<long>(cs,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", conversation));
            Assert.Equal(owner.Id, await Scalar<Guid>(cs,
                "SELECT owner_user_id FROM conversation_wakes WHERE source_id=@id", item.Id));
            var due = await store.PeekDueAsync(DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.Null(due); // Lifecycle notices wait for a natural provider boundary.
            Assert.Equal(2L, await Scalar<long>(cs,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND delivered_at IS NULL", conversation));
            Assert.Contains(boot.StartedAt.ToString("O"), await Scalar<string>(cs,
                "SELECT string_agg(content, E'\\n') FROM conversation_wakes WHERE conversation_id=@id", conversation), StringComparison.Ordinal);
            await store.EnqueueRuntimeEventsAsync([item with { Id = Guid.NewGuid(), AgentId = Guid.NewGuid() }], TestContext.Current.CancellationToken);
            Assert.Equal(2L, await Scalar<long>(cs,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id", conversation));
            runtime.Snapshot = new(boot, 0, [item with { Id = Guid.NewGuid(), Session = new string('x', 3_000) }]);
            using (var worker = Worker())
                await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ObserveRuntimeAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, runtime.Acknowledgements);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task RestartInterruptionIsDurableAndPassiveWithoutSteerOnComplete()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"runtime-interrupted-{Guid.NewGuid():N}", "Runtime Interrupted");
        var owner = await DatabaseInitializer.InitializeAsync(config);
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
            using var worker = new ExecJobWorker(config, new WorkspaceSettings(Path.GetTempPath()), jobs, cancel,
                new DatabaseInitializationReadiness(), broadcaster, new SnapshotRuntime(new(RuntimeIdentity.Current, 0, [])),
                NullLogger<ExecJobWorker>.Instance, store, signal);
            await worker.InterruptRunningAsync();
            await worker.InterruptRunningAsync();
            Assert.Equal("interrupted", await Scalar<string>(cs, "SELECT status FROM exec_jobs WHERE id=@id", job));
            Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE source_id=@id", job));
            var due = await store.PeekDueAsync(DateTime.UtcNow.AddSeconds(2), TestContext.Current.CancellationToken);
            Assert.Null(due);
            Assert.Contains("interrupted", await Scalar<string>(cs,
                "SELECT content FROM conversation_wakes WHERE source_id=@id AND delivered_at IS NULL", job), StringComparison.Ordinal);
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
            WHERE owner_user_id=@owner AND type='llama.cpp' ORDER BY display_order,id LIMIT 1;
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
        public Task<ExecTool.ExecResult> ExecuteAsync(Guid a, string c, TimeSpan t, Guid e, CancellationToken token) => throw new NotSupportedException();
        public Task<ExecFileResult> ExecuteToFilesAsync(Guid a, string c, string o, string e, TimeSpan? t, CancellationToken token) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(Guid a, Guid r, ExecInteractiveTool.Arguments args, int? limit, CancellationToken token) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid a, Guid c, PlaywrightPageTool.Arguments args, CancellationToken token) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid a, Guid r, Guid s, long o, int w, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid a, Guid r, CancellationToken token) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid a, Guid r, CancellationToken token) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken token) => throw new NotSupportedException();
    }
}
