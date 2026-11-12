using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 28 (SkillStore.RequestSkillsSchemaSql, ChannelBindingNames.MissSchemaSql): runs.request_skill_ids, the skills a
/// turn's request sent, which a replay of that request is compared with; and channel_bindings.native_conversation_name_miss
/// with native_conversation_name_missed_at, the last channel-name read that gave no current name, with a check that they
/// come together and name a known outcome. All three are null on existing rows, which behave as before (a replay of an
/// earlier run is compared with its message's attachments; the next opening of a binding reads its name).
/// RestoreSchemaTwentySevenSql is the release's down-SQL: it drops the three columns and the check, losing only the
/// recorded request skills (a replay of such a run is then compared with the attachments again) and the misses. Run the
/// schema-27 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyEightPostgreSqlTests
{
    internal const string RestoreSchemaTwentySevenSql = SchemaVersionTwentyNinePostgreSqlTests.RestoreSchemaTwentyEightSql + """
        UPDATE harness_schema_version SET version = 27;
        ALTER TABLE runs DROP COLUMN IF EXISTS request_skill_ids;
        ALTER TABLE channel_bindings DROP CONSTRAINT IF EXISTS channel_bindings_native_conversation_name_miss_check,
            DROP COLUMN IF EXISTS native_conversation_name_miss,
            DROP COLUMN IF EXISTS native_conversation_name_missed_at;
        """;

    private const string ColumnsSql = """
        SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid='runs'::regclass AND attname='request_skill_ids' AND NOT attisdropped)
             + (SELECT count(*) FROM pg_attribute WHERE attrelid='channel_bindings'::regclass
                 AND attname IN ('native_conversation_name_miss','native_conversation_name_missed_at') AND NOT attisdropped)
             + (SELECT count(*) FROM pg_constraint WHERE conrelid='channel_bindings'::regclass
                 AND conname='channel_bindings_native_conversation_name_miss_check')
        """;

    [PostgreSqlFact]
    public async Task RequestSkillsAndNameMissesMigrateInPlaceAndTheDownSqlDropsOnlyThem()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema28-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema28-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Assert.Equal(4L, await ScalarAsync<long>(cs, ColumnsSql));

        var (agent, conversation, run, account, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO runs(id,owner_user_id,conversation_id,request_id,request_skill_ids,status)
                VALUES(@run,@owner,@conversation,'request-1',ARRAY[gen_random_uuid()],'queued');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,native_conversation_name_miss,native_conversation_name_missed_at)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room','offline',clock_timestamp());
            """, ("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run), ("account", account), ("binding", binding));
        // The check: a miss and its time come together, and the miss is a known outcome.
        foreach (var refused in new[] { "UPDATE channel_bindings SET native_conversation_name_missed_at=NULL WHERE id=@binding",
            "UPDATE channel_bindings SET native_conversation_name_miss=NULL WHERE id=@binding",
            "UPDATE channel_bindings SET native_conversation_name_miss='current' WHERE id=@binding" })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused, ("binding", binding)))).SqlState);

        // Down: the columns and the check are gone, the run and the binding stay, and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaTwentySevenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, ColumnsSql));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE id=@run AND request_id='request-1'", ("run", run)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_bindings WHERE id=@binding", ("binding", binding)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 27 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }
        // The down step is repeatable, as the chain repeats it.
        await ExecuteAsync(cs, RestoreSchemaTwentySevenSql);

        // Up again, twice: the existing rows have nothing recorded, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT request_skill_ids IS NULL FROM runs WHERE id=@run", ("run", run)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT native_conversation_name_miss IS NULL AND native_conversation_name_missed_at IS NULL FROM channel_bindings WHERE id=@binding",
            ("binding", binding)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
