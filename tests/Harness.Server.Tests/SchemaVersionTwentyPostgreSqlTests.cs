using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 20 (docs/coding.md#checkpoints-turn-commits-and-rewinds): a sync or milestone checkpoint may have no run (the user's own
/// "Sync with base" and saved milestones); the branch start still has none, a step and a turn commit still have one.
/// RestoreSchemaNineteenSql is the release's down-SQL: run-less sync and milestone checkpoints are deleted, because
/// schema 19's check (only the branch start has no run) cannot hold them and no run made them (their commits stay in
/// the branch, only the restore points and the rewinds recorded to them go), then that check returns under the name
/// it had. Run the schema-19 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyPostgreSqlTests
{
    internal const string RestoreSchemaNineteenSql = SchemaVersionTwentyOnePostgreSqlTests.RestoreSchemaTwentySql + """
        UPDATE harness_schema_version SET version = 19;
        DELETE FROM coding_checkpoints WHERE run_id IS NULL AND kind IN ('sync', 'milestone');
        ALTER TABLE coding_checkpoints DROP CONSTRAINT coding_checkpoints_run_check;
        ALTER TABLE coding_checkpoints ADD CONSTRAINT coding_checkpoints_check CHECK ((kind = 'base') = (run_id IS NULL));
        """;

    [PostgreSqlFact]
    public async Task SchemaNineteenMigratesInPlaceAllowsRunlessSyncsAndMilestonesAndTheDownSqlDeletesThemAndRestoresTheCheck()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema20-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema20-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Schema 20: a sync and a milestone may have no run; a step and a turn commit may not, and the branch start has none.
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

        // Down: the run-less sync and milestone (and the rewind to one) are gone, the others stay, and schema 19's two
        // table checks are back under the names PostgreSQL gave them, so a run-less milestone is refused again.
        await ExecuteAsync(cs, RestoreSchemaNineteenSql);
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
            Assert.Contains($"version is 19 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: a milestone can lose its run and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, RunlessTurnSql, ("checkpoint", toolMilestone));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, RunlessTurnSql, ("checkpoint", turn)))).SqlState);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    private const string RunChecksSql = "SELECT COALESCE(string_agg(conname || ' ' || pg_get_constraintdef(oid), ';' ORDER BY conname), '') FROM pg_constraint " +
        "WHERE conrelid='coding_checkpoints'::regclass AND contype='c' AND pg_get_constraintdef(oid) LIKE '%run_id%'";
    private const string NewRunCheck = "coding_checkpoints_run_check CHECK ((((kind <> 'base'::text) OR (run_id IS NULL)) AND " +
        "((kind <> ALL (ARRAY['snapshot'::text, 'turn'::text])) OR (run_id IS NOT NULL))))";

    private static async Task<(PrivatePostgresSchema Fresh, PrivatePostgresSchema Upgraded, Microsoft.Extensions.Configuration.IConfiguration Configuration)> SchemasAsync(string name)
    {
        var token = TestContext.Current.CancellationToken;
        var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema20-{name}-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema20-{name}-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(configuration, token);
        return (fresh, upgraded, configuration);
    }

    // The whole chain: a database taken down to the oldest schema this build converts (every down step, so the run
    // check is schema 4's) and migrated forward through every step ends with the new check and a fresh schema's catalog.
    [PostgreSqlFact]
    public async Task TheOldestMigratableSchemaWalksTheWholeChainToTheNewCheck()
    {
        var token = TestContext.Current.CancellationToken;
        var (fresh, upgraded, configuration) = await SchemasAsync("chain");
        await using var disposeFresh = fresh;
        await using var disposeUpgraded = upgraded;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaFourSql);
        Assert.Equal(DatabaseInitializer.OldestMigratableSchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("coding_checkpoints_check CHECK (((kind = 'base'::text) = (run_id IS NULL)))", await ScalarAsync<string>(cs, RunChecksSql));

        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(NewRunCheck, await ScalarAsync<string>(cs, RunChecksSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    // The old check was never named in the DDL, so its name is whatever PostgreSQL chose when the table was created
    // (coding_checkpoints_check unless that name was taken in the schema): the migration finds it by what it says.
    [PostgreSqlTheory]
    [InlineData("ALTER TABLE coding_checkpoints RENAME CONSTRAINT coding_checkpoints_check TO coding_checkpoints_check2")]
    [InlineData("ALTER TABLE coding_checkpoints RENAME CONSTRAINT coding_checkpoints_check TO \"Checkpoints Check 7\"")]
    [InlineData("ALTER TABLE coding_checkpoints DROP CONSTRAINT coding_checkpoints_check, " +
        "ADD CONSTRAINT coding_checkpoints_kind_run_id_check CHECK ((run_id IS NULL) = ((kind)::text = 'base'))")]
    public async Task TheOldCheckIsReplacedUnderAnyNameAndSpelling(string disguise)
    {
        var token = TestContext.Current.CancellationToken;
        var (fresh, upgraded, configuration) = await SchemasAsync("named");
        await using var disposeFresh = fresh;
        await using var disposeUpgraded = upgraded;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaNineteenSql);
        await ExecuteAsync(cs, disguise);
        Assert.DoesNotContain("coding_checkpoints_check ", await ScalarAsync<string>(cs, RunChecksSql), StringComparison.Ordinal);

        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(NewRunCheck, await ScalarAsync<string>(cs, RunChecksSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    // Neither the old check nor the new one: the migration stops and changes nothing, instead of stamping a database
    // that has no rule about a checkpoint's run. With both (an interrupted hand repair), only the old one goes.
    [PostgreSqlFact]
    public async Task AMissingOldCheckStopsTheMigrationAndBothChecksLeaveTheNewOne()
    {
        var token = TestContext.Current.CancellationToken;
        var (fresh, upgraded, configuration) = await SchemasAsync("missing");
        await using var disposeFresh = fresh;
        await using var disposeUpgraded = upgraded;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaNineteenSql);
        await ExecuteAsync(cs, "ALTER TABLE coding_checkpoints DROP CONSTRAINT coding_checkpoints_check");

        var stopped = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => DatabaseInitializer.MigrateAsync(configuration, token));
        Assert.Equal("P0001", stopped.SqlState);
        Assert.Contains("coding_checkpoints has neither the check (kind = 'base') = (run_id IS NULL) nor coding_checkpoints_run_check", stopped.MessageText, StringComparison.Ordinal);
        Assert.Contains("coding_checkpoints_check1 CHECK", stopped.MessageText, StringComparison.Ordinal);
        Assert.Equal(19, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("", await ScalarAsync<string>(cs, RunChecksSql));

        await ExecuteAsync(cs, """
            ALTER TABLE coding_checkpoints ADD CONSTRAINT coding_checkpoints_check CHECK ((kind = 'base') = (run_id IS NULL)),
                ADD CONSTRAINT coding_checkpoints_run_check
                    CHECK ((kind <> 'base' OR run_id IS NULL) AND (kind NOT IN ('snapshot', 'turn') OR run_id IS NOT NULL));
            """);
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(NewRunCheck, await ScalarAsync<string>(cs, RunChecksSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
