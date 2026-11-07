using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    // The outbox lock order (review/whole-audit-20261106/last.md): the claim's expiry and route settlement each lock every
    // outbox row they change in id order before changing any, so neither can hold a row while waiting for one the other
    // holds. Three rows a < b < c are written in the order c, b, a, oldest first, as a scan would meet them. With b held
    // elsewhere, each statement waits on b holding a only: c, after b in id order, is still free.
    [PostgreSqlFact]
    public async Task OutboxExpiryAndRouteSettlementLockTheirRowsInIdOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"channel-lock-order-{Guid.NewGuid():N}", "Lock order"))).Id;
        Guid agent = Guid.NewGuid(), conversation = Guid.NewGuid(), account = Guid.NewGuid(), binding = Guid.NewGuid();
        try
        {
            await LockOrderExecuteAsync(cs, """
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Lock order');
                INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state,
                        authentication_display_name, enabled)
                    VALUES (@account, @owner, 'Channel', 'cloak', '{}'::jsonb, 'authenticated', 'bot', TRUE);
                INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                        conversation_kind, native_scope_id, native_conversation_id, enabled)
                    VALUES (@binding, @owner, @account, @agent, @conversation, 'Channel', 'group', 'server', 'lock-order', TRUE);
                """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("account", account), ("binding", binding));

            // Replies queued over an hour ago: the claim's expiry fails them.
            await AssertLockedInIdOrderAsync(ChannelOutboxStore.ExpireSql, connectionGeneration: 0, age: TimeSpan.FromHours(2),
                [("maximum_age", ChannelOutboxStore.MaximumReplyAge), ("stale_error", ChannelOutboxStore.StaleReplyError)]);
            // Recent replies of a fenced connection generation: route settlement fails them.
            await AssertLockedInIdOrderAsync(ChannelRouteLifecycle.SettleDeliverySql, connectionGeneration: 999, age: TimeSpan.FromMinutes(5),
                [("batch", 200)]);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner);
        }

        async Task AssertLockedInIdOrderAsync(string sql, long connectionGeneration, TimeSpan age, (string Name, object Value)[] parameters)
        {
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
            for (var index = ids.Length - 1; index >= 0; index--)
                await LockOrderExecuteAsync(cs, """
                    INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                            native_scope_id, native_conversation_id, native_user_id, native_message_id, content, status, binding_id,
                            route_generation, connection_generation, conversation_id)
                        SELECT @event, @owner, @account, 'message:' || @event, 'message', 'group', 'server', 'lock-order', 'user',
                            @event::text, 'Hi', 'admitted', id, route_generation, @generation, @conversation
                        FROM channel_bindings WHERE id = @binding;
                    INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, conversation_kind, native_scope_id,
                            native_conversation_id, content, presentation_pending, status, created_at, available_at)
                        VALUES (@id, @owner, @account, @event, 'group', 'server', 'lock-order', 'Reply', FALSE, 'queued',
                            clock_timestamp() - @age + make_interval(secs => @order), clock_timestamp() - @age + make_interval(secs => @order));
                    """, ("event", Guid.NewGuid()), ("owner", owner), ("account", account), ("binding", binding),
                    ("generation", connectionGeneration), ("conversation", conversation), ("id", ids[index]), ("age", age),
                    ("order", (double)(ids.Length - index)));
            var (a, b, c) = (ids[0], ids[1], ids[2]);

            await using var blocker = new NpgsqlConnection(cs);
            await blocker.OpenAsync(token);
            await using var hold = await blocker.BeginTransactionAsync(token);
            await LockOrderScalarAsync(blocker, $"SELECT id FROM channel_outbox WHERE id = '{b}' FOR UPDATE");
            var blockerPid = blocker.ProcessID;

            var statement = Task.Run(async () =>
            {
                await using var ownerDb = await OwnerDb.BeginAsync(cs, owner, token);
                await using var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
                command.Parameters.AddWithValue("owner", owner);
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                await command.ExecuteNonQueryAsync(token);
                await ownerDb.CommitAsync(token);
            }, token);
            await using (var observer = new NpgsqlConnection(cs))
            {
                await observer.OpenAsync(token);
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while ((long)(await LockOrderScalarAsync(observer,
                    $"SELECT count(*) FROM pg_stat_activity WHERE {blockerPid} = ANY(pg_blocking_pids(pid))"))! == 0)
                {
                    Assert.False(statement.IsCompleted, "The statement finished without waiting for the held row.");
                    Assert.True(DateTime.UtcNow < deadline, "The statement never waited for the held row.");
                    await Task.Delay(20, token);
                }
            }

            await using (var probe = new NpgsqlConnection(cs))
            {
                await probe.OpenAsync(token);
                await using (var tryLater = await probe.BeginTransactionAsync(token))
                {
                    // Not locked yet: the waiting statement holds no row after the one it waits for.
                    Assert.Equal(c, await LockOrderScalarAsync(probe, $"SELECT id FROM channel_outbox WHERE id = '{c}' FOR UPDATE NOWAIT"));
                    await tryLater.RollbackAsync(token);
                }
                await using var tryEarlier = await probe.BeginTransactionAsync(token);
                var earlier = await Assert.ThrowsAsync<PostgresException>(() =>
                    LockOrderScalarAsync(probe, $"SELECT id FROM channel_outbox WHERE id = '{a}' FOR UPDATE NOWAIT"));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, earlier.SqlState);
            }

            await hold.RollbackAsync(token);
            await statement.WaitAsync(TimeSpan.FromSeconds(30), token);
            foreach (var id in ids)
                Assert.Equal("failed", await LockOrderScalarAsync(blocker, $"SELECT status FROM channel_outbox WHERE id = '{id}'"));
        }
    }

    private static async Task LockOrderExecuteAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<object?> LockOrderScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }
}
