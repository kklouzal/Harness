using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 24 (docs/coding.md#checkpoints-turn-commits-and-rewinds): coding_checkpoints.noted_at, when the agent was told
/// of a sync or milestone the user made outside a turn (CodingSchema.NotedCheckpointsSql). The user's syncs and milestones
/// that exist at the migration are marked noted, once. RestoreSchemaTwentyThreeSql is the release's down-SQL: it drops the
/// column and nothing else, so no checkpoint is lost; migrating up again marks the existing ones noted again. Run the
/// schema-23 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyFourPostgreSqlTests
{
    internal const string RestoreSchemaTwentyThreeSql = SchemaVersionTwentyFivePostgreSqlTests.RestoreSchemaTwentyFourSql + """
        UPDATE harness_schema_version SET version = 23;
        ALTER TABLE coding_checkpoints DROP COLUMN noted_at;
        """;

    [PostgreSqlFact]
    public async Task SchemaTwentyThreeMigratesInPlaceMarksExistingUserCheckpointsNotedOnceAndTheDownSqlDropsTheColumn()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema24-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema24-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        var (agent, project, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string Sha = "0123456789abcdef0123456789abcdef01234567";
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Coding');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp());
            INSERT INTO projects(id,owner_user_id,name,default_branch,default_agent_id,state,main_commit) VALUES(@project,@owner,'Project','main',@agent,'ready',@sha);
            INSERT INTO project_branches(conversation_id,owner_user_id,project_id,agent_id,branch_name,base_commit,worktree_state)
                VALUES(@conversation,@owner,@project,@agent,'harness/coding-1234abcd',@sha,'pending');
            INSERT INTO coding_checkpoints(id,conversation_id,sequence,kind,run_id,commit_sha,tree_sha,label) VALUES
                (gen_random_uuid(),@conversation,1,'base',NULL,@sha,@sha,NULL),
                (gen_random_uuid(),@conversation,2,'milestone',@run,@sha,@sha,'By the agent'),
                (gen_random_uuid(),@conversation,3,'sync',NULL,@sha,@sha,'Synced with main'),
                (gen_random_uuid(),@conversation,4,'milestone',NULL,@sha,@sha,'By the user');
            """, ("owner", owner), ("agent", agent), ("project", project), ("conversation", conversation), ("run", run), ("sha", Sha));
        const string Pending = "SELECT count(*) FROM coding_checkpoints WHERE run_id IS NULL AND kind IN ('sync','milestone') AND noted_at IS NULL";
        const string Noted = "SELECT count(*) FROM coding_checkpoints WHERE noted_at IS NOT NULL";
        // Made at schema 24: both are news for the agent's next turn.
        Assert.Equal(2L, await ScalarAsync<long>(cs, Pending));

        // Down: the column is gone and every checkpoint stays.
        await ExecuteAsync(cs, RestoreSchemaTwentyThreeSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid='coding_checkpoints'::regclass AND attname='noted_at' AND NOT attisdropped"));
        Assert.Equal(4L, await ScalarAsync<long>(cs, "SELECT count(*) FROM coding_checkpoints"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 23 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up from schema 23: the user's existing sync and milestone are marked noted (they are not news), nothing else is.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, Pending));
        Assert.Equal(2L, await ScalarAsync<long>(cs, Noted));
        // A second migration run does not mark one made since.
        await ExecuteAsync(cs, """
            INSERT INTO coding_checkpoints(id,conversation_id,sequence,kind,run_id,commit_sha,tree_sha,label)
                VALUES(gen_random_uuid(),@conversation,5,'milestone',NULL,@sha,@sha,'After the migration');
            """, ("conversation", conversation), ("sha", Sha));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(1L, await ScalarAsync<long>(cs, Pending));
        await ExecuteAsync(cs, "DELETE FROM projects WHERE id=@project", ("project", project));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
