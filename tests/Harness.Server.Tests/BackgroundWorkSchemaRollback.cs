namespace Harness.Server.Tests;

// Restores the schema-69 catalog from schema 72: what came after (71 and 72), and schema 70, which only added indexes and functions (and gave back unused space).
public static class BackgroundWorkSchemaRollback
{
    internal const string Sql = BranchedCheckpointsSchemaRollback.Sql + """
        DO $restore69$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 70 THEN RETURN; END IF;
            DROP INDEX channel_inbound_events_reaction_cleanup_idx, channel_inbound_events_voice_admitted_idx,
                cron_job_runs_undecided_idx, memory_write_candidates_failed_idx;
            DROP FUNCTION harness_background_work(), harness_owners_with_remote_projects(), harness_owners_with_due_upstream_work(),
                harness_owners_with_undecided_cron_runs(), harness_owners_with_cron_jobs();
            UPDATE harness_schema_version SET version=69;
        END $restore69$;

        """;
}
