using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 19 (docs/memory.md#weekly-calibration, "Calibrate now"): agents.active_memory_calibration_requested_at marks an
/// agent whose owner asked for a calibration outside the weekly schedule, and harness_owners_with_active_memory() also
/// returns an owner with such a request. RestoreSchemaEighteenSql is the release's down-SQL: pending requests are
/// dropped with the column (weekly calibration goes on as before) and the owner scan returns to schema 18's. Run the
/// schema-18 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionNineteenPostgreSqlTests
{
    internal const string RestoreSchemaEighteenSql = SchemaVersionTwentyPostgreSqlTests.RestoreSchemaNineteenSql + """
        UPDATE harness_schema_version SET version = 18;
        CREATE OR REPLACE FUNCTION harness_owners_with_active_memory() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND (EXISTS (SELECT 1 FROM agents agent WHERE agent.owner_user_id=account.id AND agent.active_memory)
                OR EXISTS (SELECT 1 FROM channel_bindings binding WHERE binding.owner_user_id=account.id AND binding.active_memory))
            ORDER BY account.id
            $fn$;
        ALTER TABLE agents DROP COLUMN active_memory_calibration_requested_at;
        """;

    [PostgreSqlFact]
    public async Task SchemaEighteenMigratesInPlaceARequestPutsItsOwnerInTheScanAndTheDownSqlDropsIt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema19-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema19-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Task<long> ScannedAsync() => ScalarAsync<long>(cs, "SELECT count(*) FROM harness_owners_with_active_memory() AS id WHERE id=@owner", ("owner", owner));

        // Schema 19: an agent with active memory off is not scanned until its owner asks for a calibration.
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova')", ("agent", agent), ("owner", owner));
        Assert.Equal(0L, await ScannedAsync());
        await ExecuteAsync(cs, "UPDATE agents SET active_memory_calibration_requested_at=clock_timestamp() WHERE id=@agent", ("agent", agent));
        Assert.Equal(1L, await ScannedAsync());

        // Down: the column and the request are gone, the scan is schema 18's, and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaEighteenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid='agents'::regclass " +
            "AND attname='active_memory_calibration_requested_at' AND NOT attisdropped"));
        Assert.Equal(0L, await ScannedAsync());
        await ExecuteAsync(cs, "UPDATE agents SET active_memory=TRUE WHERE id=@agent", ("agent", agent));
        Assert.Equal(1L, await ScannedAsync());
        await ExecuteAsync(cs, "UPDATE agents SET active_memory=FALSE WHERE id=@agent", ("agent", agent));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 18 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the request can be made again and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, "UPDATE agents SET active_memory_calibration_requested_at=clock_timestamp() WHERE id=@agent", ("agent", agent));
        Assert.Equal(1L, await ScannedAsync());
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
