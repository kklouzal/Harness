using Npgsql;

/// <summary>
/// Row-level security for private tables, the backstop behind explicit owner predicates (spec 8.1). The
/// serving role owns no table and has no BYPASSRLS, so these policies bind it; the migration role owns
/// the tables and is not bound. A table with an owner column compares it to the transaction-local owner.
/// A table without one follows its parent: the policy's subquery is itself subject to the parent's policy.
/// </summary>
internal static class RowLevelSecurity
{
    internal const string RuntimeRoleSetting = "Database:RuntimeRole";

    internal static readonly string[] OwnerColumnTables =
    [
        "agent_memories", "agent_memory_embedding_chunks", "agent_memory_recall_suppressions", "agent_memory_wiki_pages",
        "agent_memory_wiki_state", "agents", "channel_allowed_users", "channel_binding_subconversations", "channel_bindings",
        "channel_conversation_rotations", "channel_native_child_facts", "channel_outbox", "channel_voice_activity",
        "channel_voice_outbox", "channel_voice_supersedes", "coding_conversations", "coding_diagnostics", "coding_terminals",
        "companion_device_calls", "companion_device_outputs", "companion_devices", "companion_enrollments", "companion_issuances",
        "companion_renewal_challenges", "context_injections", "conversation_compactions", "conversation_goal_ledger_updates",
        "conversation_maintenance_failures", "conversation_node_state", "conversation_rewinds", "conversation_wakes",
        "conversations", "cron_job_runs", "cron_jobs", "exec_jobs", "execution_scopes", "mcp_conversation_servers",
        "mcp_conversation_tools", "mcp_elicitations", "memory_consolidation_embedding_chunks", "memory_consolidation_page_state",
        "memory_dream_pages", "memory_dream_receipts", "memory_index_retirements", "memory_maintenance_runs",
        "memory_write_candidates", "message_attachments", "messages", "pending_user_questions", "project_branches",
        "project_pull_requests", "project_upstreams", "projects", "reasoning_messages", "run_steering_requests", "runs",
        "side_question_calls", "skill_revision_tombstones", "skill_source_tombstones", "skills", "subagent_tasks",
        "tool_executions", "user_notification_events", "user_skill_settings", "web_push_deliveries", "web_push_subscriptions",
        "managed_attachment_retirements", "channel_inbound_events", "channel_message_mutations",
        "native_provider_metadata",
    ];

    // Table, its foreign key column, parent table, parent key column.
    internal static readonly (string Table, string Column, string Parent, string ParentColumn)[] ParentTables =
    [
        ("channel_delivery_attempts", "outbox_id", "channel_outbox", "id"),
        ("coding_checkpoints", "conversation_id", "project_branches", "conversation_id"),
        ("coding_rewinds", "conversation_id", "project_branches", "conversation_id"),
        ("project_diagnostic_analyses", "conversation_id", "project_branches", "conversation_id"),
        ("project_diagnostic_checks", "conversation_id", "project_branches", "conversation_id"),
        ("project_diagnostic_items", "conversation_id", "project_branches", "conversation_id"),
        ("coding_frames", "scope_id", "execution_scopes", "id"),
        ("goal_guidance_contexts", "scope_id", "execution_scopes", "id"),
        ("goal_ledgers", "scope_id", "execution_scopes", "id"),
        ("goal_nodes", "scope_id", "execution_scopes", "id"),
        ("goal_history", "scope_id", "execution_scopes", "id"),
        ("node_frames", "scope_id", "execution_scopes", "id"),
        ("project_diagnostic_frames", "scope_id", "execution_scopes", "id"),
        ("project_instruction_deliveries", "scope_id", "execution_scopes", "id"),
        ("project_instruction_frames", "scope_id", "execution_scopes", "id"),
        ("runtime_status_frames", "scope_id", "execution_scopes", "id"),
        ("skill_context_deliveries", "scope_id", "execution_scopes", "id"),
        ("skill_learning_jobs", "scope_id", "execution_scopes", "id"),
        ("skill_learning_scopes", "scope_id", "execution_scopes", "id"),
        ("coding_maintenance", "project_id", "projects", "id"),
        ("coding_turn_settlements", "run_id", "runs", "id"),
        ("conversation_compaction_payload_floors", "payload_compaction_id", "conversation_compactions", "id"),
        ("conversation_input_appends", "message_id", "messages", "id"),
        ("memory_index_jobs", "source_message_id", "messages", "id"),
        ("memory_dream_page_messages", "page_id", "memory_dream_pages", "id"),
        ("skill_learning_calls", "job_id", "skill_learning_jobs", "id"),
        ("skill_revision_sources", "skill_id", "skills", "id"),
        ("skill_revisions", "skill_id", "skills", "id"),
        ("skill_use_receipts", "skill_id", "skills", "id"),
        ("tool_media_previews", "tool_execution_id", "tool_executions", "id"),
    ];

