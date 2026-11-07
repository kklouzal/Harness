using System.Net;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    // The wake lock order (ConversationWakeStore.LockConversationWakesAsync, review/whole-audit-20261106/ch28.md): delivery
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
    // the wake lock order first (ConversationWakeStore.LockConversationWakesAsync). Before, the cascade deleted them in its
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

    private static async Task<Guid> BoundConversationAsync(string cs, Guid binding)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return (Guid)(await LockOrderAssertions.ScalarAsync(connection,
            $"SELECT conversation_id FROM channel_bindings WHERE id = '{binding}'"))!;
    }

    // Three wakes of the conversation from one event of a fenced connection generation, returned in delivery order. They are
    // written last first, and their ids run the other way, so neither a scan nor id order meets them in delivery order.
    private static async Task<Guid[]> InsertWakesInDeliveryOrderAsync(string cs, Guid owner, Guid account, Guid binding,
        Guid conversation)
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
                """, ("id", ids[index]), ("owner", owner), ("conversation", conversation), ("hours", ids.Length - index),
                ("event", origin));
        return ids;
    }
}
