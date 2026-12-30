namespace Harness.Server.Tests;

// The undo statements of one part of schema 63 for SchemaSixtyTwoRestore (an agent's heartbeat).
public static class HeartbeatSchemaRollback
{
    internal const string Steps = """

            DECLARE current_ddl text; restored_ddl text; BEGIN
                current_ddl := replace(pg_get_functiondef('harness_enqueue_run_notification()'::regprocedure), E'\r\n', E'\n');
                restored_ddl := regexp_replace(current_ddl, E'\n *?-- An agent''s heartbeat stays quiet.*?END IF;', '');
                IF restored_ddl LIKE '%heartbeat%' THEN RAISE EXCEPTION 'The heartbeat clause of the notification trigger changed'; END IF;
                EXECUTE restored_ddl;
            END;
            -- The check and the unique index go with the column.
            ALTER TABLE cron_jobs DROP COLUMN kind, DROP COLUMN active_from, DROP COLUMN active_until,
                DROP COLUMN active_days, DROP COLUMN held_until, DROP COLUMN pause_reason;
        """;
}
