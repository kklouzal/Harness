using System.Net;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private static async Task<Guid> BoundConversationAsync(string cs, Guid binding)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return (Guid)(await LockOrderAssertions.ScalarAsync(connection,
            $"SELECT conversation_id FROM channel_bindings WHERE id = '{binding}'"))!;
    }

    // Three wakes of the conversation from one event of a fenced connection generation, returned in delivery order. They are
    // written last first, and their ids run the other way, so neither a scan nor id order meets them in delivery order. The
    // middle one is in middleConversation when given.
    private static async Task<Guid[]> InsertWakesInDeliveryOrderAsync(string cs, Guid owner, Guid account, Guid binding,
        Guid conversation, Guid? middleConversation = null)
    {
        var origin = Guid.NewGuid();
        await LockOrderExecuteAsync(cs, LockOrderEventSql, ("event", origin), ("owner", owner), ("account", account),
            ("binding", binding), ("generation", 999L));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.OrderDescending().ToArray();
        for (var index = ids.Length - 1; index >= 0; index--)
            await LockOrderExecuteAsync(cs, """
                INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at,
                        channel_origin_event_id)
                    VALUES (@id, @owner, @conversation, 'runtime', gen_random_uuid(), 'Wake',
                        clock_timestamp() - make_interval(hours => @hours), @event);
                """, ("id", ids[index]), ("owner", owner),
                ("conversation", index == 1 && middleConversation is { } middle ? middle : conversation),
                ("hours", ids.Length - index), ("event", origin));
        return ids;
    }

    // A settled, reported subagent of the parent conversation's finished run: its own conversation and run, which a deletion
    // of the parent (or of their agent) deletes with it.
    private static async Task<(Guid Conversation, Guid Run)> InsertSubagentAsync(string cs, Guid owner, Guid agent, Guid parent)
    {
        Guid parentRun = Guid.NewGuid(), tool = Guid.NewGuid(), child = Guid.NewGuid(), childRun = Guid.NewGuid();
        await LockOrderExecuteAsync(cs, """
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at)
                VALUES (@parent_run, @owner, @parent, 'succeeded', clock_timestamp());
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, exit_code, started_at, completed_at)
                VALUES (@tool, @owner, @agent, @parent, @parent_run, 1, 1, 'call_1', 'subagent_create', 'succeeded', 0,
                    clock_timestamp(), clock_timestamp());
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@child, @owner, @agent, '[Subagent] Child');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at)
                VALUES (@child_run, @owner, @child, 'succeeded', clock_timestamp());
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@child_run,@owner,@parent,@parent,@child,'task-1','Child',@tool);
            INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id,
                    child_conversation_id, member_id, settled_at, summary, reported_at)
                SELECT @child_run, @owner, @parent, @parent_run, execution_scope_id, @child, @child_run,
                    clock_timestamp(), 'Done.', clock_timestamp()
                FROM runs WHERE id = @parent_run;
            """, ("parent_run", parentRun), ("owner", owner), ("parent", parent), ("tool", tool), ("agent", agent),
            ("child", child), ("child_run", childRun));
        return (child, childRun);
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationWakeLockOrderPostgreSqlCases
    {
        // The wake lock order (ConversationWakeStore.LockConversationRunsAndWakesAsync, review/whole-audit-20261106/ch28.md): delivery
        // order, which turn admission and boundary delivery claim in. Route settlement locks the fenced wakes it retires in it
        // before removing any. Before, it removed them in its plan's order: with c written first, it held c while waiting on b.
        [PostgreSqlFact]
        public async Task RouteSettlementRetiresWakesInTheWakeLockOrder()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(cs, $"wake-lock-order-{Guid.NewGuid():N}", "Wake lock order");
            var owner = (await TestDatabase.InitializeAsync(configuration)).Id;
            Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
            using var outboxWake = new ChannelTransportWakeSignal();
            using var inboxWake = new ChannelInboxWakeSignal();
            var lifecycle = new ChannelRouteLifecycle(configuration, outboxWake, inboxWake);
            try
            {
                await InsertLockOrderRouteAsync(cs, owner, account, binding);
                var wakes = await InsertWakesInDeliveryOrderAsync(cs, owner, account, binding, await BoundConversationAsync(cs, binding));
                await LockOrderAssertions.WaitsInLockOrderAsync(cs, "conversation_wakes", wakes, settled: null,
                    () => lifecycle.SettleOwnerAsync(owner, token), column: "id");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner);
            }
        }

        // Route settlement cancels its batch's fenced runs before retiring their wakes: boundary delivery, steering and status
        // observation lock a run before its wakes. Before, settlement removed the wake and then waited for the run, so with the
        // run held by a boundary delivery waiting for that wake, each waited for the other.
        [PostgreSqlFact]
        public async Task RouteSettlementCancelsRunsBeforeRetiringTheirWakes()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(cs, $"wake-run-order-{Guid.NewGuid():N}", "Wake run order");
            var owner = (await TestDatabase.InitializeAsync(configuration)).Id;
            Guid account = Guid.NewGuid(), binding = Guid.NewGuid(), origin = Guid.NewGuid(), run = Guid.NewGuid(), wake = Guid.NewGuid();
            using var outboxWake = new ChannelTransportWakeSignal();
            using var inboxWake = new ChannelInboxWakeSignal();
            var lifecycle = new ChannelRouteLifecycle(configuration, outboxWake, inboxWake);
            try
            {
                await InsertLockOrderRouteAsync(cs, owner, account, binding);
                await LockOrderExecuteAsync(cs, $"""
                    {LockOrderEventSql}
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, channel_origin_event_id)
                        SELECT @run, @owner, conversation_id, 'running', clock_timestamp(), @event FROM channel_bindings WHERE id = @binding;
                    INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at, channel_origin_event_id)
                        SELECT @wake, @owner, conversation_id, 'runtime', gen_random_uuid(), 'Wake', clock_timestamp(), @event
                        FROM channel_bindings WHERE id = @binding;
                    """, ("event", origin), ("owner", owner), ("account", account), ("binding", binding), ("generation", 999L),
                    ("run", run), ("wake", wake));

                await using var blocker = new NpgsqlConnection(cs);
                await blocker.OpenAsync(token);
                await using (var hold = await blocker.BeginTransactionAsync(token))
                {
                    await LockOrderAssertions.ScalarAsync(blocker, $"SELECT id FROM runs WHERE id = '{run}' FOR UPDATE");
                    var settlement = await LockOrderAssertions.StartBlockedAsync(cs, blocker.ProcessID,
                        () => lifecycle.SettleOwnerAsync(owner, token));
                    await using (var probe = new NpgsqlConnection(cs))
                    {
                        await probe.OpenAsync(token);
                        // Waiting for the run, settlement holds none of its wakes.
                        await LockOrderAssertions.AssertFreeAsync(probe, "conversation_wakes", wake);
                    }
                    await hold.RollbackAsync(token);
                    await settlement.WaitAsync(TimeSpan.FromSeconds(30), token);
                }
                Assert.Equal("cancelled", await LockOrderAssertions.ScalarAsync(blocker, $"SELECT status FROM runs WHERE id = '{run}'"));
                Assert.Null(await LockOrderAssertions.ScalarAsync(blocker, $"SELECT id FROM conversation_wakes WHERE id = '{wake}'"));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner);
            }
        }

        // Deleting a conversation, or an agent with its conversations, deletes their wakes by cascade. The deletion locks them in
        // the wake lock order first (ConversationWakeStore.LockConversationRunsAndWakesAsync). Before, the cascade deleted them in its
        // scan's order: with c written first, it held c while waiting on b.
        [PostgreSqlFact]
        public async Task ConversationAndAgentDeletionLockTheirWakesInTheWakeLockOrder()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"wake-deletion-lock-order-{Guid.NewGuid():N}", "Wake deletion lock order"));
            var owner = user.Id;
            Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
            try
            {
                await InsertLockOrderRouteAsync(cs, owner, account, binding);
                await using var factory = new DatabaseApplicationFactory(cs, user);
                using var client = factory.CreateClient();

                var (agent, conversation) = await InsertDeletableConversationAsync(cs, owner);
                await AssertDeletionLockedInWakeOrderAsync(conversation, $"/api/conversations/{conversation}");
                (agent, conversation) = await InsertDeletableConversationAsync(cs, owner);
                await AssertDeletionLockedInWakeOrderAsync(conversation, $"/api/agents/{agent}");

                async Task AssertDeletionLockedInWakeOrderAsync(Guid conversation, string path) =>
                    await LockOrderAssertions.WaitsInLockOrderAsync(cs, "conversation_wakes",
                        await InsertWakesInDeliveryOrderAsync(cs, owner, account, binding, conversation), settled: null, async () =>
                        {
                            using var response = await client.DeleteAsync(path, token);
                            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                        }, column: "id");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner);
            }
        }

        // The deletion locks its subagents' wakes too, in the same order: the middle wake is the subagent conversation's. Without
        // them it locked the parent's two, the later included, and met the subagent's only in the cascade.
        [PostgreSqlFact]
        public async Task ConversationAndAgentDeletionLockTheirSubagentsWakesInTheWakeLockOrder()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"wake-subagent-lock-order-{Guid.NewGuid():N}", "Wake subagent lock order"));
            var owner = user.Id;
            Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
            try
            {
                await InsertLockOrderRouteAsync(cs, owner, account, binding);
                await using var factory = new DatabaseApplicationFactory(cs, user);
                using var client = factory.CreateClient();

                var (agent, conversation) = await InsertDeletableConversationAsync(cs, owner);
                await AssertDeletionLockedInWakeOrderAsync(agent, conversation, $"/api/conversations/{conversation}");
                (agent, conversation) = await InsertDeletableConversationAsync(cs, owner);
                await AssertDeletionLockedInWakeOrderAsync(agent, conversation, $"/api/agents/{agent}");

                async Task AssertDeletionLockedInWakeOrderAsync(Guid agent, Guid conversation, string path)
                {
                    var (child, _) = await InsertSubagentAsync(cs, owner, agent, conversation);
                    await LockOrderAssertions.WaitsInLockOrderAsync(cs, "conversation_wakes",
                        await InsertWakesInDeliveryOrderAsync(cs, owner, account, binding, conversation, child), settled: null,
                        async () =>
                        {
                            using var response = await client.DeleteAsync(path, token);
                            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                        }, column: "id");
                    Assert.Null(await ScalarAsync($"SELECT id FROM conversations WHERE id = '{child}'"));
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner);
            }

            async Task<object?> ScalarAsync(string sql)
            {
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(token);
                return await LockOrderAssertions.ScalarAsync(connection, sql);
            }
        }

        // A deletion locks the runs it deletes before their wakes, as every other path does (ConversationWakeStore
        // .LockConversationRunsAndWakesAsync). Route settlement can hold a finished run of the deleted conversation: its
        // cancellation's UPDATE keeps the lock on a run that finished while it waited, then settlement locks the fenced wakes.
        // Here the subagent's run is held. Before, the deletion locked the wakes first and waited on that run in its cascade,
        // holding them: with settlement waiting on one of those wakes, each waited for the other.
        [PostgreSqlFact]
        public async Task ConversationAndAgentDeletionLockTheirRunsBeforeTheirWakes()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"wake-deletion-run-order-{Guid.NewGuid():N}", "Wake deletion run order"));
            var owner = user.Id;
            Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
            try
            {
                await InsertLockOrderRouteAsync(cs, owner, account, binding);
                await using var factory = new DatabaseApplicationFactory(cs, user);
                using var client = factory.CreateClient();

                var (agent, conversation) = await InsertDeletableConversationAsync(cs, owner);
                await AssertDeletionLocksRunsFirstAsync(agent, conversation, $"/api/conversations/{conversation}");
                (agent, conversation) = await InsertDeletableConversationAsync(cs, owner);
                await AssertDeletionLocksRunsFirstAsync(agent, conversation, $"/api/agents/{agent}");

                async Task AssertDeletionLocksRunsFirstAsync(Guid agent, Guid conversation, string path)
                {
                    var (child, childRun) = await InsertSubagentAsync(cs, owner, agent, conversation);
                    var wakes = await InsertWakesInDeliveryOrderAsync(cs, owner, account, binding, conversation, child);
                    await using var blocker = new NpgsqlConnection(cs);
                    await blocker.OpenAsync(token);
                    await using (var hold = await blocker.BeginTransactionAsync(token))
                    {
                        await LockOrderAssertions.ScalarAsync(blocker, $"SELECT id FROM runs WHERE id = '{childRun}' FOR UPDATE");
                        var deletion = await LockOrderAssertions.StartBlockedAsync(cs, blocker.ProcessID, async () =>
                        {
                            using var response = await client.DeleteAsync(path, token);
                            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                        });
                        await using (var probe = new NpgsqlConnection(cs))
                        {
                            await probe.OpenAsync(token);
                            // Waiting for the run, the deletion holds none of the wakes.
                            foreach (var wake in wakes)
                                await LockOrderAssertions.AssertFreeAsync(probe, "conversation_wakes", wake);
                        }
                        await hold.RollbackAsync(token);
                        await deletion.WaitAsync(TimeSpan.FromSeconds(30), token);
                    }
                    Assert.Null(await LockOrderAssertions.ScalarAsync(blocker, $"SELECT id FROM runs WHERE id = '{childRun}'"));
                    foreach (var wake in wakes)
                        Assert.Null(await LockOrderAssertions.ScalarAsync(blocker, $"SELECT id FROM conversation_wakes WHERE id = '{wake}'"));
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner);
            }
        }
    }
}
