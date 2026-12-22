// Migration-only definitions for upgrading a database that held the goal ledger (schemas 4 to 58).
internal static class LegacyGoalLedgerSchema
{
    // Every statement tolerates an absent object. Triggers go first: they write the tables. The evidence order that
    // skill learning reads (goal_ledger_changed_at, goal_evidence_fence and what stamps them) is not the ledger's and stays.
    // It runs before ProviderScopeMigration, which restores two things it takes away: the provider_defaults validation
    // trigger, whose earlier body reads the dropped column, and the private-chat check, which the column's removal drops.
    internal const string RemoveSql = """
        DROP TRIGGER IF EXISTS harness_goal_message_dirty ON messages;
        DROP TRIGGER IF EXISTS harness_goal_tool_dirty ON tool_executions;
        DROP TRIGGER IF EXISTS harness_goal_guidance_epoch ON execution_scopes;
        DROP TRIGGER IF EXISTS harness_goal_conversation_retry ON conversations;
        DROP TRIGGER IF EXISTS harness_goal_runtime_retry ON runtime_settings;
        DROP TRIGGER IF EXISTS harness_goal_provider_retry ON providers;
        DROP TRIGGER IF EXISTS harness_goal_default_retry ON provider_defaults;
        DROP TRIGGER IF EXISTS provider_defaults_validate ON provider_defaults;

        DROP FUNCTION IF EXISTS harness_mark_goal_evidence_dirty();
        DROP FUNCTION IF EXISTS harness_invalidate_goal_guidance();
        DROP FUNCTION IF EXISTS harness_retry_goal_configuration();
        DROP FUNCTION IF EXISTS harness_retry_goal_conversation_configuration();
        DROP FUNCTION IF EXISTS harness_retry_goal_runtime_configuration();
        DROP FUNCTION IF EXISTS harness_retry_goal_configuration_for_owner(uuid, uuid);
        DROP FUNCTION IF EXISTS harness_request_provider_maintenance(uuid);
        DROP FUNCTION IF EXISTS harness_owners_with_goal_evidence();

        DROP TABLE IF EXISTS goal_guidance_contexts, goal_history, goal_nodes, goal_ledgers,
            conversation_goal_ledger_updates, provider_maintenance_requests;
        DROP INDEX IF EXISTS messages_goal_ledger_observation_idx;
        DROP INDEX IF EXISTS tool_executions_goal_ledger_changed_observation_idx;

        ALTER TABLE runs DROP COLUMN IF EXISTS goal_ledger_error;
        ALTER TABLE conversations DROP COLUMN IF EXISTS goal_ledger_evidence_version;
        ALTER TABLE runtime_settings
            DROP COLUMN IF EXISTS goal_ledger_mode,
            DROP COLUMN IF EXISTS goal_ledger_enable_thinking,
            DROP COLUMN IF EXISTS goal_ledger_prompt_caching,
            DROP COLUMN IF EXISTS goal_ledger_max_tokens;
        ALTER TABLE provider_registry_imports DROP COLUMN IF EXISTS goal_ledger_imported;
        UPDATE provider_defaults SET unavailable_default_roles=array_remove(unavailable_default_roles, 'goal_ledger')
            WHERE 'goal_ledger'=ANY(unavailable_default_roles);
        ALTER TABLE provider_defaults DROP COLUMN IF EXISTS default_goal_ledger_provider_id;
        """;
}
