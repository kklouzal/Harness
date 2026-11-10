using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 14 (isolated worktree members, review/subagents/implementation-r4.md): member branches (source conversation,
/// squash base, unmerged work, reminder and discard marks, the parked status, the sub-branch names), squash merges in
/// coding_conversations, and team_notices with their wake kind. RestoreSchemaThirteenSql is the release's down-SQL: Harness
/// notices and their wakes go, a squash merge in progress is forgotten (its files stay as they are in the worktree), and
/// isolated members lose their coding state: their branch records (with checkpoints and diagnostics) are deleted, while
/// their transcripts stay and they become shared members that retire at the next sweep. Their git branches and worktree
/// directories stay on disk; the schema-13 maintenance removes worktree directories no branch record owns.
/// </summary>
public sealed class SchemaVersionFourteenPostgreSqlTests
{
    // From this build's schema: schema 15's down-SQL first.
    internal const string RestoreSchemaThirteenSql = SchemaVersionFifteenPostgreSqlTests.RestoreSchemaFourteenSql + """
        UPDATE harness_schema_version SET version = 13;
        -- Functions that embed the wake predicates get their schema-13 text back before team_notices goes (SQL-language
        -- bodies are checked when an older step re-creates them); the schema-13 migration job rewrites them anyway.
        DO $restore_wake_functions$ DECLARE f record; definition text; BEGIN
            FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace AND p.prosrc LIKE '%team_notice%' LOOP
                definition := pg_get_functiondef(f.oid);
                definition := regexp_replace(definition,
                    '\s*WHEN ''team_notice'' THEN \(SELECT authority_run_id FROM team_notices WHERE id=wake\.source_id\)', '', 'g');
                definition := replace(definition, ',''team_notice''', '');
                definition := regexp_replace(definition,
                    '\s*OR \(wake\.kind = ''team_notice'' AND EXISTS \(\s*SELECT 1 FROM team_notices waking_notice WHERE waking_notice\.id=wake\.source_id AND waking_notice\.wake\)\s*AND NOT EXISTS \(SELECT 1 FROM team_waits notice_wait WHERE notice_wait\.conversation_id=wake\.conversation_id\)\)',
                    '', 'g');
                EXECUTE definition;
            END LOOP;
        END $restore_wake_functions$;
        DELETE FROM conversation_wakes WHERE kind = 'team_notice';
        ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_kind_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
            CHECK (kind IN ('exec_job','timer','runtime','subagent','agent_message','team_wait'));
        DROP TABLE team_notices;
        UPDATE coding_conversations SET sync_operation = NULL, sync_started_at = NULL, sync_source_conversation_id = NULL,
            sync_source_commit = NULL WHERE sync_operation = 'squash';
        DROP INDEX IF EXISTS coding_conversations_sync_source_idx;
        ALTER TABLE coding_conversations DROP CONSTRAINT coding_conversations_sync_source_check,
            DROP CONSTRAINT coding_conversations_sync_operation_check,
            DROP COLUMN sync_source_conversation_id, DROP COLUMN sync_source_commit;
        ALTER TABLE coding_conversations ADD CONSTRAINT coding_conversations_sync_operation_check
            CHECK (sync_operation IS NULL OR sync_operation IN ('rebase', 'merge'));
        UPDATE team_members m SET isolation = 'shared', retire_requested_at = COALESCE(m.retire_requested_at, clock_timestamp())
            WHERE m.isolation = 'worktree';
        DELETE FROM project_branches WHERE source_conversation_id IS NOT NULL;
        DROP INDEX IF EXISTS project_branches_source_idx;
        ALTER TABLE project_branches DROP CONSTRAINT project_branches_member_check, DROP CONSTRAINT project_branches_source_fk,
            DROP CONSTRAINT project_branches_branch_name_check, DROP CONSTRAINT project_branches_status_check,
            DROP COLUMN source_conversation_id, DROP COLUMN squashed_commit, DROP COLUMN unmerged, DROP COLUMN reminded_at,
            DROP COLUMN discarded_at;
        ALTER TABLE project_branches ADD CONSTRAINT project_branches_branch_name_check CHECK (branch_name ~ '^harness/[a-z0-9][a-z0-9-]{0,62}$'),
            ADD CONSTRAINT project_branches_status_check CHECK (status IN ('active', 'abandoned', 'merged'));
        """;

    [PostgreSqlFact]
    public async Task SchemaThirteenMigratesInPlaceAndTheDownSqlDropsIsolatedMembersCodingState()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema14-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema14-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        var (parent, member, parentRun, agent, project) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var commit = new string('a', 40);
        // A team as schema 14 holds it: a parked isolated member, its parent merging from it, and a reminder wake.
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Lead','Lead');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@parent,@owner,@agent,'Parent'),(@member,@owner,@agent,'[Subagent] Fix');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@parent_run,@owner,@parent,'running',clock_timestamp());
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,isolation)
                VALUES(gen_random_uuid(),@owner,@parent,@parent,@member,'fix-1','Fix','worktree');
            INSERT INTO projects(id,owner_user_id,name,default_branch,state,main_commit) VALUES(@project,@owner,'P','main','ready',@commit);
            INSERT INTO project_branches(conversation_id,project_id,owner_user_id,agent_id,branch_name,base_commit,worktree_state)
                VALUES(@parent,@project,@owner,@agent,'harness/parent-12345678',@commit,'present');
            INSERT INTO project_branches(conversation_id,project_id,owner_user_id,agent_id,branch_name,base_commit,worktree_state,status,
                    source_conversation_id,squashed_commit,unmerged,reminded_at)
                VALUES(@member,@project,@owner,@agent,'harness/sub/parent-12345678/fix-1',@commit,'removed','parked',@parent,@commit,
                    '{"commits":1,"files":1,"insertions":2,"deletions":0}',clock_timestamp());
            INSERT INTO coding_conversations(conversation_id,owner_user_id,project_id,sync_operation,sync_started_at,sync_source_conversation_id)
                VALUES(@parent,@owner,@project,'squash',clock_timestamp(),@member),(@member,@owner,@project,NULL,NULL,NULL);
            INSERT INTO team_notices(id,owner_user_id,conversation_id,authority_run_id,wake) VALUES(@notice,@owner,@parent,@parent_run,TRUE);
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,execution_scope_id)
                SELECT gen_random_uuid(),@owner,@parent,'team_notice',@notice,'[Harness worktree reminder] fix-1',clock_timestamp(),execution_scope_id
                FROM runs WHERE id=@parent_run;
            """, ("owner", owner), ("agent", agent), ("parent", parent), ("member", member), ("parent_run", parentRun), ("project", project),
            ("commit", commit), ("notice", Guid.NewGuid()));

        await ExecuteAsync(cs, RestoreSchemaThirteenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relname = 'team_notices'"));
        Assert.Equal(0L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace AND prosrc LIKE '%team_notice%'"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM project_branches WHERE conversation_id=@m", ("m", member)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM coding_conversations WHERE conversation_id=@m", ("m", member)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id=@m", ("m", member))); // Transcript kept.
        Assert.True(await ScalarAsync<bool>(cs, "SELECT retire_requested_at IS NOT NULL AND isolation='shared' FROM team_members WHERE conversation_id=@m",
            ("m", member)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT sync_operation IS NULL FROM coding_conversations WHERE conversation_id=@p", ("p", parent)));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE project_branches SET branch_name='harness/sub/x/fix-1' WHERE conversation_id=@p", ("p", parent)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 13 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT relrowsecurity FROM pg_class WHERE oid='team_notices'::regclass"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
