using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 40 (AgentPronouns.SchemaSql, docs/api.md "agent pronouns"): <c>agents.pronouns</c>, at most three entries with
/// no NULL, each 1 to 20 characters and no ASCII character but letters, apostrophe and hyphen (the API checks the rest);
/// existing agents get none. RestoreSchemaThirtyNineSql is the release's down-SQL: it drops the column (and its check)
/// and stamps version 39. It acts only while the column exists, so it composes with the earlier steps' down-SQL. Run the
/// schema-39 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionFortyPostgreSqlTests
{
    internal const string RestoreSchemaThirtyNineSql = """
        DO $restore40$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=to_regclass(format('%I.agents', current_schema()))
                    AND attname='pronouns' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 39;
                ALTER TABLE agents DROP COLUMN pronouns;
            END IF;
        END $restore40$;
        """;

    [PostgreSqlFact]
    public async Task AgentPronounsAreCheckedAndTheDownSqlRestoresSchemaThirtyNine()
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
        Task SetAsync(string[] pronouns) => ExecuteAsync(cs, "UPDATE agents SET pronouns=@pronouns WHERE id=@agent",
            ("agent", agent), ("pronouns", pronouns));
        Task<string> Pronouns() => ScalarAsync<string>(cs, "SELECT array_to_string(pronouns, '/') FROM agents WHERE id=@agent", ("agent", agent));

        // A new agent has none; valid lists are kept as given.
        Assert.Equal("", await Pronouns());
        foreach (var valid in new[] { new[] { "she", "her", "hers" }, ["they"], ["xe", "xem's", "fae-r"], ["él", "ella"], [new string('a', 20)], [] })
        {
            await SetAsync(valid);
            Assert.Equal(string.Join('/', valid), await Pronouns());
        }
        // Too many, empty, too long, spaced, digits, a comma, ASCII punctuation, NULL: refused.
        foreach (var invalid in new[] { new[] { "a", "b", "c", "d" }, [""], [new string('a', 21)], [" she"], ["she "], ["s he"], ["he2"],
                     ["he,him"], ["he", ""], ["he!"], ["he_r"], ["he\tr"], [null!] })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SetAsync(invalid))).SqlState);

        // Down, twice (idempotent): version 39, no column, and this build refuses the database.
        await SetAsync(["she", "her"]);
        await ExecuteAsync(cs, RestoreSchemaThirtyNineSql);
        await ExecuteAsync(cs, RestoreSchemaThirtyNineSql);
        Assert.Equal(39, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='agents' AND column_name='pronouns')"));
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
        Assert.Equal("", await Pronouns());
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
