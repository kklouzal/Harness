using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 40 (AgentGender.SchemaSql, docs/api.md "agent gender"): <c>agents.gender</c>, 'female', 'male' or NULL (not
/// set); existing agents have none. RestoreSchemaThirtyNineSql is the release's down-SQL: it drops the column (and its
/// check) and stamps version 39. It acts only while the column exists, so it composes with the earlier steps' down-SQL.
/// Run the schema-39 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionFortyPostgreSqlTests
{
    internal const string RestoreSchemaThirtyNineSql = """
        DO $restore40$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=to_regclass(format('%I.agents', current_schema()))
                    AND attname='gender' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 39;
                ALTER TABLE agents DROP COLUMN gender;
            END IF;
        END $restore40$;
        """;

    [PostgreSqlFact]
    public async Task AgentGenderIsCheckedAndTheDownSqlRestoresSchemaThirtyNine()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema40-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema40-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova')",
            ("owner", owner), ("agent", agent));
        Task SetAsync(object gender) => ExecuteAsync(cs, "UPDATE agents SET gender=@gender::text WHERE id=@agent",
            ("agent", agent), ("gender", gender));
        Task<string> Gender() => ScalarAsync<string>(cs, "SELECT COALESCE(gender, '-') FROM agents WHERE id=@agent", ("agent", agent));

        // A new agent has none; female, male and NULL are kept, anything else is refused.
        Assert.Equal("-", await Gender());
        foreach (var valid in new object[] { "female", "male", DBNull.Value })
        {
            await SetAsync(valid);
            Assert.Equal(valid as string ?? "-", await Gender());
        }
        foreach (var invalid in new[] { "", "Female", "she", "other", " male" })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SetAsync(invalid))).SqlState);

        // Down, twice (idempotent): version 39, no column, and this build refuses the database.
        await SetAsync("female");
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + RestoreSchemaThirtyNineSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + RestoreSchemaThirtyNineSql);
        Assert.Equal(39, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='agents' AND column_name='gender')"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 39 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: existing agents have none, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("-", await Gender());
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
