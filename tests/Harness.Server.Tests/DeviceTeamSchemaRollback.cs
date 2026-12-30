namespace Harness.Server.Tests;

// The undo statements of one part of schema 64 for SchemaSixtyThreeRestore (devices of subagents and projects). Schema 63
// knows neither a confirmation asked outside its run's conversation nor a project's node scopes: a project's runs had none.
public static class DeviceTeamSchemaRollback
{
    internal const string Steps = """

            DELETE FROM device_action_confirmations WHERE run_conversation_id <> conversation_id;
            DROP INDEX device_action_confirmations_conversation_idx;
            ALTER TABLE device_action_confirmations DROP CONSTRAINT device_action_confirmations_run_fkey,
                DROP CONSTRAINT device_action_confirmations_conversation_fkey, DROP COLUMN run_conversation_id,
                ADD FOREIGN KEY (run_id, owner_user_id, conversation_id) REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE;
            UPDATE runs SET default_node_id = NULL, node_scope = 'any_device' WHERE node_scope IN ('project', 'project_fixed');

        """;
}