    // Visible to every owner when instance-scoped (NULL owner), else only to their owner.
    internal static readonly string[] MixedScopeTables = ["providers", "provider_defaults", "deny_rules", "deny_rule_seeds"];

    // No private content: instance configuration, routing metadata and authentication data.
    internal static readonly string[] UnprotectedTables =
    [
        "users", "user_credentials", "user_sessions", "account_invitations", "password_reset_consumptions",
        "account_email_verifications", "account_audit_events", "account_lifecycle_settlements", "data_protection_keys", "account_mail_settings", "harness_instance",
        "account_remote_roots",
        "harness_schema_version", "harness_schema_migrations", "runtime_settings", "channel_account_runtime", "channel_accounts",
        "channel_native_scope_permissions", "command_templates", "companion_instances", "language_pack_installations",
        "mcp_credentials", "mcp_oauth_flows", "mcp_server_prompts", "mcp_server_tools", "mcp_servers", "mcp_tool_definitions",
        "provider_registry_imports", "provider_maintenance_requests", "provider_retirements", "channel_projection_checkpoints", "user_execution_runtimes", "web_push_endpoint_claims",
        // Reached before an owner is known (spec 10.2): opaque native addresses and IDs, no private content.
        "channel_routes", "channel_route_tombstones", "channel_event_receipts", "channel_topology_events",
        "channel_connection_maintenance",
    ];

    // Only touches a table whose state differs: ALTER and DROP POLICY take exclusive locks, so a repeated
    // migration must not block work when nothing changed.
    private static string Policy(string table, string predicate) => $$"""
        DO $policy$ BEGIN
            IF NOT (SELECT relrowsecurity FROM pg_class WHERE oid = '{{table}}'::regclass) THEN
                ALTER TABLE {{table}} ENABLE ROW LEVEL SECURITY;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_policy WHERE polrelid = '{{table}}'::regclass AND polname = 'harness_owner') THEN
                CREATE POLICY harness_owner ON {{table}} USING ({{predicate}}) WITH CHECK ({{predicate}});
            END IF;
        END $policy$;

        """;

    internal static string PoliciesSql()
    {
        var sql = new System.Text.StringBuilder("""
            CREATE OR REPLACE FUNCTION harness_current_owner() RETURNS uuid
                LANGUAGE sql STABLE SET search_path = public, pg_temp
                AS $$ SELECT NULLIF(current_setting('harness.owner_user_id', TRUE), '')::uuid $$;

            """);
        foreach (var table in OwnerColumnTables)
            sql.Append(Policy(table, "owner_user_id = harness_current_owner()"));
        foreach (var (table, column, parent, parentColumn) in ParentTables)
            sql.Append(Policy(table, $"EXISTS (SELECT 1 FROM {parent} harness_parent WHERE harness_parent.{parentColumn} = {table}.{column})"));
        foreach (var table in MixedScopeTables)
            sql.Append(Policy(table, "owner_user_id IS NULL OR owner_user_id = harness_current_owner()"));
        return sql.ToString();
    }

    /// <summary>The serving role: table rights without ownership, TRUNCATE, or any DDL.</summary>
    internal static string GrantsSql(string role)
    {
        var quoted = new NpgsqlCommandBuilder().QuoteIdentifier(role);
        return $"""
            DO $grants$ BEGIN
                EXECUTE format('GRANT USAGE ON SCHEMA %I TO {quoted}', current_schema());
                EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA %I TO {quoted}', current_schema());
                EXECUTE format('GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA %I TO {quoted}', current_schema());
                EXECUTE format('GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA %I TO {quoted}', current_schema());
            END $grants$;
            REVOKE INSERT, UPDATE, DELETE ON harness_schema_version, provider_registry_imports FROM {quoted};
            REVOKE INSERT, UPDATE, DELETE ON channel_routes, channel_route_tombstones FROM {quoted};
            REVOKE UPDATE ON channel_event_receipts FROM {quoted};
            """;
    }

    internal static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IConfiguration configuration, CancellationToken cancellationToken)
    {
        await using (var policies = new NpgsqlCommand(PoliciesSql(), connection, transaction))
            await policies.ExecuteNonQueryAsync(cancellationToken);
        var role = configuration[RuntimeRoleSetting] ?? OwnerDb.TestAssumedRole;
        if (string.IsNullOrWhiteSpace(role)) return;
        await using var grants = new NpgsqlCommand(GrantsSql(role), connection, transaction);
        await grants.ExecuteNonQueryAsync(cancellationToken);
    }
}
