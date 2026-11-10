using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 12 (MultiUserMemoryLookups): the per-binding "Allow memory lookups" setting and the claim-time tool exclusions of a
/// multi-user conversation. Release 11 (subagents v2) is built on another branch; until the two are integrated this
/// branch migrates from schema 10, and at integration RestoreSchemaTenSql becomes the step to schema 11, chained before
/// release 11's down-SQL. A multi-user binding's database then migrates in place, starts with lookups off (the safe
/// default the owner chose), and ends with the catalog a fresh database has. RestoreSchemaTenSql is also the release's
/// down-SQL; it forgets which bindings allowed lookups, turns active memory off on multi-user bindings and restores schema 8's
/// active-memory check. A run claimed under schema 12 keeps its stored set, which an older
/// release reads as ordinary switched-off tools.
/// </summary>
public sealed class SchemaVersionTwelvePostgreSqlTests
{
    // Everything schema 12 added, taken away again.
    internal const string RestoreSchemaTenSql = """
        UPDATE harness_schema_version SET version = 10;
        UPDATE channel_bindings SET active_memory = FALSE WHERE multi_user AND active_memory;
        ALTER TABLE channel_bindings DROP CONSTRAINT IF EXISTS channel_bindings_active_memory_check;
        ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_active_memory_check
            CHECK (NOT active_memory OR (NOT multi_user AND NOT ('memory_search' = ANY (disabled_tools))));
        DROP FUNCTION IF EXISTS harness_run_tool_exclusions(uuid, uuid);
        DROP FUNCTION IF EXISTS harness_memory_lookups_blocked(uuid, uuid);
        ALTER TABLE channel_bindings DROP CONSTRAINT IF EXISTS channel_bindings_memory_lookups_multi_user,
            DROP COLUMN IF EXISTS allow_memory_lookups;

        """;

    [PostgreSqlFact]
    public async Task SchemaTenMigratesInPlaceWithLookupsOffAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema12-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema12-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        var (agent, conversation, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Room agent','Answer.');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Account','cloak','{}','authenticated',TRUE);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                conversation_kind,native_scope_id,native_conversation_id,multi_user,allow_memory_lookups,active_memory)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room',TRUE,TRUE,TRUE);
            """, ("owner", owner), ("agent", agent), ("conversation", conversation), ("binding", binding), ("account", Guid.NewGuid()));
        await ExecuteAsync(cs, RestoreSchemaTenSql);
        Assert.False(await ScalarAsync<bool>(cs, "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'channel_bindings' AND column_name = 'allow_memory_lookups')"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace AND proname IN ('harness_run_tool_exclusions', 'harness_memory_lookups_blocked')"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 10 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, $"SELECT allow_memory_lookups OR active_memory FROM channel_bindings WHERE id = '{binding}'"));
        Assert.Contains("allow_memory_lookups", await ScalarAsync<string>(cs,
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'channel_bindings_active_memory_check' AND conrelid = 'channel_bindings'::regclass"),
            StringComparison.Ordinal);
        Assert.Equal(MultiUserMemoryLookups.RetrievalTools, await ScalarAsync<string[]>(cs,
            $"SELECT harness_run_tool_exclusions('{owner}', '{conversation}')"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
