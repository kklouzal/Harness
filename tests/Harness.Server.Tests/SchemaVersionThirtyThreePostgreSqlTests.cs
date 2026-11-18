using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 33 (EbaySettingsStore.SchemaSql, docs/ebay.md): the instance's eBay keyset, one ebay_settings row with its revision,
/// switch, marketplace, Client ID and encrypted Client Secret. RestoreSchemaThirtyTwoSql is the release's down-SQL: it drops the
/// table (the saved keyset is lost and must be entered again after a later upgrade; nothing else refers to it). It acts only
/// while the table exists, so it composes with the earlier steps' down-SQL. Run the schema-32 image's migration job
/// afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtyThreePostgreSqlTests
{
    internal const string RestoreSchemaThirtyTwoSql = """
        DO $restore33$ BEGIN
            IF to_regclass('ebay_settings') IS NOT NULL THEN
                UPDATE harness_schema_version SET version = 32;
                DROP TABLE ebay_settings;
            END IF;
        END $restore33$;
        """;

    [PostgreSqlFact]
    public async Task TheKeysetTableMigratesInPlaceRefusesInvalidRowsAndTheDownSqlDropsOnlyIt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema33-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema33-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = upgraded.ConnectionString;
        const string tableSql = "SELECT count(*) FROM pg_tables WHERE schemaname=current_schema() AND tablename='ebay_settings'";
        Assert.Equal(1L, await ScalarAsync<long>(cs, tableSql));

        // An enabled row needs a keyset; the Client ID and its ciphertext come together; the marketplace is an eBay ID.
        foreach (var refused in new[]
                 {
                     "INSERT INTO ebay_settings(revision,enabled,marketplace) VALUES(gen_random_uuid(),TRUE,'EBAY_US')",
                     "INSERT INTO ebay_settings(revision,enabled,marketplace,client_id) VALUES(gen_random_uuid(),FALSE,'EBAY_US','id')",
                     "INSERT INTO ebay_settings(revision,enabled,marketplace) VALUES(gen_random_uuid(),FALSE,'US')",
                     "INSERT INTO ebay_settings(revision,enabled,marketplace,client_id,protected_client_secret) VALUES(gen_random_uuid(),FALSE,'EBAY_US','id','\\x00')",
                 })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused))).SqlState);
        await ExecuteAsync(cs, "INSERT INTO ebay_settings(revision,enabled,marketplace) VALUES(gen_random_uuid(),FALSE,'EBAY_GB')");
        Assert.Equal("23505", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "INSERT INTO ebay_settings(revision,enabled,marketplace) VALUES(gen_random_uuid(),FALSE,'EBAY_US')"))).SqlState);

        // Down, twice (idempotent): the table is gone, version 32, and this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + SchemaVersionThirtyFivePostgreSqlTests.RestoreSchemaThirtyFourSql
            + SchemaVersionThirtyFourPostgreSqlTests.RestoreSchemaThirtyThreeSql + RestoreSchemaThirtyTwoSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + SchemaVersionThirtyFivePostgreSqlTests.RestoreSchemaThirtyFourSql
            + SchemaVersionThirtyFourPostgreSqlTests.RestoreSchemaThirtyThreeSql + RestoreSchemaThirtyTwoSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, tableSql));
        Assert.Equal(32, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 32 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: an empty table, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM ebay_settings"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
