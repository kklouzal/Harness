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
        "agent_memories", "agent_memory_embedding_chunks", "agent_memory_recall_suppressions", "agent_memory_wiki_page_history", "agent_memory_wiki_pages",
        "agent_memory_wiki_state", "agents", "channel_allowed_users", "channel_binding_subconversations", "channel_bindings",
        "channel_conversation_rotations", "channel_native_child_facts", "channel_outbox", "channel_voice_activity",
        "channel_voice_outbox", "channel_voice_supersedes", "coding_conversations", "coding_diagnostics", "coding_terminals",
        "companion_device_calls", "companion_device_outputs", "companion_devices", "companion_enrollments", "companion_issuances",
        "companion_renewal_challenges", "context_injections", "conversation_compactions", "conversation_goal_ledger_updates",
        "conversation_maintenance_failures", "conversation_node_state", "conversation_rewinds", "conversation_wakes",
        "conversations", "cron_job_runs", "cron_jobs", "device_action_confirmations", "device_approved_folders", "esphome_voice_devices", "exec_jobs", "execution_scopes", "mcp_account_credentials", "mcp_conversation_servers",
        "mcp_conversation_tools", "mcp_elicitations", "memory_consolidation_embedding_chunks", "memory_consolidation_page_state",
        "memory_dream_attempts", "memory_dream_pages", "memory_dream_receipts", "memory_index_retirements", "memory_maintenance_runs",
        "memory_write_candidates", "message_attachments", "message_skill_attachments", "messages", "pending_user_questions", "project_branches",
        "project_pull_requests", "project_upstreams", "projects", "reasoning_messages", "run_steering_requests", "runs",
        "side_question_calls", "skill_revision_tombstones", "skill_source_tombstones", "skills", "subagent_tasks",
        "tool_executions", "user_notification_events", "user_skill_settings", "web_push_deliveries", "web_push_subscriptions",
        "managed_attachment_retirements", "channel_inbound_events", "channel_message_mutations",
        "native_provider_metadata", "memory_index_jobs", "ssh_keys", "ssh_hosts",
        "memory_wiki_passages", "memory_wiki_passage_jobs", "active_memory_notes", "active_memory_thresholds",
        "active_memory_calibrations", "team_members", "team_messages", "team_message_deliveries",
        "team_waits", "team_board_reads", "team_notices",
        "skill_signatures", "skill_aliases", "skill_uses", "skill_usage_reviews", "skill_observations",
        "skill_curator_state", "skill_curator_events", "channel_chatter_history", "channel_sidechat_scores", "task_ledger_revisions",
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
        ("ssh_frames", "scope_id", "execution_scopes", "id"),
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
        ("memory_dream_page_messages", "page_id", "memory_dream_pages", "id"),
        ("skill_learning_calls", "job_id", "skill_learning_jobs", "id"),
        ("skill_revision_sources", "skill_id", "skills", "id"),
        ("skill_revisions", "skill_id", "skills", "id"),
        ("skill_use_receipts", "skill_id", "skills", "id"),
        ("tool_media_previews", "tool_execution_id", "tool_executions", "id"),
    ];

    // Shared (NULL owner) rows are instance configuration: every owner reads them, and an owner transaction may lock
    // them, because locking needs the UPDATE policy's USING (a selection holds the provider it names FOR SHARE). Only
    // the instance context, a transaction with no owner, writes them, so an owner transaction, a User's or an
    // Administrator's alike, cannot (spec 8.2). An owner's own rows follow the owner predicate.
    internal static readonly string[] MixedScopeTables = ["providers", "provider_defaults", "deny_rules", "deny_rule_seeds"];

    // No private content: instance configuration, routing metadata and authentication data.
    internal static readonly string[] UnprotectedTables =
    [
        "users", "user_credentials", "user_sessions", "account_invitations", "password_reset_consumptions",
        "account_email_verifications", "account_audit_events", "account_lifecycle_settlements", "data_protection_keys", "account_mail_settings", "ebay_settings", "harness_instance",
        "account_remote_roots",
        "harness_schema_version", "harness_schema_migrations", "runtime_settings", "subagent_settings", "channel_account_runtime", "channel_accounts",
        "channel_native_scope_permissions", "command_templates", "companion_instances", "language_pack_installations",
        "mcp_credentials", "mcp_oauth_flows", "mcp_server_prompts", "mcp_server_tools", "mcp_servers", "mcp_tool_definitions",
        "provider_registry_imports", "provider_maintenance_requests", "provider_retirements", "provider_outages", "channel_projection_checkpoints", "user_execution_runtimes", "web_push_endpoint_claims",
        // Reached before an owner is known (spec 10.2): opaque native addresses and IDs, no private content.
        "channel_routes", "channel_route_tombstones", "channel_event_receipts", "channel_topology_events",
        "channel_connection_maintenance",
    ];

    /// <summary>One policy as created: its command (pg_policy.polcmd) and its expressions.</summary>
    internal sealed record PolicyDefinition(string Name, char Command, string? Using, string? Check)
    {
        internal string Clauses =>
            $"FOR {Command switch { '*' => "ALL", 'r' => "SELECT", 'a' => "INSERT", 'w' => "UPDATE", 'd' => "DELETE", _ => throw new ArgumentOutOfRangeException(nameof(Command)) }}"
            + (Using is null ? "" : $" USING ({Using})") + (Check is null ? "" : $" WITH CHECK ({Check})");
    }

    private const string OwnerPredicate = "owner_user_id = harness_current_owner()";
    private const string SharedOrOwnerPredicate = "owner_user_id IS NULL OR owner_user_id = harness_current_owner()";
    private const string ContextPredicate = "owner_user_id IS NOT DISTINCT FROM harness_current_owner()";

    /// <summary>Every protected table and the exact policies it carries: no more, no fewer.</summary>
    internal static IReadOnlyList<(string Table, PolicyDefinition[] Policies)> ProtectedTables() =>
    [
        .. OwnerColumnTables.Select(table => (table, Owned(OwnerPredicate))),
        .. ParentTables.Select(entry => (entry.Table, Owned(
            $"EXISTS (SELECT 1 FROM {entry.Parent} harness_parent WHERE harness_parent.{entry.ParentColumn} = {entry.Table}.{entry.Column})"))),
        .. MixedScopeTables.Select(table => (table, new PolicyDefinition[]
        {
            new("harness_read", 'r', SharedOrOwnerPredicate, null),
            new("harness_insert", 'a', null, ContextPredicate),
            new("harness_update", 'w', SharedOrOwnerPredicate, ContextPredicate),
            new("harness_delete", 'd', ContextPredicate, null),
        })),
        .. FeedbackTables,
        .. UsageTables,
    ];

    // An active Administrator's own transaction: the role and state are read from the account row (users carries no row
    // security), so the database, not only the route gate, decides who reads everyone's feedback.
    private const string AdministratorPredicate =
        "EXISTS (SELECT 1 FROM users harness_administrator WHERE harness_administrator.id = harness_current_owner() "
        + "AND harness_administrator.role = 'Administrator' AND harness_administrator.state = 'active')";

    /// <summary>
    /// Feedback (docs/design/feedback.md): a submitter creates and reads their own; an active Administrator reads all and
    /// changes its review state and note. No owner transaction deletes any: the submitter's account deletion cascades.
    /// Screenshots are read through their feedback's visibility and added only to the caller's own feedback.
    /// </summary>
    internal static readonly (string Table, PolicyDefinition[] Policies)[] FeedbackTables =
    [
        ("feedback", [
            new("harness_read", 'r', $"{OwnerPredicate} OR {AdministratorPredicate}", null),
            new("harness_insert", 'a', null, OwnerPredicate),
            new("harness_update", 'w', AdministratorPredicate, AdministratorPredicate),
        ]),
        ("feedback_screenshots", [
            new("harness_read", 'r', "EXISTS (SELECT 1 FROM feedback harness_parent WHERE harness_parent.id = feedback_screenshots.feedback_id)", null),
            new("harness_insert", 'a', null,
                "EXISTS (SELECT 1 FROM feedback harness_parent WHERE harness_parent.id = feedback_screenshots.feedback_id "
                + "AND harness_parent.owner_user_id = harness_current_owner())"),
        ]),
        // Curation (docs/design/feedback.md section 7): the review threads, jobs, topics and embeddings are an active
        // Administrator's alone, for every command. The submitter never reads them; the worker acts as an Administrator.
        .. new[] { "feedback_review_messages", "feedback_curation_jobs", "feedback_topics", "feedback_topic_versions", "feedback_topic_members", "feedback_embeddings" }
            .Select(table => (table, new PolicyDefinition[] { new("harness_administrator", '*', AdministratorPredicate, AdministratorPredicate) })),
    ];

    /// <summary>
    /// Usage statistics (docs/usage.md): an owner writes and reads their own calls and summaries; an active Administrator
    /// also reads everyone's, which carry counts, timings and provider names, never content.
    /// </summary>
    internal static readonly (string Table, PolicyDefinition[] Policies)[] UsageTables =
    [
        .. new[] { "provider_calls", "provider_usage_hourly" }.Select(table => (table, new PolicyDefinition[]
        {
            new("harness_owner", '*', OwnerPredicate, OwnerPredicate),
            new("harness_administrator_read", 'r', AdministratorPredicate, null),
        })),
    ];

    private static PolicyDefinition[] Owned(string predicate) => [new("harness_owner", '*', predicate, predicate)];

    // The marker binds the intended clauses to the stored expression trees. ALTER POLICY preserves comments, so checking
    // only the intended clauses would miss a catalog change. The expression fingerprint is local to this catalog and lets
    // later migrations skip the exclusive policy locks when nothing changed.
    private static string Reconcile(string table, PolicyDefinition[] policies)
    {
        const string fingerprint = "md5(json_build_array(polqual::text, polwithcheck::text)::text)";
        var sql = new System.Text.StringBuilder($$"""
            DO $policy$ DECLARE stale name; stored_fingerprint text; BEGIN
                IF NOT (SELECT relrowsecurity FROM pg_class WHERE oid = '{{table}}'::regclass) THEN
                    ALTER TABLE {{table}} ENABLE ROW LEVEL SECURITY;
                END IF;
                FOR stale IN SELECT polname FROM pg_policy WHERE polrelid = '{{table}}'::regclass
                    AND polname <> ALL (ARRAY[{{string.Join(", ", policies.Select(policy => $"'{policy.Name}'"))}}]::name[]) LOOP
                    EXECUTE format('DROP POLICY %I ON {{table}}', stale);
                END LOOP;

            """);
        foreach (var policy in policies)
            sql.Append($$"""
                    IF NOT EXISTS (SELECT 1 FROM pg_policy WHERE polrelid = '{{table}}'::regclass AND polname = '{{policy.Name}}'
                        AND polcmd = '{{policy.Command}}' AND polpermissive AND polroles = '{0}'::oid[]
                        AND obj_description(oid, 'pg_policy') = ($clauses${{policy.Clauses}}$clauses$ || ':' || {{fingerprint}})) THEN
                        DROP POLICY IF EXISTS {{policy.Name}} ON {{table}};
                        CREATE POLICY {{policy.Name}} ON {{table}} {{policy.Clauses}};
                        SELECT {{fingerprint}} INTO STRICT stored_fingerprint FROM pg_policy
                        WHERE polrelid = '{{table}}'::regclass AND polname = '{{policy.Name}}';
                        EXECUTE format('COMMENT ON POLICY %I ON %I IS %L', '{{policy.Name}}', '{{table}}',
                            $clauses${{policy.Clauses}}$clauses$ || ':' || stored_fingerprint);
                    END IF;

                """);
        sql.Append("""
            END $policy$;

            """);
        return sql.ToString();
    }

    // A table that row-level security no longer protects keeps none of it: a policy that went with a dropped column
    // (DROP COLUMN ... CASCADE) would otherwise leave security enabled and every row hidden from the serving role.
    private static string Unprotect(string table) => $$"""
        DO $policy$ DECLARE stale name; BEGIN
            IF to_regclass('{{table}}') IS NULL THEN RETURN; END IF;
            FOR stale IN SELECT polname FROM pg_policy WHERE polrelid = '{{table}}'::regclass LOOP
                EXECUTE format('DROP POLICY %I ON {{table}}', stale);
            END LOOP;
            IF (SELECT relrowsecurity FROM pg_class WHERE oid = '{{table}}'::regclass) THEN
                ALTER TABLE {{table}} DISABLE ROW LEVEL SECURITY;
            END IF;
        END $policy$;

        """;

    internal static string PoliciesSql()
    {
        // Inlined into every policy: no SET clause, which would stop inlining, and PARALLEL SAFE, which a protected
        // table's plans need to run in parallel. It uses built-ins only, schema-qualified, and is not SECURITY DEFINER.
        var sql = new System.Text.StringBuilder("""
            CREATE OR REPLACE FUNCTION harness_current_owner() RETURNS uuid
                LANGUAGE sql STABLE PARALLEL SAFE
                AS $$ SELECT NULLIF(pg_catalog.current_setting('harness.owner_user_id', TRUE), '')::pg_catalog.uuid $$;

            -- An owner transaction may lock a shared row (harness_update's USING), and the policy's WITH CHECK refuses
            -- any new row that stays shared. What it cannot see is the old row, so this refuses an owner taking one.
            CREATE OR REPLACE FUNCTION harness_refuse_shared_row_claim() RETURNS trigger
                LANGUAGE plpgsql AS $function$
            BEGIN
                IF harness_current_owner() IS NOT NULL THEN
                    RAISE EXCEPTION 'Shared configuration is changed only outside an owner''s transaction.'
                        USING ERRCODE = 'insufficient_privilege';
                END IF;
                RETURN NEW;
            END $function$;

            """);
        foreach (var table in MixedScopeTables)
            sql.Append($$"""
                DO $claim$ BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = '{{table}}'::regclass AND tgname = 'harness_refuse_shared_row_claim') THEN
                        CREATE TRIGGER harness_refuse_shared_row_claim BEFORE UPDATE OF owner_user_id ON {{table}}
                            FOR EACH ROW WHEN (OLD.owner_user_id IS NULL AND NEW.owner_user_id IS NOT NULL)
                            EXECUTE FUNCTION harness_refuse_shared_row_claim();
                    END IF;
                END $claim$;

                """);
        foreach (var (table, policies) in ProtectedTables())
            sql.Append(Reconcile(table, policies));
        foreach (var table in UnprotectedTables)
            sql.Append(Unprotect(table));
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
            REVOKE INSERT, UPDATE, DELETE ON harness_schema_version, harness_schema_migrations, provider_registry_imports FROM {quoted};
            -- The instance record: the serving process adopts a trust bundle's instance UUID and locks the row as the
            -- shared-registry mutex (FOR UPDATE needs UPDATE on one column). The rollback fences are the operator's.
            REVOKE INSERT, UPDATE, DELETE ON harness_instance FROM {quoted};
            GRANT UPDATE (instance_id) ON harness_instance TO {quoted};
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
