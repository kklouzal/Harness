using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 10 (docs/design/feedback.md section 4): user feedback. A schema-9 database migrates in place and ends with the
/// catalog and policies a fresh schema-10 database has. RestoreSchemaNineSql is also the release's down-SQL; it deletes
/// every submission and screenshot, so take the dump first if they matter.
/// </summary>
public sealed class SchemaVersionTenPostgreSqlTests
{
    // Everything schema 10 added, taken away again.
    internal const string RestoreSchemaNineSql = """
        UPDATE harness_schema_version SET version = 9;
        DROP TABLE IF EXISTS feedback_screenshots, feedback;

        """;

    [PostgreSqlFact]
    public async Task SchemaNineMigratesInPlaceAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema10-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema10-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, """
            INSERT INTO feedback (id, owner_user_id, category, body) VALUES (gen_random_uuid(), @owner, 'bug', 'Before the down-migration');
            """, ("owner", owner));
        await ExecuteAsync(cs, RestoreSchemaNineSql);
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('feedback') IS NULL AND to_regclass('feedback_screenshots') IS NULL"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 9 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(10, DatabaseInitializer.SchemaVersion);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback"));
        Assert.Equal("e", await ScalarAsync<string>(cs,
            "SELECT attstorage::text FROM pg_attribute WHERE attrelid='feedback_screenshots'::regclass AND attname='content'"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT relrowsecurity FROM pg_class WHERE oid='feedback'::regclass"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        Assert.Equal(await PoliciesAsync(fresh.ConnectionString), await PoliciesAsync(cs));
    }

    private static async Task<string[]> PoliciesAsync(string cs)
    {
        await using var connection = new Npgsql.NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("""
            SELECT c.relname || ' ' || p.polname || ' ' || p.polcmd::text || ' ' || coalesce(pg_get_expr(p.polqual, p.polrelid), '')
                || ' ' || coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '')
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
            WHERE c.relnamespace = current_schema()::regnamespace AND c.relname LIKE 'feedback%' ORDER BY 1
            """, connection);
        var policies = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) policies.Add(reader.GetString(0));
        return [.. policies];
    }
}
