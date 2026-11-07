using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task CreationInheritsAgentAndProviderWithoutCopyingTranscriptAndRejectsNesting()
    {
        await WithStore(async f =>
        {
            await f.Execute("INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Private parent history');");
            var child = await f.Create();
            await using var connection = await f.Open();
            await using var command = new NpgsqlCommand("""
                SELECT c.agent_id,r.provider_id,r.provider_model,r.provider_configuration::text,
                    (SELECT count(*) FROM messages WHERE run_id=r.id),
                    (SELECT content FROM messages WHERE run_id=r.id),r.execution_scope_id<>p.execution_scope_id
                FROM runs r JOIN conversations c ON c.id=r.conversation_id JOIN runs p ON p.id=@parent
                WHERE r.id=@child;
                """, connection);
            command.Parameters.AddWithValue("parent", f.Parent.Id);
            command.Parameters.AddWithValue("child", child.Id);
            await using (var reader = await command.ExecuteReaderAsync(f.Token))
            {
                Assert.True(await reader.ReadAsync(f.Token));
                Assert.Equal(f.Parent.AgentId, reader.GetGuid(0)); // Workspace authority is the same agent identity.
                Assert.Equal(f.Parent.ProviderId, reader.GetGuid(1));
                Assert.Equal(f.Parent.ProviderModel, reader.GetString(2));
                Assert.Equal("{}", reader.GetString(3));
                Assert.Equal(1L, reader.GetInt64(4));
                Assert.Equal("Inspect the assigned boundary and report evidence.", reader.GetString(5));
                Assert.True(reader.GetBoolean(6)); // Provider continuation and goal state stay isolated.
            }
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
            var nestedParent = f.Parent with { Id = child.Id, ConversationId = child.Conversation };
            var tool = await f.Tool(nestedParent);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.CreateAsync(nestedParent, tool,
                new("Nested", "Not allowed"), f.Token));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
        });
    }

    [PostgreSqlFact]
    public async Task FailedToolPersistenceRollsBackCreationAndConcurrentAdmissionStaysBounded()
    {
        await WithStore(async f =>
        {
            await Assert.ThrowsAsync<PostgresException>(() => f.Store.CreateAsync(f.Parent, Guid.NewGuid(),
                new("Invalid tool", "Must roll back"), f.Token));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner"));
            var tools = new List<Guid>();
            for (var i = 0; i < SubagentStore.MaximumActive + 2; i++) tools.Add(await f.Tool(f.Parent));
            var results = await Task.WhenAll(tools.Select(async tool =>
            {
                try
                {
                    await f.Store.CreateAsync(f.Parent, tool, new("Bounded", "Independent work"), f.Token);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }));
            Assert.Equal(SubagentStore.MaximumActive, results.Count(success => success));
            Assert.Equal((long)SubagentStore.MaximumActive,
                await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
        });
    }

    [PostgreSqlFact]
    public async Task CompletionIsReportedOnlyAfterSettlementAndStatusAtomicallyAcknowledgesIt()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Changed parser.cs; 12 tests passed. No open items.");
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(0L, await f.WakeCount(child.Id));
            Assert.True(await f.HasOutstanding(f.Parent));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(1L, await f.WakeCount(child.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.StatusAsync(f.Parent, Guid.NewGuid(), null, f.Token));
            Assert.True(await f.HasOutstanding(f.Parent));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE owner_user_id=@owner AND delivered_at IS NOT NULL"));
            using (var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), null, f.Token)))
            {
                var item = Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray());
                Assert.Equal("succeeded", item.GetProperty("status").GetString());
                Assert.Contains("12 tests passed", item.GetProperty("summary").GetString());
            }
            Assert.False(await f.HasOutstanding(f.Parent));
            using (var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), null, f.Token)))
                Assert.Equal(JsonValueKind.Null, Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray()).GetProperty("summary").ValueKind);
            using (var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token)))
                Assert.Contains("12 tests passed", Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray()).GetProperty("summary").GetString());
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE owner_user_id=@owner AND kind='subagent' AND delivery_kind='observed' AND delivered_at IS NOT NULL"));
        });
    }

    // Status observation locks the reports it marks observed in the wake lock order (ConversationWakeStore
    // .LockConversationRunsAndWakesAsync, review/whole-audit-20261106/ch28.md) before marking any. The reports are made due in the
    // order opposite to their ids and rewritten in id order, so neither a scan nor id order meets them in delivery order.
    // Before, the update locked them in its plan's order: it held the last while waiting on the middle one.
    [PostgreSqlFact]
    public async Task StatusObservationLocksReportsInTheWakeLockOrder()
    {
        await WithStore(async f =>
        {
            for (var index = 0; index < 3; index++)
            {
                var child = await f.Create();
                await f.Finish(child, "succeeded", $"Report {index}.");
                await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            }
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var ids = (Guid[])(await f.Scalar("SELECT array_agg(id ORDER BY id) FROM conversation_wakes WHERE owner_user_id=@owner AND kind='subagent'"))!;
            Assert.Equal(3, ids.Length);
            for (var index = 0; index < ids.Length; index++)
                await f.Execute("UPDATE conversation_wakes SET wake_at=created_at - make_interval(hours => @hours) WHERE id=@id",
                    ("id", ids[index]), ("hours", index + 1));
            var tool = await f.Tool(f.Parent);
            await LockOrderAssertions.WaitsInLockOrderAsync(f.ConnectionString, "conversation_wakes", [ids[2], ids[1], ids[0]], "observed",
                () => f.Store.StatusAsync(f.Parent, tool, null, f.Token), column: "delivery_kind");
        });
    }

    [PostgreSqlFact]
    public async Task CancellationSignalsWorkerButWaitsForCleanupBeforePublishingFailure()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
            using var registration = f.Cancellation.Register(child.Id, f.Token);
            await f.Store.CancelAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token);
            Assert.True(registration.Token.IsCancellationRequested);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(0L, await f.WakeCount(child.Id));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(1L, await f.WakeCount(child.Id));
            using var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token));
            var report = Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray());
            Assert.Equal("cancelled", report.GetProperty("status").GetString());
            Assert.Contains("No final summary was produced.", report.GetProperty("summary").GetString(), StringComparison.Ordinal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.CancelAsync(f.Parent, Guid.NewGuid(), Guid.NewGuid(), f.Token));
        });
    }

    [PostgreSqlFact]
    public async Task ParentCancellationCancelsQueuedChildrenAndRecoveryPreservesBoundedFailureEvidence()
    {
        await WithStore(async f =>
        {
            var queued = await f.Create();
            var failed = await f.Create();
            await f.Finish(failed, "failed", new string('x', 9_000));
            await f.Execute("UPDATE runs SET error='Provider connection failed' WHERE id=@child", ("child", failed.Id));
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run");
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", queued.Id)));
            Assert.Equal(1L, await f.WakeCount(queued.Id));
            Assert.Equal(0L, await f.WakeCount(failed.Id));
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var content = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", failed.Id)))!;
            Assert.Contains("Provider connection failed", content);
            Assert.Contains("Report truncated", content);
            Assert.True(content.Length <= ConversationWakeStore.MaximumSubagentContentCharacters);
        });
    }

    [PostgreSqlFact]
    public async Task ParentDeletionRemovesHiddenChildConversationsAndTheirState()
    {
        await WithStore(async f =>
        {
            await f.Create();
            await f.Execute("DELETE FROM conversations WHERE id=@conversation AND owner_user_id=@owner");
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM runs WHERE owner_user_id=@owner"));
        });
    }

    [PostgreSqlFact]
    public async Task CleanupFailureNotifiesParentWithoutReleasingQuarantinedCapacity()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Prepared the bounded result before foreground cleanup failed.");
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(DBNull.Value, await f.Scalar("SELECT settled_at FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
            using (var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token)))
            {
                var report = Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray());
                Assert.Equal("cleanup_failed", report.GetProperty("status").GetString());
                Assert.Contains("quarantined", report.GetProperty("summary").GetString());
                Assert.Contains("do not assume its processes stopped", report.GetProperty("summary").GetString());
            }
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE kind='subagent' AND source_id=@child AND delivered_at IS NOT NULL", ("child", child.Id)));
            for (var index = 1; index < SubagentStore.MaximumActive; index++) await f.Create();
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Create());
            Assert.Equal((long)SubagentStore.MaximumActive, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.NotEqual(DBNull.Value, await f.Scalar("SELECT settled_at FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
            Assert.Equal(1L, await f.WakeCount(child.Id));
            await f.Create(); // Successful runtime recovery releases the quarantined capacity.
            Assert.Equal((long)SubagentStore.MaximumActive + 1, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
        });
    }

    // A task whose processes are known to be gone (it used no execution environment, or that was proved stopped) only lacks
    // its recorded settlement: the parent is not told to doubt that its processes stopped.
    [PostgreSqlFact]
    public async Task AnUnrecordedSettlementOfAStoppedTaskDoesNotClaimItsProcessesMayRun()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Done before its settlement failed.");
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token, stopped: true);
            await f.Store.ReconcileAsync(f.Token);
            using var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token));
            var report = Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray());
            Assert.Equal("cleanup_failed", report.GetProperty("status").GetString());
            var summary = report.GetProperty("summary").GetString();
            Assert.Contains("nothing of this task is still running", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("do not assume its processes stopped", summary, StringComparison.Ordinal);
        });
    }

    [PostgreSqlFact]
    public async Task RecoveryBeforeReportingDoesNotPublishAnObsoleteQuarantineWarning()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "failed", "Partial work completed before cleanup failed.");
            await f.Execute("UPDATE runs SET error='Original execution failure' WHERE id=@child", ("child", child.Id));
            Assert.True(await RunWorker.TryRecordCleanupFailureAsync(f.ConnectionString, f.Parent.OwnerUserId, child.Id,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, f.Token));
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            using var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token));
            var report = Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray());
            Assert.True(report.GetProperty("execution_settled").GetBoolean());
            Assert.Equal("failed", report.GetProperty("status").GetString());
            Assert.Contains("Original execution failure", report.GetProperty("summary").GetString());
            Assert.Contains("Foreground execution recovery completed", report.GetProperty("summary").GetString());
            Assert.DoesNotContain("quarantined", report.GetProperty("summary").GetString());
        });
    }

    // One statement deletes the parent and its children here. A trigger that removed a child this statement
    // had yet to reach failed the whole deletion with 27000, so the seq scan puts each parent before its children.
    [PostgreSqlTheory]
    [InlineData("DELETE FROM agents WHERE id=@agent")]
    [InlineData("DELETE FROM conversations WHERE owner_user_id=@owner")]
    [InlineData("DELETE FROM users WHERE id=@owner")]
    public async Task DeletingAParentAndItsChildrenInOneStatementIsNotRefused(string deletion)
    {
        await WithStore(async f =>
        {
            for (var i = 0; i < 3; i++) await f.Create();
            await using (var owner = await OwnerDb.BeginAsync(f.ConnectionString, f.Parent.OwnerUserId, f.Token))
            {
                await using (var plan = new NpgsqlCommand("SET LOCAL enable_indexscan=off; SET LOCAL enable_indexonlyscan=off; SET LOCAL enable_bitmapscan=off;", owner.Connection, owner.Transaction))
                    await plan.ExecuteNonQueryAsync(f.Token);
                await using var delete = new NpgsqlCommand(deletion, owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("owner", f.Parent.OwnerUserId);
                delete.Parameters.AddWithValue("agent", f.Parent.AgentId);
                Assert.Equal(1 + (deletion.Contains("conversations", StringComparison.Ordinal) ? 3 : 0), await delete.ExecuteNonQueryAsync(f.Token));
                await owner.CommitAsync(f.Token);
            }
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM runs WHERE owner_user_id=@owner"));
        });
    }

    // connectionString: a private schema (IsolatedSchema) for tests that run SubagentWorker, which visits every account.
    private static async Task WithStore(Func<Fixture, Task> test, string? connectionString = null, SubagentWakeSignal? wake = null)
    {
        var cs = connectionString ?? PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"subagent-{Guid.NewGuid():N}", "Subagent test");
        var owner = await TestDatabase.InitializeAsync(configuration);
        using var cancellation = new RunCancellationCoordinator();
        using var runWake = new RunWorkerWakeSignal();
        using var conversationWake = new ConversationWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var parent = new RunWorker.RunClaim(Guid.NewGuid(), owner.Id, Guid.NewGuid(), provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null, provider.RequestTimeout, AgentId: Guid.NewGuid());
            var fixture = new Fixture(cs, parent, new SubagentStore(configuration, cancellation, runWake, conversationWake, broadcaster, wake),
                cancellation, broadcaster, token);
            await fixture.Execute("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Delegator','Original instructions');
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                    VALUES(@conversation,@owner,@agent,'Parent',@provider,@model);
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                    SELECT @run,@owner,@conversation,'running',clock_timestamp(),id,name,type,base_url,model,request_timeout_seconds,'{}'::jsonb
                    FROM providers WHERE id=@provider;
                """, ("provider", provider.Id), ("model", provider.Model));
            // No provider adapter or provider client exists in this fixture: lifecycle operations cannot spend inference calls.
            await test(fixture);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed record Child(Guid Id, Guid Conversation);

    private sealed partial class Fixture(string cs, RunWorker.RunClaim parent, SubagentStore store,
        RunCancellationCoordinator cancellation, AssistantDeltaBroadcaster broadcaster, CancellationToken token)
    {
        internal string ConnectionString => cs;
        internal RunWorker.RunClaim Parent => parent;
        internal SubagentStore Store => store;
        internal RunCancellationCoordinator Cancellation => cancellation;
        internal AssistantDeltaBroadcaster Broadcaster => broadcaster;
        internal CancellationToken Token => token;
        private int toolSequence;

        internal async Task<NpgsqlConnection> Open()
        {
            var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            return connection;
        }

        internal async Task<object?> Scalar(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = await Open();
            await using var command = Command(connection, sql, values);
            return await command.ExecuteScalarAsync(token);
        }

        internal async Task Execute(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = await Open();
            await using var command = Command(connection, sql, values);
            await command.ExecuteNonQueryAsync(token);
        }

        private NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", parent.OwnerUserId);
            command.Parameters.AddWithValue("run", parent.Id);
            command.Parameters.AddWithValue("conversation", parent.ConversationId);
            command.Parameters.AddWithValue("agent", parent.AgentId);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return command;
        }

        internal async Task<Guid> Tool(RunWorker.RunClaim claim)
        {
            var id = Guid.NewGuid();
            await Execute("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,command,status,requested_at,started_at)
                VALUES(@tool,@owner,@agent,@target_conversation,@target_run,@sequence,@sequence,@call,'subagent_create','running',clock_timestamp(),clock_timestamp());
                """, ("tool", id), ("target_conversation", claim.ConversationId), ("target_run", claim.Id),
                ("sequence", ++toolSequence), ("call", id.ToString()));
            return id;
        }

        internal async Task<Child> Create()
        {
            using var result = JsonDocument.Parse(await store.CreateAsync(parent, await Tool(parent),
                new("Boundary audit", "Inspect the assigned boundary and report evidence."), token));
            return new(result.RootElement.GetProperty("subagent_id").GetGuid(), result.RootElement.GetProperty("conversation_id").GetGuid());
        }

        internal async Task Finish(Child child, string status, string summary)
        {
            await Execute("""
                UPDATE runs SET status=@status,started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE id=@child;
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@child_conversation,@child,1,'assistant',@summary);
                """, ("status", status), ("child", child.Id), ("child_conversation", child.Conversation), ("summary", summary));
        }

        internal async Task<bool> HasOutstanding(RunWorker.RunClaim claim) => await Scalar("""
            SELECT EXISTS(SELECT 1 FROM subagent_tasks task JOIN runs parent ON parent.id=@observed_run
                AND parent.execution_scope_id=task.parent_execution_scope_id
                LEFT JOIN conversation_wakes wake ON wake.kind='subagent' AND wake.source_id=task.id
                WHERE task.owner_user_id=@owner AND task.parent_conversation_id=@conversation
                    AND EXISTS(SELECT 1 FROM runs origin WHERE origin.id=task.parent_run_id
                        AND origin.autonomous_epoch=parent.autonomous_epoch)
                    AND (task.reported_at IS NULL OR wake.delivered_at IS NULL));
            """, ("observed_run", claim.Id)) is true;

        internal async Task<long> WakeCount(Guid child) => (long)(await Scalar(
            "SELECT count(*) FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child)))!;
    }
}
