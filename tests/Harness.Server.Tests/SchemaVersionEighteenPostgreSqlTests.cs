using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 18 (docs/coding.md#checkpoints-turn-commits-and-rewinds): a sync or milestone checkpoint may have no run (the user's own
/// "Sync with base" and saved milestones); the branch start still has none, a step and a turn commit still have one.
/// RestoreSchemaSeventeenSql is the release's down-SQL: run-less sync and milestone checkpoints are deleted, because
/// schema 17's check (only the branch start has no run) cannot hold them and no run made them (their commits stay in
/// the branch, only the restore points and the rewinds recorded to them go), then that check returns under the name
/// it had. Run the schema-17 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionEighteenPostgreSqlTests
{
    internal const string RestoreSchemaSeventeenSql = """
        UPDATE harness_schema_version SET version = 17;
        DELETE FROM coding_checkpoints WHERE run_id IS NULL AND kind IN ('sync', 'milestone');
        ALTER TABLE coding_checkpoints DROP CONSTRAINT coding_checkpoints_run_check;
        ALTER TABLE coding_checkpoints ADD CONSTRAINT coding_checkpoints_check CHECK ((kind = 'base') = (run_id IS NULL));
        """;

    [PostgreSqlFact]
    public async Task SchemaSeventeenMigratesInPlaceAllowsRunlessSyncsAndMilestonesAndTheDownSqlDeletesThemAndRestoresTheCheck()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema18-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema18-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Schema 18: a sync and a milestone may have no run; a step and a turn commit may not, and the branch start has none.
        var (agent, project, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (start, turn, sync, milestone, toolMilestone) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string Sha = "0123456789abcdef0123456789abcdef01234567";
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Coding');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp());
            INSERT INTO projects(id,owner_user_id,name,default_branch,default_agent_id,state,main_commit) VALUES(@project,@owner,'Project','main',@agent,'ready',@sha);
            INSERT INTO project_branches(conversation_id,owner_user_id,project_id,agent_id,branch_name,base_commit,worktree_state)
                VALUES(@conversation,@owner,@project,@agent,'harness/coding-1234abcd',@sha,'pending');
            INSERT INTO coding_checkpoints(id,conversation_id,sequence,kind,run_id,commit_sha,tree_sha,label) VALUES
                (@start,@conversation,1,'base',NULL,@sha,@sha,NULL),
                (@turn,@conversation,2,'turn',@run,@sha,@sha,'Turn'),
                (@tool_milestone,@conversation,3,'milestone',@run,@sha,@sha,'By the agent'),
                (@sync,@conversation,4,'sync',NULL,@sha,@sha,'Synced with main'),
                (@milestone,@conversation,5,'milestone',NULL,@sha,@sha,'By the user');
            INSERT INTO coding_rewinds(id,conversation_id,checkpoint_id,scope,origin,safety_ref,safety_commit,previous_tip,restored_paths,state)
                VALUES(gen_random_uuid(),@conversation,@milestone,'files','user','refs/harness/safety/a',@sha,@sha,1,'restored');
            """, ("owner", owner), ("agent", agent), ("project", project), ("conversation", conversation), ("run", run), ("sha", Sha),
            ("start", start), ("turn", turn), ("tool_milestone", toolMilestone), ("sync", sync), ("milestone", milestone));
        const string RunlessTurnSql = "UPDATE coding_checkpoints SET run_id=NULL WHERE id=@checkpoint";
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, RunlessTurnSql, ("checkpoint", turn)))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE coding_checkpoints SET run_id=@run WHERE id=@checkpoint", ("checkpoint", start), ("run", run)))).SqlState);

        // Down: the run-less sync and milestone (and the rewind to one) are gone, the others stay, and schema 17's two
        // table checks are back under the names PostgreSQL gave them, so a run-less milestone is refused again.
        await ExecuteAsync(cs, RestoreSchemaSeventeenSql);
        Assert.Equal("base,milestone,turn", await ScalarAsync<string>(cs,
            "SELECT string_agg(kind, ',' ORDER BY kind) FROM coding_checkpoints WHERE conversation_id=@conversation", ("conversation", conversation)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM coding_rewinds WHERE conversation_id=@conversation", ("conversation", conversation)));
        Assert.Equal("coding_checkpoints_check CHECK (((kind = 'base'::text) = (run_id IS NULL)));coding_checkpoints_check1 CHECK (((kind <> 'snapshot'::text) OR (ref_name IS NOT NULL)))",
            await ScalarAsync<string>(cs, "SELECT string_agg(conname || ' ' || pg_get_constraintdef(oid), ';' ORDER BY conname) FROM pg_constraint " +
                "WHERE conrelid='coding_checkpoints'::regclass AND contype='c' AND conname ~ '^coding_checkpoints_(run_)?check'"));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, RunlessTurnSql, ("checkpoint", toolMilestone)))).SqlState);
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 17 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: a milestone can lose its run and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, RunlessTurnSql, ("checkpoint", toolMilestone));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, RunlessTurnSql, ("checkpoint", turn)))).SqlState);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
