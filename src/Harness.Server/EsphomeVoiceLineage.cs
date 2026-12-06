internal static class EsphomeVoiceLineage
{
    // Wake producers already record the authority for each kind. Resolve its originating voice run
    // while polling or delivering, including wakes created before this schema was installed.
    internal const string WakeOriginSql = "harness_esphome_wake_origin(wake.kind, wake.source_id, wake.owner_user_id)";

    internal static string RunCurrentSql(string run) =>
        $"harness_esphome_voice_current({run}.owner_user_id, {run}.esphome_voice_device_id, {run}.esphome_voice_revision)";

    internal static readonly string SchemaSql = """
        CREATE INDEX IF NOT EXISTS runs_esphome_voice_unsettled_idx ON runs (owner_user_id, created_at, id)
            WHERE esphome_voice_device_id IS NOT NULL AND status IN ('queued','running');

        CREATE OR REPLACE FUNCTION harness_esphome_voice_current(p_owner uuid, p_device uuid, p_revision uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $fn$
            SELECT p_device IS NULL OR EXISTS (
                SELECT 1 FROM esphome_voice_devices voice
                WHERE voice.id=p_device AND voice.owner_user_id=p_owner
                  AND voice.revision=p_revision AND voice.enabled)
        $fn$;

        CREATE OR REPLACE FUNCTION harness_esphome_run_origin(p_run uuid, p_owner uuid)
            RETURNS uuid LANGUAGE sql STABLE STRICT AS $fn$
            WITH RECURSIVE chain(run_id, depth) AS (
                SELECT p_run, 0
                WHERE EXISTS (SELECT 1 FROM runs origin
                    WHERE origin.owner_user_id=p_owner AND origin.esphome_voice_device_id IS NOT NULL)
                UNION ALL
                SELECT task.parent_run_id, chain.depth+1 FROM chain
                JOIN subagent_tasks task ON task.id=chain.run_id AND task.owner_user_id=p_owner
                WHERE chain.depth < 8)
            SELECT origin.id FROM chain JOIN runs origin ON origin.id=chain.run_id
            WHERE origin.owner_user_id=p_owner AND origin.esphome_voice_device_id IS NOT NULL
            ORDER BY chain.depth LIMIT 1
        $fn$;

        CREATE OR REPLACE FUNCTION harness_esphome_wake_origin(p_kind text, p_source uuid, p_owner uuid)
            RETURNS uuid LANGUAGE sql STABLE AS $fn$
            SELECT harness_esphome_run_origin(CASE p_kind
                    WHEN 'timer' THEN (SELECT run_id FROM tool_executions WHERE id=p_source)
                    WHEN 'exec_job' THEN (SELECT originating_run_id FROM exec_jobs WHERE id=p_source)
                    WHEN 'runtime' THEN p_source
                    WHEN 'subagent' THEN (SELECT parent_run_id FROM subagent_tasks WHERE id=p_source)
                    WHEN 'team_wait' THEN (SELECT run_id FROM tool_executions WHERE id=p_source)
                    WHEN 'team_notice' THEN (SELECT authority_run_id FROM team_notices WHERE id=p_source)
                    WHEN 'agent_message' THEN (SELECT authority_run_id FROM team_message_deliveries WHERE id=p_source)
                END, p_owner)
        $fn$;
        """ + SubagentSchema.ActivationAuthoritySql(voiceDevices: true);
}
