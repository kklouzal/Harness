namespace Harness.Server.Tests;

// Takes an agent's heartbeat (schema 63) out of the catalog again. Schema 63 has a part from each of several features: this one
// also runs after another part's rollback has already set the version to 62.
public static class HeartbeatSchemaRollback
{
    internal const string RestoreSchemaSixtyTwoSql = """
        DO $restore62$ DECLARE current_ddl text; restored_ddl text; BEGIN
            IF (SELECT version FROM harness_schema_version) NOT IN (62, 63) THEN RETURN; END IF;

            current_ddl := replace(pg_get_functiondef('harness_enqueue_run_notification()'::regprocedure), E'\r\n', E'\n');
            restored_ddl := regexp_replace(current_ddl, E'\n *?-- An agent''s heartbeat stays quiet.*?END IF;', '');
            IF restored_ddl LIKE '%heartbeat%' THEN RAISE EXCEPTION 'The heartbeat clause of the notification trigger changed'; END IF;
            EXECUTE restored_ddl;

            -- The check and the unique index go with the column.
            ALTER TABLE cron_jobs DROP COLUMN IF EXISTS kind, DROP COLUMN IF EXISTS active_from, DROP COLUMN IF EXISTS active_until,
                DROP COLUMN IF EXISTS active_days, DROP COLUMN IF EXISTS held_until, DROP COLUMN IF EXISTS pause_reason;
            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
