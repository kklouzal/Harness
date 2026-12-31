using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// One account and one busy channel own nearly every row of the channel tables. PostgreSQL then expects a plain EXISTS to match at
/// once, for everyone, and reads the whole table for whoever has no row. These two questions are asked for every account every
/// few seconds, and for every conversation of a list.
/// </summary>
public sealed class OwnerSkewPlanPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task OneBusyOwnersRowsAreNotReadToAnswerForTheOthers()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var busy = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skew-{Guid.NewGuid():N}", "Busy"), token)).Id;
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skew-{Guid.NewGuid():N}", "Quiet"), token);
        var (agent, channel, chat) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @busy, 'Nova', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@channel, @busy, @agent, 'Room'), (@chat, @busy, @agent, 'Garden');
            """, ("agent", agent), ("busy", busy), ("channel", channel), ("chat", chat));
        await ExecuteAsync(cs, PostgresTestSupport.WithoutReferencesSql);
        await ExecuteAsync(cs, """
            INSERT INTO channel_event_receipts (id, owner_user_id, account_id, stream, event_key, disposition)
                SELECT gen_random_uuid(), @busy, @agent, 'inbound', 'message:' || n, 'route_disabled' FROM generate_series(1, 5000) n;
            INSERT INTO channel_chatter_history (event_id, owner_user_id, conversation_id, live_reason)
                SELECT gen_random_uuid(), @busy, @channel, 'none' FROM generate_series(1, 5000) n;
            ANALYZE channel_event_receipts, channel_chatter_history, conversations, users, channel_routes, channel_bindings, channel_inbound_events;
            """, ("agent", agent), ("busy", busy), ("channel", channel));

        Assert.Equal([busy], await ChannelOwners.AllWithChannelStateAsync(cs, token));
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using (var listed = new NpgsqlCommand($"SELECT c.id FROM conversations c WHERE {ChannelChatterEndpoints.ChatterConversationSql}", connection))
            Assert.Equal(channel, await listed.ExecuteScalarAsync(token));

        foreach (var sql in new[] { $"SELECT {ChannelChatterEndpoints.ChatterConversationSql} FROM conversations c", ChannelOwners.AllWithChannelStateSql })
        {
            await using var explain = new NpgsqlCommand("EXPLAIN " + sql, connection);
            var plan = new List<string>();
            await using (var reader = await explain.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) plan.Add(reader.GetString(0));
            Assert.DoesNotContain(plan, line => line.Contains("Seq Scan on channel_event_receipts", StringComparison.Ordinal)
                || line.Contains("Seq Scan on channel_chatter_history", StringComparison.Ordinal));
        }
    }
}
