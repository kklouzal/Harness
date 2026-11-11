using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 22 (the Accounts list's last sign-in, AccountSchema.LastSignInIndexSql): one partial index,
/// account_audit_events_sign_in_idx, so reading an account's newest sign-in no longer walks the audit backwards, which for
/// an account that never signed in was the whole table. RestoreSchemaTwentyOneSql is the release's down-SQL: it drops the
/// index and nothing else, so no data is lost. Run the schema-21 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyTwoPostgreSqlTests
{
    internal const string RestoreSchemaTwentyOneSql = SchemaVersionTwentyThreePostgreSqlTests.RestoreSchemaTwentyTwoSql + """
        UPDATE harness_schema_version SET version = 21;
        DROP INDEX account_audit_events_sign_in_idx;
        """;

    private const string IndexCount = "SELECT count(*) FROM pg_indexes WHERE schemaname=current_schema() AND indexname='account_audit_events_sign_in_idx'";

    [PostgreSqlFact]
    public async Task SchemaTwentyOneMigratesInPlaceTheLastSignInReadUsesTheIndexAndTheDownSqlDropsIt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema22-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema22-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // An audit in which this account never signed in: others did, and this one has only other actions.
        await ExecuteAsync(cs, """
            INSERT INTO account_audit_events (at, actor_user_id, action, target_user_id, resource_class, outcome)
            SELECT clock_timestamp() - make_interval(secs => n), other.id, CASE WHEN n % 5 = 0 THEN 'session.login' ELSE 'session.logout' END,
                   other.id, 'session', 'applied'
            FROM generate_series(1, 5000) n JOIN (SELECT gen_random_uuid() AS id FROM generate_series(1, 4)) other ON TRUE;
            INSERT INTO account_audit_events (actor_user_id, action, target_user_id, resource_class, outcome)
            SELECT @owner, 'account.password.change', @owner, 'account', 'applied' FROM generate_series(1, 100);
            ANALYZE account_audit_events;
            """, ("owner", owner));
        // The Accounts list's subquery (AccountStore.SummarySelect), for that account.
        var lastSignIn = $"SELECT max(e.at) FROM account_audit_events e WHERE e.action='session.login' AND e.target_user_id='{owner:D}'";
        async Task<string> PlanAsync()
        {
            await using var connection = new Npgsql.NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using var command = new Npgsql.NpgsqlCommand("EXPLAIN " + lastSignIn, connection);
            await using var reader = await command.ExecuteReaderAsync(token);
            var lines = new List<string>();
            while (await reader.ReadAsync(token)) lines.Add(reader.GetString(0));
            return string.Join('\n', lines);
        }
        Assert.Contains("account_audit_events_sign_in_idx", await PlanAsync(), StringComparison.Ordinal);
        Assert.Equal(DBNull.Value, await ScalarAsync<object>(cs, lastSignIn));

        // Down: the index is gone, the audit is whole, and the read still answers.
        var events = await ScalarAsync<long>(cs, "SELECT count(*) FROM account_audit_events");
        Assert.InRange(events, 20_100L, long.MaxValue);
        await ExecuteAsync(cs, RestoreSchemaTwentyOneSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, IndexCount));
        Assert.Equal(events, await ScalarAsync<long>(cs, "SELECT count(*) FROM account_audit_events"));
        Assert.DoesNotContain("account_audit_events_sign_in_idx", await PlanAsync(), StringComparison.Ordinal);
        Assert.Equal(DBNull.Value, await ScalarAsync<object>(cs, lastSignIn));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 21 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the index is back and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, IndexCount));
        Assert.Contains("account_audit_events_sign_in_idx", await PlanAsync(), StringComparison.Ordinal);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
