using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Every deployment replays the whole migration, so what is already converted must not be written again.</summary>
public sealed class MigrationReplayPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AReplayRewritesNoRowButTheVersion()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"replay-{Guid.NewGuid():N}", "Replay");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var (agent, conversation, run, message) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', 'Nova');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Observed');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at) VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp());
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, role, content, run_sequence) VALUES (@message, @owner, @conversation, @run, 'user', 'Task', 0);
            """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("run", run), ("message", message));

        // The first replay gives the providers this configuration imported their Use for setting.
        await DatabaseInitializer.MigrateAsync(configuration, token);
        var before = await RowVersionsAsync(cs, token);
        Assert.Contains(before, table => table.Name == "conversations");
        await DatabaseInitializer.MigrateAsync(configuration, token);
        // The version row is written by every migration; it is what the serving process waits for.
        Assert.Equal(["harness_schema_version"], before.Except(await RowVersionsAsync(cs, token)).Select(table => table.Name));
    }

    /// <summary>Each table that has rows, with a digest of where they are and which transaction wrote them: any write changes it.</summary>
    private static async Task<List<(string Name, string Digest)>> RowVersionsAsync(string cs, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        var names = new List<string>();
        await using (var tables = new NpgsqlCommand("SELECT relname::text FROM pg_class WHERE relkind = 'r' AND relnamespace = current_schema()::regnamespace ORDER BY 1", connection))
        await using (var reader = await tables.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) names.Add(reader.GetString(0));
        var versions = new List<(string, string)>();
        foreach (var name in names)
        {
            await using var digest = new NpgsqlCommand($"SELECT md5(string_agg(t.ctid::text || t.xmin::text, ',' ORDER BY t.ctid)) FROM \"{name}\" t", connection);
            if (await digest.ExecuteScalarAsync(token) is string value) versions.Add((name, value));
        }
        return versions;
    }
}
