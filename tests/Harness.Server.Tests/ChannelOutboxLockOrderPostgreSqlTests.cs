using System.Net;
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
        Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
        try
        {
            await InsertLockOrderRouteAsync(cs, owner, account, binding);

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
                await LockOrderExecuteAsync(cs, $"""
                    {LockOrderEventSql}
                    INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, conversation_kind, native_scope_id,
                            native_conversation_id, content, presentation_pending, status, created_at, available_at)
                        VALUES (@id, @owner, @account, @event, 'group', 'server', 'lock-order', 'Reply', FALSE, 'queued',
                            clock_timestamp() - @age + make_interval(secs => @order), clock_timestamp() - @age + make_interval(secs => @order));
                    """, ("event", Guid.NewGuid()), ("owner", owner), ("account", account), ("binding", binding),
                    ("generation", connectionGeneration), ("id", ids[index]), ("age", age), ("order", (double)(ids.Length - index)));
            await AssertWaitsInIdOrderAsync(cs, "channel_outbox", ids, "failed", async () =>
            {
                await using var ownerDb = await OwnerDb.BeginAsync(cs, owner, token);
                await using var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
                command.Parameters.AddWithValue("owner", owner);
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                await command.ExecuteNonQueryAsync(token);
                await ownerDb.CommitAsync(token);
            });
        }
    }

    // Deleting a conversation, or an agent with its conversations, deletes its runs' outbox rows by cascade. The deletion
    // locks them in id order first (ChannelOutboxStore.LockConversationDeliveryAsync, review/whole-audit-20261106/residual.md,
    // CH-27). Before, the cascade deleted them run by run: with c's run written first, it held c while waiting on b.
    [PostgreSqlFact]
    public async Task ConversationAndAgentDeletionLockTheirOutboxRowsInIdOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"channel-deletion-lock-order-{Guid.NewGuid():N}", "Deletion lock order"));
        var owner = user.Id;
        Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
        try
        {
            await InsertLockOrderRouteAsync(cs, owner, account, binding);
            await using var factory = new DatabaseApplicationFactory(cs, user);
            using var client = factory.CreateClient();

            var (agent, conversation) = await InsertDeletableConversationAsync();
            await AssertDeletionLockedInIdOrderAsync(conversation, $"/api/conversations/{conversation}");
            (agent, conversation) = await InsertDeletableConversationAsync();
            await AssertDeletionLockedInIdOrderAsync(conversation, $"/api/agents/{agent}");

            async Task AssertDeletionLockedInIdOrderAsync(Guid conversation, string path)
            {
                var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
                for (var index = ids.Length - 1; index >= 0; index--)
                    await LockOrderExecuteAsync(cs, $"""
                        {LockOrderEventSql}
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at)
                            VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp());
                        INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, source_run_id, conversation_kind,
                                native_scope_id, native_conversation_id, content, presentation_pending, status, last_error)
                            VALUES (@id, @owner, @account, @event, @run, 'group', 'server', 'lock-order', 'Reply', FALSE,
                                'failed', 'Not sent.');
                        """, ("event", Guid.NewGuid()), ("owner", owner), ("account", account), ("binding", binding),
                        ("generation", 0L), ("run", Guid.NewGuid()), ("conversation", conversation), ("id", ids[index]));
                await AssertWaitsInIdOrderAsync(cs, "channel_outbox", ids, settled: null, async () =>
                {
                    using var response = await client.DeleteAsync(path, token);
                    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                });
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner);
        }

        async Task<(Guid Agent, Guid Conversation)> InsertDeletableConversationAsync()
        {
            Guid agent = Guid.NewGuid(), conversation = Guid.NewGuid();
            await LockOrderExecuteAsync(cs, """
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Deleted', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Deleted');
                """, ("agent", agent), ("owner", owner), ("conversation", conversation));
            return (agent, conversation);
        }
    }

    // The same order in the voice outbox: the voice claim's recovery of playbacks whose lease ran out, and route
    // settlement's voice updates, lock the rows they change in id order (review/whole-audit-20261106/D13-last.md). Before,
    // the claim's recovery and settlement each changed the owner's expired playbacks in their own scan order.
    [PostgreSqlFact]
    public async Task VoiceOutboxRecoveryAndRouteSettlementLockTheirRowsInIdOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"voice-lock-order-{Guid.NewGuid():N}", "Voice lock order");
        var owner = (await TestDatabase.InitializeAsync(configuration)).Id;
        Guid account = Guid.NewGuid(), binding = Guid.NewGuid();
        try
        {
            await InsertLockOrderRouteAsync(cs, owner, account, binding);
            var store = new ChannelVoiceOutboxStore(configuration);

            // Playbacks whose lease ran out: the voice claim recovers them, and finds nothing to claim.
            await AssertLockedInIdOrderAsync("playing", connectionGeneration: 0, async () =>
                Assert.Null(await store.ClaimAsync(token, [owner])));
            // Playbacks whose lease ran out, then queued replies of a fenced connection generation: route settlement.
            foreach (var status in new[] { "playing", "queued" })
                await AssertLockedInIdOrderAsync(status, connectionGeneration: 999, async () =>
                {
                    await using var ownerDb = await OwnerDb.BeginAsync(cs, owner, token);
                    await using var command = new NpgsqlCommand(ChannelRouteLifecycle.SettleDeliverySql, ownerDb.Connection, ownerDb.Transaction);
                    command.Parameters.AddWithValue("owner", owner);
                    command.Parameters.AddWithValue("batch", 200);
                    await command.ExecuteNonQueryAsync(token);
                    await ownerDb.CommitAsync(token);
                });
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner);
        }

        async Task AssertLockedInIdOrderAsync(string status, long connectionGeneration, Func<Task> statement)
        {
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
            for (var index = ids.Length - 1; index >= 0; index--)
                await LockOrderExecuteAsync(cs, $"""
                    {LockOrderEventSql}
                    INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, native_scope_id,
                            native_conversation_id, content, status, attempt_count, lease_until, created_at)
                        VALUES (@id, @owner, @account, @binding, @event, 'server', 'lock-order', 'Reply', @status,
                            CASE WHEN @status = 'playing' THEN 1 ELSE 0 END,
                            CASE WHEN @status = 'playing' THEN clock_timestamp() - interval '1 hour' + make_interval(secs => @order) END,
                            clock_timestamp() - interval '2 hours' + make_interval(secs => @order));
                    """, ("event", Guid.NewGuid()), ("owner", owner), ("account", account), ("binding", binding),
                    ("generation", connectionGeneration), ("id", ids[index]), ("status", status), ("order", (double)(ids.Length - index)));
            await AssertWaitsInIdOrderAsync(cs, "channel_voice_outbox", ids, "skipped", statement);
        }
    }

    // An inbound event of the binding's route at connection generation @generation: one outbox row's source (@event).
    private const string LockOrderEventSql = """
        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                native_scope_id, native_conversation_id, native_user_id, native_message_id, content, status, binding_id,
                route_generation, connection_generation, conversation_id)
            SELECT @event, @owner, @account, 'message:' || @event, 'message', 'group', 'server', 'lock-order', 'user',
                @event::text, 'Hi', 'admitted', id, route_generation, @generation, conversation_id
            FROM channel_bindings WHERE id = @binding;
        """;

    private static Task InsertLockOrderRouteAsync(string cs, Guid owner, Guid account, Guid binding) =>
        LockOrderExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Lock order');
            INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state,
                    authentication_display_name, enabled)
                VALUES (@account, @owner, 'Channel', 'cloak', '{}'::jsonb, 'authenticated', 'bot', TRUE);
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                    conversation_kind, native_scope_id, native_conversation_id, enabled)
                VALUES (@binding, @owner, @account, @agent, @conversation, 'Channel', 'group', 'server', 'lock-order', TRUE);
            """, ("agent", Guid.NewGuid()), ("owner", owner), ("conversation", Guid.NewGuid()), ("account", account),
            ("binding", binding));

    // Rows ids[0] < ids[1] < ids[2] of the table. With the middle one held elsewhere, the statement must wait on it holding
    // the first only (the last, after it in id order, is still free), and once it is released settle all three (null: deleted).
    private static async Task AssertWaitsInIdOrderAsync(string cs, string table, Guid[] ids, string? settled, Func<Task> run)
    {
        var token = TestContext.Current.CancellationToken;
        var (a, b, c) = (ids[0], ids[1], ids[2]);
        await using var blocker = new NpgsqlConnection(cs);
        await blocker.OpenAsync(token);
        await using var hold = await blocker.BeginTransactionAsync(token);
        await LockOrderScalarAsync(blocker, $"SELECT id FROM {table} WHERE id = '{b}' FOR UPDATE");
        var blockerPid = blocker.ProcessID;

        var statement = Task.Run(run, token);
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
                Assert.Equal(c, await LockOrderScalarAsync(probe, $"SELECT id FROM {table} WHERE id = '{c}' FOR UPDATE NOWAIT"));
                await tryLater.RollbackAsync(token);
            }
            await using var tryEarlier = await probe.BeginTransactionAsync(token);
            var earlier = await Assert.ThrowsAsync<PostgresException>(() =>
                LockOrderScalarAsync(probe, $"SELECT id FROM {table} WHERE id = '{a}' FOR UPDATE NOWAIT"));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, earlier.SqlState);
        }

        await hold.RollbackAsync(token);
        await statement.WaitAsync(TimeSpan.FromSeconds(30), token);
        foreach (var id in ids)
            Assert.Equal(settled, await LockOrderScalarAsync(blocker, $"SELECT status FROM {table} WHERE id = '{id}'"));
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
