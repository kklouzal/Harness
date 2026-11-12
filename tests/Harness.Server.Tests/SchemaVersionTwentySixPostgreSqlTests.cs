using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 26 (ChannelBindingNames.SchemaSql, docs/channels.md#channel-names): channel_bindings.native_conversation_name
/// and native_conversation_name_observed_at, the binding's channel name as the channel last listed it, both null until
/// one is known, so every existing binding starts without a name and gains it when next opened, saved or seen in a
/// directory read. RestoreSchemaTwentyFiveSql is the release's down-SQL: it drops both columns (and their check); only
/// the stored names are lost, and the schema-25 detail never showed them. Run the schema-25 image's migration job
/// afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentySixPostgreSqlTests
{
    internal const string RestoreSchemaTwentyFiveSql = SchemaVersionTwentySevenPostgreSqlTests.RestoreSchemaTwentySixSql + """
        UPDATE harness_schema_version SET version = 25;
        ALTER TABLE channel_bindings DROP COLUMN IF EXISTS native_conversation_name,
            DROP COLUMN IF EXISTS native_conversation_name_observed_at;
        """;

    private const string ColumnsSql = "SELECT count(*) FROM pg_attribute WHERE attrelid='channel_bindings'::regclass "
        + "AND attname IN ('native_conversation_name','native_conversation_name_observed_at') AND NOT attisdropped";

    [PostgreSqlFact]
    public async Task SchemaTwentyFiveMigratesInPlaceWithoutNamesAndTheDownSqlDropsOnlyTheNames()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema26-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema26-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Assert.Equal(2L, await ScalarAsync<long>(cs, ColumnsSql));

        var (agent, conversation, account, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,native_conversation_name,native_conversation_name_observed_at)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room','general',clock_timestamp());
            """, ("owner", owner), ("agent", agent), ("conversation", conversation), ("account", account), ("binding", binding));
        // The check: a name and its time come together, and a blank or oversized name is no name.
        foreach (var refused in new[] { "UPDATE channel_bindings SET native_conversation_name_observed_at=NULL WHERE id=@binding",
            "UPDATE channel_bindings SET native_conversation_name=NULL WHERE id=@binding",
            "UPDATE channel_bindings SET native_conversation_name='   ' WHERE id=@binding",
            "UPDATE channel_bindings SET native_conversation_name=repeat('x', 501) WHERE id=@binding" })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused, ("binding", binding)))).SqlState);
        // Writing a name leaves the route alone: no new generation, so nothing in flight is fenced.
        var generation = await ScalarAsync<long>(cs, "SELECT route_generation FROM channel_bindings WHERE id=@binding", ("binding", binding));
        await ExecuteAsync(cs, "UPDATE channel_bindings SET native_conversation_name='renamed', native_conversation_name_observed_at=clock_timestamp() WHERE id=@binding",
            ("binding", binding));
        Assert.Equal(generation, await ScalarAsync<long>(cs, "SELECT route_generation FROM channel_bindings WHERE id=@binding", ("binding", binding)));

        // Down: both columns and their check are gone, the binding stays, and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaTwentyFiveSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, ColumnsSql));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_constraint WHERE conrelid='channel_bindings'::regclass "
            + "AND conname='channel_bindings_native_conversation_name_check'"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_bindings WHERE id=@binding", ("binding", binding)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 25 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the binding has no name until it is next read, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT native_conversation_name IS NULL AND native_conversation_name_observed_at IS NULL FROM channel_bindings WHERE id=@binding",
            ("binding", binding)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
