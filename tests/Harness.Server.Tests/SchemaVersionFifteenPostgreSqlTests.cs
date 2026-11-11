using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 15 (the subagents plan-conformance audit, review/subagents/plan-audit-fixes.md): a member's background job notifies
/// the member (it wakes it) instead of its parent, and harness_team_turn_start reads the newest turn with a limit. The
/// migration moves the job notices schema 14 had routed to a parent (undelivered, unreserved) back to a live member and
/// deletes a retired member's. RestoreSchemaFourteenSql is the release's down-SQL: the functions it changed get their
/// schema-14 text back (the wake predicates embedded in harness_owners_with_goal_evidence, harness_team_turn_start,
/// harness_owners_with_subagent_work), so the older down steps find the text they rewrite; notices stay with the member,
/// which schema 14's reconcile pass routes to its parent once the member's run has ended. Run the schema-14 image's
/// migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionFifteenPostgreSqlTests
{
    internal const string RestoreSchemaFourteenSql = SchemaVersionSixteenPostgreSqlTests.RestoreSchemaFifteenSql + """
        UPDATE harness_schema_version SET version = 14;
        DO $restore_member_job_notices$ DECLARE f record; definition text; BEGIN
            FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace
                AND (p.prosrc LIKE '%harness_activation_live(wake_origin.id)%' OR p.proname = 'harness_owners_with_subagent_work') LOOP
                definition := pg_get_functiondef(f.oid);
                definition := regexp_replace(definition,
                    'WHEN ''exec_job'' THEN \(SELECT job\.originating_run_id FROM exec_jobs job\s+WHERE job\.id=wake\.source_id AND job\.owner_user_id=wake\.owner_user_id\s+AND job\.conversation_id=wake\.conversation_id\)',
                    E'WHEN ''exec_job'' THEN (SELECT COALESCE(task.parent_run_id, job.originating_run_id)\n' ||
                    E'                    FROM exec_jobs job LEFT JOIN subagent_tasks task\n' ||
                    E'                        ON task.id=job.originating_run_id AND task.owner_user_id=job.owner_user_id\n' ||
                    E'                        AND task.parent_conversation_id=wake.conversation_id\n' ||
                    E'                        AND task.parent_execution_scope_id=wake.execution_scope_id\n' ||
                    E'                    WHERE job.id=wake.source_id AND job.owner_user_id=wake.owner_user_id\n' ||
                    E'                      AND (job.conversation_id=wake.conversation_id OR task.id IS NOT NULL))', 'g');
                definition := regexp_replace(definition,
                    '\s+-- A member''s job notice stands while[^\n]*\n[^\n]*\n\s*AND \(wake\.kind <> ''exec_job'' OR harness_activation_live\(wake_origin\.id\)\)\)', ')', 'g');
                definition := replace(definition, ',''team_notice'',''exec_job'')', ',''team_notice'')');
                definition := regexp_replace(definition,
                    '\n\s*AND \(wake\.kind <> ''exec_job'' OR \(slot_self\.retire_requested_at IS NULL AND slot_self\.retire_deferred_at IS NULL\)\)', '', 'g');
                definition := regexp_replace(definition, '\n\s*AND slot_member\.retired_at IS NULL', '', 'g');
                definition := replace(definition,
                    E'OR account.id IN (SELECT owner_user_id FROM team_members WHERE retired_at IS NULL)\n',
                    E'OR account.id IN (SELECT owner_user_id FROM team_members WHERE retired_at IS NULL)\n' ||
                    E'       OR account.id IN (SELECT wake.owner_user_id FROM conversation_wakes wake\n' ||
                    E'            WHERE wake.kind=''exec_job'' AND wake.delivered_at IS NULL AND wake.steering_run_id IS NULL\n' ||
                    E'              AND EXISTS (SELECT 1 FROM team_members task WHERE task.conversation_id=wake.conversation_id))\n');
                EXECUTE definition;
            END LOOP;
        END $restore_member_job_notices$;
        -- After the functions no longer read it: an inactivity retirement waiting for its jobs is forgotten (schema 14 retires
        -- the member at its next sweep once they have settled, from its inactivity alone).
        ALTER TABLE team_members DROP COLUMN retire_deferred_at;
        CREATE OR REPLACE FUNCTION harness_team_turn_start(p_team uuid) RETURNS timestamptz LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(max(turn.created_at), '-infinity'::timestamptz) FROM runs turn
            WHERE turn.conversation_id = p_team AND NOT EXISTS (SELECT 1 FROM conversation_wakes started
                WHERE started.delivered_run_id = turn.id AND started.delivery_kind = 'turn')
        $body$;
        """;

    [PostgreSqlFact]
    public async Task SchemaFourteenMigratesInPlaceMovesRoutedJobNoticesBackAndTheDownSqlRestoresItsFunctions()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema15-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema15-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        await ExecuteAsync(cs, RestoreSchemaFourteenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace " +
            "AND (prosrc LIKE '%harness_activation_live(wake_origin.id)%' OR prosrc LIKE '%slot_member.retired_at%' OR prosrc LIKE '%''team_notice'',''exec_job''%')"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT bool_and(prosrc LIKE '%COALESCE(task.parent_run_id, job.originating_run_id)%') FROM pg_proc " +
            "WHERE pronamespace = current_schema()::regnamespace AND prosrc LIKE '%slot_self%'"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid='team_members'::regclass " +
            "AND attname='retire_deferred_at' AND NOT attisdropped"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace " +
            "AND prosrc LIKE '%retire_deferred_at%'"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT prosrc LIKE '%max(turn.created_at)%' FROM pg_proc " +
            "WHERE pronamespace = current_schema()::regnamespace AND proname = 'harness_team_turn_start'"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT prosrc LIKE '%wake.kind=''exec_job''%' AND prosecdef FROM pg_proc " +
            "WHERE pronamespace = current_schema()::regnamespace AND proname = 'harness_owners_with_subagent_work'"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 14 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // As schema 14 left them: job notices of two members whose runs had ended, moved to the parent; one member retired.
        var (parent, live, retired, parentRun, agent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (liveRun, retiredRun, liveJob, retiredJob) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Lead','Lead');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@parent,@owner,@agent,'Parent'),
                (@live,@owner,@agent,'[Subagent] Live'),(@retired,@owner,@agent,'[Subagent] Retired');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@parent_run,@owner,@parent,'succeeded',clock_timestamp());
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,retired_at)
                VALUES(gen_random_uuid(),@owner,@parent,@parent,@live,'live-1','Live',NULL),
                    (gen_random_uuid(),@owner,@parent,@parent,@retired,'retired-2','Retired',clock_timestamp());
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                VALUES(@live_run,@owner,@live,'succeeded',clock_timestamp(),clock_timestamp()),
                    (@retired_run,@owner,@retired,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                    exit_code,requested_at,started_at,completed_at)
                VALUES(@live_job,@owner,@agent,@live,@live_run,1,1,'a','make','succeeded',0,clock_timestamp(),clock_timestamp(),clock_timestamp()),
                    (@retired_job,@owner,@agent,@retired,@retired_run,1,1,'b','make','succeeded',0,clock_timestamp(),clock_timestamp(),clock_timestamp());
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,status,exit_code,
                    started_at,completed_at,process_settled_at)
                VALUES(@live_job,@owner,@agent,@live,@live_run,@live_job,'make','succeeded',0,clock_timestamp(),clock_timestamp(),clock_timestamp()),
                    (@retired_job,@owner,@agent,@retired,@retired_run,@retired_job,'make','succeeded',0,clock_timestamp(),clock_timestamp(),
                        clock_timestamp());
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at)
                SELECT gen_random_uuid(),@owner,@parent,execution_scope_id,'exec_job',job,'[Harness background job completed]',clock_timestamp()
                FROM runs CROSS JOIN unnest(ARRAY[@live_job,@retired_job]::uuid[]) job WHERE runs.id=@parent_run;
            """, ("owner", owner), ("agent", agent), ("parent", parent), ("live", live), ("retired", retired), ("parent_run", parentRun),
            ("live_run", liveRun), ("retired_run", retiredRun), ("live_job", liveJob), ("retired_job", retiredJob));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT wake.conversation_id=@live AND wake.execution_scope_id=run.execution_scope_id
            FROM conversation_wakes wake JOIN runs run ON run.id=@live_run WHERE wake.source_id=@live_job
            """, ("live", live), ("live_run", liveRun), ("live_job", liveJob)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE source_id=@job", ("job", retiredJob)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
