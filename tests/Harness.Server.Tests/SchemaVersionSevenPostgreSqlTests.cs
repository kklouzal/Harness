using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 7 (review/whole-audit-20261106/pause.md): runs paused for a provider outage and the outage schedule. A schema-6
/// database migrates in place and ends with the catalog a fresh schema-7 database has; the pause columns only exist on a
/// running run, and leaving 'running' ends the pause on every path. RestoreSchemaSixSql is also the release's down-SQL.
/// </summary>
public sealed class SchemaVersionSevenPostgreSqlTests
{
    // Everything schema 7 added, taken away again: the rollback down-SQL (docs: review/whole-audit-20261106/pause.md).
    internal const string RestoreSchemaSixSql = SchemaVersionEightPostgreSqlTests.RestoreSchemaSevenSql + """
        UPDATE harness_schema_version SET version = 6;
        DROP TRIGGER IF EXISTS runs_end_provider_wait ON runs;
        DROP FUNCTION IF EXISTS harness_runs_end_provider_wait();
        DROP INDEX IF EXISTS runs_provider_wait_idx;
        ALTER TABLE runs DROP CONSTRAINT IF EXISTS runs_provider_wait_check,
            DROP COLUMN IF EXISTS provider_wait_since, DROP COLUMN IF EXISTS provider_wait_resume_at,
            DROP COLUMN IF EXISTS provider_wait_state, DROP COLUMN IF EXISTS provider_wait_notice;
        DROP TABLE IF EXISTS provider_outages;
        DROP FUNCTION IF EXISTS harness_owners_with_paused_runs();
        DROP FUNCTION IF EXISTS harness_owners_with_provider_wait_notices();
        CREATE OR REPLACE FUNCTION harness_owners_with_queued_runs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (SELECT owner_user_id FROM runs WHERE status='queued')
            ORDER BY account.id
            $fn$;

        """;

    [PostgreSqlFact]
    public async Task SchemaSixMigratesInPlaceAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema7-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema7-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaSixSql);
        Assert.False(await ScalarAsync<bool>(cs, """
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='runs'::regclass AND attname='provider_wait_since' AND NOT attisdropped)
            """));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('provider_outages') IS NULL"));
        // A schema-6 run in flight: the migration leaves it as it is.
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Conversation');
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
            """, ("agent", Guid.NewGuid()), ("owner", owner), ("conversation", conversation), ("run", run));
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 6 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("queued", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@run", ("run", run)));
        // Only a running run can pause, its state and start go together, and leaving 'running' ends the pause.
        var refusedQueued = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
            "UPDATE runs SET provider_wait_since=clock_timestamp(), provider_wait_state='{\"v\":1}' WHERE id=@run", ("run", run)));
        Assert.Equal("runs_provider_wait_check", refusedQueued.ConstraintName);
        await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run", ("run", run));
        var halfPaused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
            "UPDATE runs SET provider_wait_since=clock_timestamp() WHERE id=@run", ("run", run)));
        Assert.Equal("runs_provider_wait_check", halfPaused.ConstraintName);
        await ExecuteAsync(cs, """
            UPDATE runs SET provider_wait_since=clock_timestamp(), provider_wait_resume_at=clock_timestamp(),
                provider_wait_state='{"v":1}' WHERE id=@run
            """, ("run", run));
        Assert.Equal([owner], await ReadOwnersAsync(cs, "harness_owners_with_paused_runs"));
        Assert.Contains(owner, await ReadOwnersAsync(cs, "harness_owners_with_queued_runs"));
        await ExecuteAsync(cs, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT provider_wait_since IS NULL AND provider_wait_resume_at IS NULL AND provider_wait_state IS NULL FROM runs WHERE id=@run
            """, ("run", run)));
        Assert.Empty(await ReadOwnersAsync(cs, "harness_owners_with_paused_runs"));
        // An outage names a provider and goes with it.
        var provider = await ScalarAsync<Guid>(cs, "SELECT id FROM providers WHERE owner_user_id IS NULL ORDER BY id LIMIT 1");
        await ExecuteAsync(cs, """
            INSERT INTO provider_outages (provider_id, since, next_attempt_at, failed_attempts, failure)
            VALUES (@provider, clock_timestamp(), clock_timestamp() + interval '30 seconds', 0, 'HTTP 503')
            """, ("provider", provider));
        var missing = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, """
            INSERT INTO provider_outages (provider_id, since, next_attempt_at, failed_attempts, failure)
            VALUES (gen_random_uuid(), clock_timestamp(), clock_timestamp(), 0, 'HTTP 503')
            """));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, missing.SqlState);
        await ExecuteAsync(cs, "DELETE FROM provider_outages");

        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    private static async Task<List<Guid>> ReadOwnersAsync(string connectionString, string function)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"SELECT id FROM {function}() AS id", connection);
        var owners = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }
}
