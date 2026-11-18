using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 34 (MultiUserMemoryLookups.TeamRootSql, docs/channels.md "Memory lookups"): harness_memory_lookups_blocked judges a
/// subagent member's conversation, at every depth, by its team's root conversation, so skill learning, skill outcomes and
/// skill matching leave every child of a blocked binding out, not only the binding's own conversation. RestoreSchemaThirtyThreeSql
/// is the release's down-SQL: the function returns to its schema-32 body (children are again covered only through their
/// parent run's stored tool set). It acts only while the schema-34 body is installed, so it composes with the earlier steps'
/// down-SQL. Run the schema-33 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtyFourPostgreSqlTests
{
    internal const string RestoreSchemaThirtyThreeSql = """
        DO $restore34$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_proc WHERE pronamespace=current_schema()::regnamespace
                    AND proname='harness_memory_lookups_blocked' AND prosrc LIKE '%team_members%') THEN
                UPDATE harness_schema_version SET version = 33;
                CREATE OR REPLACE FUNCTION harness_memory_lookups_blocked(p_owner uuid, p_conversation uuid)
                    RETURNS boolean LANGUAGE sql STABLE AS $body$
                    SELECT COALESCE(
                        (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_bindings b
                         WHERE b.conversation_id=p_conversation AND b.owner_user_id=p_owner),
                        (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_binding_subconversations sc
                         INNER JOIN channel_bindings b ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                         WHERE sc.conversation_id=p_conversation AND sc.owner_user_id=p_owner),
                        (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM cron_jobs j
                         LEFT JOIN channel_inbound_events e ON e.id=j.origin_event_id AND e.owner_user_id=j.owner_user_id AND j.deliver_to_origin
                         INNER JOIN channel_bindings b ON b.id=COALESCE(j.delivery_binding_id, e.binding_id) AND b.owner_user_id=j.owner_user_id
                         WHERE j.conversation_id=p_conversation AND j.owner_user_id=p_owner),
                        FALSE)
                $body$;
            END IF;
        END $restore34$;
        """;

    [PostgreSqlFact]
    public async Task ChildrenFollowTheirTeamRootAndTheDownSqlRestoresTheSchemaThirtyTwoBody()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema34-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema34-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Two multi-user rooms (one blocks lookups, one allows them) and a private conversation, each with a depth-1 member;
        // the blocked room's member has a depth-2 member of its own.
        var (agent, account, blocked, allowed, unbound) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (blockedChild, blockedGrandchild, allowedChild, unboundChild, blockedMember) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@blocked,@owner,@agent,'Blocked'),(@allowed,@owner,@agent,'Allowed'),
                (@unbound,@owner,@agent,'Private'),(@blocked_child,@owner,@agent,'Child'),(@blocked_grandchild,@owner,@agent,'Grandchild'),
                (@allowed_child,@owner,@agent,'Child'),(@unbound_child,@owner,@agent,'Child');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,multi_user,allow_memory_lookups)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@blocked,'Blocked','group','server','blocked','text',TRUE,FALSE),
                    (gen_random_uuid(),@owner,@account,@agent,@allowed,'Allowed','group','server','allowed','text',TRUE,TRUE);
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title)
                VALUES(@blocked_member,@owner,@blocked,@blocked,@blocked_child,'child-1','Child'),
                    (gen_random_uuid(),@owner,@allowed,@allowed,@allowed_child,'child-1','Child'),
                    (gen_random_uuid(),@owner,@unbound,@unbound,@unbound_child,'child-1','Child');
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,parent_member_id,depth,conversation_id,handle,title)
                VALUES(gen_random_uuid(),@owner,@blocked,@blocked_child,@blocked_member,2,@blocked_grandchild,'grandchild-1','Grandchild');
            """, ("owner", owner), ("agent", agent), ("account", account), ("blocked", blocked), ("allowed", allowed), ("unbound", unbound),
            ("blocked_child", blockedChild), ("blocked_grandchild", blockedGrandchild), ("allowed_child", allowedChild),
            ("unbound_child", unboundChild), ("blocked_member", blockedMember));
        async Task<bool[]> Blocked(params Guid[] conversations)
        {
            var result = new bool[conversations.Length];
            for (var index = 0; index < conversations.Length; index++)
                result[index] = await ScalarAsync<bool>(cs, "SELECT harness_memory_lookups_blocked(@owner,@conversation)",
                    ("owner", owner), ("conversation", conversations[index]));
            return result;
        }
        Assert.Equal(new[] { true, true, true, false, false, false, false },
            await Blocked(blocked, blockedChild, blockedGrandchild, allowed, allowedChild, unbound, unboundChild));
        // Another owner's conversation of the same id is never judged by this owner's team.
        Assert.False(await ScalarAsync<bool>(cs, "SELECT harness_memory_lookups_blocked(gen_random_uuid(),@conversation)", ("conversation", blockedChild)));

        // Down, twice (idempotent): version 33, the children are no longer judged by their root, and this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + SchemaVersionThirtyFivePostgreSqlTests.RestoreSchemaThirtyFourSql + RestoreSchemaThirtyThreeSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + SchemaVersionThirtyFivePostgreSqlTests.RestoreSchemaThirtyFourSql + RestoreSchemaThirtyThreeSql);
        Assert.Equal(33, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(new[] { true, false, false }, await Blocked(blocked, blockedChild, blockedGrandchild));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 33 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the children follow their root again, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(new[] { true, true }, await Blocked(blockedChild, blockedGrandchild));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
