using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 18 (docs/execution.md#cron-and-isolated-occurrences): cron_jobs can be paused, follow a calendar schedule and
/// name the conversation or channel event they were created from; cron_job_runs record what became of each reply; a
/// channel_outbox row may name a cron run instead of a source event and then takes its binding's current lineage.
/// RestoreSchemaSeventeenSql is the release's down-SQL: channel messages of scheduled results are deleted (schema 17
/// cannot represent them), paused jobs run again and calendar jobs fall back to their stored interval from their next
/// run, delivery records and origins are dropped, and source_event_id is required again. Notices already shown in web
/// conversations stay as ordinary transcript messages. Run the schema-17 image's migration job afterwards, as for every
/// rollback.
/// </summary>
public sealed class SchemaVersionEighteenPostgreSqlTests
{
    // Schema 19's down-SQL runs first, so this is the whole way down from the current schema.
    internal const string RestoreSchemaSeventeenSql = SchemaVersionNineteenPostgreSqlTests.RestoreSchemaEighteenSql + """
        UPDATE harness_schema_version SET version = 17;
        DELETE FROM channel_outbox WHERE source_event_id IS NULL;
        CREATE OR REPLACE FUNCTION harness_copy_channel_lineage() RETURNS trigger LANGUAGE plpgsql AS $lineage$
        DECLARE source record;
        BEGIN
            SELECT binding_id, route_generation, connection_generation INTO source
            FROM channel_inbound_events WHERE id = NEW.source_event_id AND owner_user_id = NEW.owner_user_id;
            IF FOUND THEN
                NEW.binding_id := COALESCE(source.binding_id, NEW.binding_id);
                NEW.route_generation := source.route_generation;
                NEW.connection_generation := source.connection_generation;
            END IF;
            RETURN NEW;
        END
        $lineage$;
        CREATE OR REPLACE FUNCTION harness_memory_lookups_blocked(p_owner uuid, p_conversation uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_bindings b
                 WHERE b.conversation_id=p_conversation AND b.owner_user_id=p_owner),
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_binding_subconversations sc
                 INNER JOIN channel_bindings b ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                 WHERE sc.conversation_id=p_conversation AND sc.owner_user_id=p_owner),
                FALSE)
        $body$;
        CREATE OR REPLACE FUNCTION harness_run_disabled_tools(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE plpgsql STABLE AS $body$
        DECLARE
            result text[];
        BEGIN
            SELECT parent.disabled_tools INTO result
            FROM subagent_tasks task JOIN runs parent ON parent.id = task.parent_run_id
            WHERE task.child_conversation_id = p_conversation AND task.owner_user_id = p_owner
            ORDER BY task.created_at DESC, task.id DESC LIMIT 1;
            IF FOUND THEN RETURN COALESCE(result, '{}'); END IF;
            SELECT b.disabled_tools INTO result FROM channel_bindings b
            WHERE b.conversation_id = p_conversation AND b.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            SELECT b.disabled_tools INTO result FROM channel_binding_subconversations sc
            JOIN channel_bindings b ON b.id = sc.binding_id AND b.owner_user_id = sc.owner_user_id
            WHERE sc.conversation_id = p_conversation AND sc.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            RETURN '{}';
        END $body$;
        -- Stored owner-discovery functions embed the one-shot retirement rule (CronJobStore.FinishedOneShotSql); its schema-18
        -- part names the columns dropped below, so it is cut out of them (the schema-17 image's migration job rewrites them).
        DO $restore_one_shot_rule$ DECLARE f record; BEGIN
            FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace
                AND p.prosrc LIKE '%undelivered.delivery IS NULL%' LOOP
                EXECUTE regexp_replace(pg_get_functiondef(f.oid),
                    '\s+-- Its results reach their origin first.*?message\.status IN \(''queued'',''sending''\)\)', '', 'g');
            END LOOP;
        END $restore_one_shot_rule$;
        DROP INDEX channel_outbox_source_cron_run_idx;
        ALTER TABLE channel_outbox DROP CONSTRAINT channel_outbox_source_check;
        ALTER TABLE channel_outbox DROP COLUMN source_cron_run_id;
        ALTER TABLE channel_outbox ALTER COLUMN source_event_id SET NOT NULL;
        ALTER TABLE cron_job_runs DROP CONSTRAINT cron_job_runs_delivery_check;
        ALTER TABLE cron_job_runs DROP COLUMN delivery, DROP COLUMN delivery_detail, DROP COLUMN delivered_at;
        DROP INDEX cron_jobs_origin_conversation_idx;
        DROP INDEX cron_jobs_origin_event_idx;
        ALTER TABLE cron_jobs DROP CONSTRAINT cron_jobs_calendar_check;
        ALTER TABLE cron_jobs DROP COLUMN paused_at, DROP COLUMN local_time, DROP COLUMN weekdays,
            DROP COLUMN origin_conversation_id, DROP COLUMN origin_event_id, DROP COLUMN deliver_to_origin;
        """;

    [PostgreSqlFact]
    public async Task SchemaSeventeenMigratesInPlaceAScheduledResultTakesItsBindingsLineageAndTheDownSqlRemovesIt()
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

        var (agent, account, binding, bound, jobConversation, job, run) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@bound,@owner,@agent,'Room'),(@job_conversation,@owner,@agent,'Scheduled job');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            UPDATE channel_accounts SET connection_generation=7 WHERE id=@account;
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode)
                VALUES(@binding,@owner,@account,@agent,@bound,'Room','group','server','room','text');
            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,
                    next_run_at,paused_at,local_time,weekdays,origin_conversation_id,deliver_to_origin)
                VALUES(@job,@owner,@agent,@job_conversation,'Check the build.',86400,3600,FALSE,FALSE,
                    clock_timestamp() + interval '1 day',clock_timestamp(),'09:00',31,@bound,TRUE);
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@run,@owner,@job_conversation,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for,delivery,delivery_detail,delivered_at)
                VALUES(@job,@run,@owner,@agent,@job_conversation,clock_timestamp(),'delivered','Posted to the channel that created this job.',clock_timestamp());
            INSERT INTO channel_outbox(id,owner_user_id,account_id,binding_id,source_cron_run_id,conversation_kind,native_scope_id,native_conversation_id,content)
                VALUES(gen_random_uuid(),@owner,@account,@binding,@run,'group','server','room','[Scheduled: Check the build.]' || chr(10) || 'Green.');
            """, ("owner", owner), ("agent", agent), ("account", account), ("binding", binding), ("bound", bound),
            ("job_conversation", jobConversation), ("job", job), ("run", run));
        // The row took its lineage from the binding's route and the account's connection, not from its writer.
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT o.connection_generation=7 AND o.route_generation=(SELECT generation FROM channel_routes WHERE binding_id=@binding)
            FROM channel_outbox o WHERE o.source_cron_run_id=@run
            """, ("binding", binding), ("run", run)));
        // Exactly one source, a calendar needs both of its fields, and a delivery is one of the three decisions.
        foreach (var refused in new[]
        {
            "INSERT INTO channel_outbox(id,owner_user_id,account_id,binding_id,conversation_kind,native_conversation_id,content) VALUES(gen_random_uuid(),@owner,@account,@binding,'group','room','x')",
            "UPDATE cron_jobs SET weekdays=NULL WHERE id=@job",
            "UPDATE cron_jobs SET weekdays=128 WHERE id=@job",
            "UPDATE cron_job_runs SET delivery='sent' WHERE run_id=@run",
            "UPDATE cron_job_runs SET delivered_at=NULL WHERE run_id=@run",
        })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused,
                ("owner", owner), ("account", account), ("binding", binding), ("job", job), ("run", run)))).SqlState);

        // Down: the scheduled result's channel message is gone, the columns are gone, a source event is required again.
        await ExecuteAsync(cs, RestoreSchemaSeventeenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_outbox"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM cron_jobs WHERE id=@job", ("job", job)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid IN ('cron_jobs'::regclass,'cron_job_runs'::regclass,'channel_outbox'::regclass)
              AND attname IN ('paused_at','local_time','weekdays','origin_conversation_id','origin_event_id','deliver_to_origin',
                  'delivery','delivery_detail','delivered_at','source_cron_run_id') AND NOT attisdropped
            """));
        // No stored function still names a dropped column.
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace " +
            "AND (prosrc LIKE '%deliver_to_origin%' OR prosrc LIKE '%source_cron_run_id%' OR prosrc LIKE '%undelivered.delivery%')"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT attnotnull FROM pg_attribute WHERE attrelid='channel_outbox'::regclass AND attname='source_event_id'"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refusedVersion = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 17 but this build requires {DatabaseInitializer.SchemaVersion}", refusedVersion.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the job is an unpaused interval job without an origin, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT paused_at IS NULL AND local_time IS NULL AND weekdays IS NULL AND origin_conversation_id IS NULL AND NOT deliver_to_origin FROM cron_jobs WHERE id=@job", ("job", job)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
