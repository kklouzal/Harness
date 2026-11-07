using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 4 (review/whole-audit-20261106/schema-r2.md): a schema-3 database with data migrates in place, keeps its rows, and
/// ends with exactly the catalog a fresh schema-4 database has. Schema 3 is rebuilt here from a migrated schema by putting
/// back what schema 4 removed and taking away what it added; the review's catalog comparison against a database the
/// schema-3 release itself migrated checks that this delta is the whole difference.
/// </summary>
public sealed class SchemaVersionFourPostgreSqlTests
{
    // Everything schema 4 changed, as schema 3 had it. Column checks and index definitions are the schema-3 text.
    internal const string RestoreSchemaThreeSql = """
        UPDATE harness_schema_version SET version = 3;
        ALTER TABLE user_notification_events DROP COLUMN device_confirmation_id;
        DROP TABLE device_action_confirmations, device_approved_folders;
        ALTER TABLE companion_devices DROP COLUMN approved_folders_revision;
        ALTER TABLE coding_maintenance
            ADD COLUMN attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            ADD COLUMN last_started_at timestamptz;
        ALTER TABLE cron_jobs ADD COLUMN schedule_offset_seconds integer NOT NULL DEFAULT 0
            CHECK (schedule_offset_seconds BETWEEN 0 AND 86399);
        ALTER TABLE cron_jobs ALTER COLUMN schedule_offset_seconds DROP DEFAULT;
        ALTER TABLE memory_maintenance_runs ADD COLUMN cursor_path text
            CHECK (cursor_path IS NULL OR (cursor_path = btrim(cursor_path) AND char_length(cursor_path) BETWEEN 1 AND 500));
        ALTER TABLE conversation_goal_ledger_updates ADD COLUMN base_revision bigint NOT NULL DEFAULT 0;
        ALTER TABLE memory_write_candidates
            ADD CONSTRAINT memory_write_candidates_owner_user_id_fkey
                FOREIGN KEY (owner_user_id) REFERENCES users (id) ON DELETE CASCADE,
            ADD CONSTRAINT memory_write_candidates_agent_id_owner_user_id_fkey
                FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            ADD CONSTRAINT memory_write_candidates_id_owner_user_id_agent_id_key UNIQUE (id, owner_user_id, agent_id),
            ADD CONSTRAINT memory_write_candidates_check CHECK (updated_at >= created_at),
            ADD CONSTRAINT memory_write_candidates_check1 CHECK ((status = 'processing') = (locked_at IS NOT NULL)),
            ADD CONSTRAINT memory_write_candidates_check2 CHECK ((status = 'processing') = (lease_id IS NOT NULL));
        CREATE INDEX cron_jobs_due_idx ON cron_jobs (next_run_at, id);
        CREATE INDEX conversation_goal_ledger_updates_current_idx
            ON conversation_goal_ledger_updates (owner_user_id, conversation_id, status, isolated, revision DESC);
        CREATE INDEX agent_memory_wiki_pages_scope_revision_idx ON agent_memory_wiki_pages (owner_user_id, agent_id, revision, id);
        CREATE UNIQUE INDEX tool_executions_run_sequence_idx ON tool_executions (run_id, run_sequence);
        DROP INDEX memory_index_jobs_owner_due_idx, memory_index_jobs_owner_idx;
        CREATE INDEX memory_index_jobs_owner_available_idx
            ON memory_index_jobs (owner_user_id, available_at, created_at, source_message_id);
        DROP INDEX ix_skill_context_deliveries_anchor, ix_skill_context_deliveries_run, ix_skill_context_deliveries_needed_run;
        DROP INDEX managed_attachment_retirements_owner_due_idx, managed_attachment_retirements_owner_completed_idx;
        CREATE INDEX managed_attachment_retirements_due_idx
            ON managed_attachment_retirements (available_at, created_at, attachment_id)
            WHERE completed_at IS NULL AND automatic_attempts < 8 AND (last_error_code IS NULL
                OR last_error_code NOT IN ('copy_changed', 'copy_not_regular', 'active_attachment', 'capture_unconfirmed'));
        CREATE INDEX managed_attachment_retirements_completed_idx
            ON managed_attachment_retirements (completed_at, attachment_id) WHERE completed_at IS NOT NULL;
        DROP INDEX channel_message_mutations_owner_cleanup_idx;
        CREATE INDEX channel_message_mutations_cleanup_idx
            ON channel_message_mutations (created_at, id) WHERE status IN ('applied', 'ignored');
        DROP INDEX message_attachments_owner_staged_idx;
        CREATE INDEX message_attachments_staged_cleanup_idx ON message_attachments (created_at, id) WHERE message_id IS NULL;
        DROP FUNCTION harness_owners_with_queued_runs(), harness_owners_with_queued_exec_jobs(), harness_owners_with_pending_wakes();
        CREATE OR REPLACE FUNCTION harness_preserve_attachment_retirement_identity()
        RETURNS trigger LANGUAGE plpgsql AS $retirement$
        BEGIN
            IF ROW(NEW.attachment_id,NEW.owner_user_id,NEW.agent_id,NEW.conversation_id,NEW.workspace_relative_path,
                NEW.original_file_name,NEW.managed_area,NEW.byte_length,NEW.sha256,NEW.source_tool_execution_id,
                NEW.source_channel_event_id,NEW.native_source_attachment_id,NEW.channel_source_mutation_revision,NEW.reason,NEW.created_at)
                IS DISTINCT FROM ROW(OLD.attachment_id,OLD.owner_user_id,OLD.agent_id,OLD.conversation_id,OLD.workspace_relative_path,
                OLD.original_file_name,OLD.managed_area,OLD.byte_length,OLD.sha256,OLD.source_tool_execution_id,
                OLD.source_channel_event_id,OLD.native_source_attachment_id,OLD.channel_source_mutation_revision,OLD.reason,OLD.created_at)
                OR (OLD.capture_attempt_id IS NOT NULL AND ROW(NEW.capture_attempt_id,NEW.capture_started_at)
                    IS DISTINCT FROM ROW(OLD.capture_attempt_id,OLD.capture_started_at))
                OR (OLD.captured_at IS NOT NULL AND NEW.captured_at IS DISTINCT FROM OLD.captured_at)
                OR (OLD.completed_at IS NOT NULL AND NEW.completed_at IS DISTINCT FROM OLD.completed_at) THEN
                RAISE EXCEPTION 'attachment retirement identity/lifecycle receipt is immutable' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $retirement$;
        """;

    private const string ReleaseCaptureIntentSql =
        "UPDATE managed_attachment_retirements SET capture_attempt_id = NULL, capture_started_at = NULL WHERE attachment_id = @id";

    [PostgreSqlFact]
    public async Task SchemaThreeMigratesInPlaceKeepingItsRowsAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        var freshConfiguration = PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema4-fresh-{Guid.NewGuid():N}", "Fresh");
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema4-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(freshConfiguration, token);
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaThreeSql);

        Guid agent = Guid.NewGuid(), conversation = Guid.NewGuid(), run = Guid.NewGuid(), userMessage = Guid.NewGuid(),
            assistant = Guid.NewGuid(), tool = Guid.NewGuid(), project = Guid.NewGuid(), cron = Guid.NewGuid(),
            goal = Guid.NewGuid(), maintenance = Guid.NewGuid(), account = Guid.NewGuid(), binding = Guid.NewGuid(),
            inbound = Guid.NewGuid(), card = Guid.NewGuid(), elicitation = Guid.NewGuid(), retirement = Guid.NewGuid(), device = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Conversation');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (@user_message, @owner, @conversation, @run, 0, 'user', 'Ask');
            -- A turn that called a tool after its text and then ended without more text: the text stays before the tool.
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (@assistant, @owner, @conversation, @run, 1, 'assistant', 'Let me look.');
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content,
                    command, status, stdout, stderr, exit_code, requested_at, completed_at)
                VALUES (@tool, @owner, @agent, @conversation, @run, 1, 2, 'call', gen_random_uuid(), 'read_file', '{}', '{}',
                    'true', 'succeeded', '', '', 0, clock_timestamp(), clock_timestamp());
            UPDATE runs SET status = 'succeeded', completed_at = clock_timestamp() WHERE id = @run;
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit)
                VALUES (@project, @owner, 'Project', 'main', 'ready', repeat('a', 40));
            INSERT INTO coding_maintenance (project_id, task, due_at, attempts, last_started_at, last_error)
                VALUES (@project, 'pack', clock_timestamp() + interval '1 hour', 3, clock_timestamp(), 'kept')
                ON CONFLICT (project_id, task) DO UPDATE SET attempts = 3, last_started_at = clock_timestamp(), last_error = 'kept';
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds,
                    max_run_duration_seconds, schedule_offset_seconds, next_run_at)
                VALUES (@cron, @owner, @agent, @conversation, 'Every hour', 3600, 600, 0, clock_timestamp() + interval '1 hour');
            INSERT INTO conversation_goal_ledger_updates (id, owner_user_id, conversation_id, revision, status, isolated,
                    source_message_id, source_message_created_at, prompt_version, schema_version, started_at, base_revision)
                SELECT @goal, @owner, @conversation, 1, 'pending', FALSE, id, created_at, 1, 1, clock_timestamp(), 7
                FROM messages WHERE id = @user_message;
            INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, kind, status, cutoff_at, completed_at, cursor_path)
                VALUES (@maintenance, @owner, @agent, 'dream', 'succeeded', clock_timestamp(), clock_timestamp(), NULL);
            INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state,
                    authentication_display_name, enabled)
                VALUES (@account, @owner, 'Channel', 'cloak', '{}'::jsonb, 'authenticated', 'bot', TRUE);
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                    conversation_kind, native_scope_id, native_conversation_id, enabled)
                VALUES (@binding, @owner, @account, @agent, @conversation, 'Channel', 'group', 'server', 'channel', TRUE);
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                    native_scope_id, native_conversation_id, native_user_id, native_message_id, content, status, binding_id,
                    route_generation, connection_generation, conversation_id, run_id)
                SELECT @inbound, @owner, @account, 'message:origin', 'message', 'group', 'server', 'channel', 'user', 'm1',
                    'Ship it', 'admitted', id, route_generation, 1, @conversation, @run
                FROM channel_bindings WHERE id = @binding;
            UPDATE runs SET channel_origin_event_id = @inbound WHERE id = @run;
            -- An MCP question card for the run the event started: it names its request, never a run.
            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, source_elicitation_id, conversation_kind,
                    native_scope_id, native_conversation_id, content, presentation, presentation_pending, status, binding_id,
                    route_generation, connection_generation)
                SELECT @card, @owner, @account, @inbound, @elicitation, 'group', 'server', 'channel', 'Choose',
                    '{"kind":"question"}'::jsonb, FALSE, 'sent', id, route_generation, 1
                FROM channel_bindings WHERE id = @binding;
            -- A retired copy whose capture is under way.
            INSERT INTO managed_attachment_retirements (attachment_id, owner_user_id, agent_id, conversation_id,
                    workspace_relative_path, original_file_name, managed_area, byte_length, sha256, reason, capture_attempt_id,
                    capture_started_at)
                VALUES (@retirement, @owner, @agent, @conversation, 'inbox/' || @retirement || '/kept.txt', 'kept.txt', 'inbox', 4,
                    sha256('kept'::bytea), 'user_deleted', gen_random_uuid(), clock_timestamp());
            -- A device schema 3 already knew: schema 4 gives it no folders until its next hello.
            INSERT INTO companion_devices (id, owner_user_id, state, hostname, platform, public_key_spki, spki_sha256, registered_at,
                    capability_summary)
                VALUES (@device, @owner, 'active', 'dev-01', 'linux', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(),
                    '{"home":"/home/me"}'::jsonb);
            """, ("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run), ("user_message", userMessage),
            ("assistant", assistant), ("tool", tool), ("project", project), ("cron", cron), ("goal", goal),
            ("maintenance", maintenance), ("account", account), ("binding", binding), ("inbound", inbound), ("card", card),
            ("elicitation", elicitation), ("retirement", retirement), ("device", device));
        // Schema 3 never releases a capture intent; schema 4 releases one whose move provably never happened.
        var held = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, ReleaseCaptureIntentSql, ("id", retirement)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, held.SqlState);

        // The schema-4 server refuses a schema-3 database until the migration has run, as the schema-3 server refuses
        // a schema-4 one.
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains("version is 3 but this build requires 4", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            await DatabaseInitializer.RequireSchemaVersionAsync(connection, token);
        }
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM information_schema.columns WHERE table_schema = current_schema()
              AND (table_name, column_name) IN (('coding_maintenance', 'attempts'), ('coding_maintenance', 'last_started_at'),
                ('cron_jobs', 'schedule_offset_seconds'), ('memory_maintenance_runs', 'cursor_path'),
                ('conversation_goal_ledger_updates', 'base_revision'))
            """));
        // Every row is still there, and the columns schema 4 kept hold what they held.
        Assert.Equal(1, await ScalarAsync<int>(cs, "SELECT run_sequence FROM messages WHERE id = @id", ("id", assistant)));
        Assert.Equal(2, await ScalarAsync<int>(cs, "SELECT run_sequence FROM tool_executions WHERE id = @id", ("id", tool)));
        Assert.Equal("read_file", await ScalarAsync<string>(cs, "SELECT provider_tool_name FROM tool_executions WHERE id = @id", ("id", tool)));
        Assert.Equal("kept", await ScalarAsync<string>(cs, "SELECT last_error FROM coding_maintenance WHERE project_id = @id AND task = 'pack'", ("id", project)));
        Assert.Equal(3600, await ScalarAsync<int>(cs, "SELECT interval_seconds FROM cron_jobs WHERE id = @id", ("id", cron)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT revision FROM conversation_goal_ledger_updates WHERE id = @id", ("id", goal)));
        Assert.Equal("succeeded", await ScalarAsync<string>(cs, "SELECT status FROM memory_maintenance_runs WHERE id = @id", ("id", maintenance)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT source_run_id IS NULL FROM channel_outbox WHERE id = @id", ("id", card)));
        Assert.Equal(elicitation, await ScalarAsync<Guid>(cs, "SELECT source_elicitation_id FROM channel_outbox WHERE id = @id", ("id", card)));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT approved_folders_revision = 0 AND NOT EXISTS (SELECT 1 FROM device_approved_folders WHERE device_id = @id)
            FROM companion_devices WHERE id = @id
            """, ("id", device)));
        await ExecuteAsync(cs, ReleaseCaptureIntentSql, ("id", retirement));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT capture_attempt_id IS NULL AND capture_started_at IS NULL FROM managed_attachment_retirements WHERE attachment_id = @id",
            ("id", retirement)));

        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    // Schema 4 removed the conversion code for older shapes, so an older database (or one from before version records) is
    // refused untouched instead of being stamped current; a newer one is a newer build's and is not stamped back.
    [PostgreSqlFact]
    public async Task MigrationRefusesSchemasItCannotConvertAndChangesNothing()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema4-refuse-{Guid.NewGuid():N}", "Refuse");
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = schema.ConnectionString;

        foreach (var version in new[] { 2, DatabaseInitializer.SchemaVersion + 1 })
        {
            await ExecuteAsync(cs, "UPDATE harness_schema_version SET version = @version", ("version", version));
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.MigrateAsync(configuration, token));
            Assert.Contains($"schema version is {version},", refused.Message, StringComparison.Ordinal);
            Assert.Equal(version, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        }

        await ExecuteAsync(cs, "DROP TABLE harness_schema_version");
        var unversioned = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.MigrateAsync(configuration, token));
        Assert.Contains("schema version is absent", unversioned.Message, StringComparison.Ordinal);
        Assert.False(await ScalarAsync<bool>(cs, "SELECT to_regclass(format('%I.harness_schema_version', current_schema())) IS NOT NULL"));
    }

    // Every start re-resolves wakes without a scope (review/whole-audit-20261106/last.md item 2). It gives a scope to a wake
    // whose source run appeared since and leaves one it still cannot resolve unwritten, so a start with nothing to resolve
    // rewrites no row: an unchanged xmin is a row the start did not write.
    [PostgreSqlFact]
    public async Task AStartRewritesOnlyTheWakesItCanNowGiveAScope()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema4-wakes-{Guid.NewGuid():N}", "Wakes");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = schema.ConnectionString;
        Guid agent = Guid.NewGuid(), conversation = Guid.NewGuid(), run = Guid.NewGuid(), tool = Guid.NewGuid(),
            held = Guid.NewGuid(), late = Guid.NewGuid(), runtime = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Conversation');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), clock_timestamp());
            -- A timer whose tool execution never existed, one whose tool execution is written after it, and a runtime
            -- wake (which always has its conversation's ordinary scope).
            INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at)
                VALUES (@held, @owner, @conversation, 'timer', gen_random_uuid(), 'Held', clock_timestamp()),
                       (@late, @owner, @conversation, 'timer', @tool, 'Late', clock_timestamp()),
                       (@runtime, @owner, @conversation, 'runtime', gen_random_uuid(), 'Runtime', clock_timestamp());
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, stdout, stderr, exit_code, requested_at, completed_at)
                VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'call', 'true', 'succeeded', '', '', 0,
                    clock_timestamp(), clock_timestamp());
            """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("run", run), ("tool", tool),
            ("held", held), ("late", late), ("runtime", runtime));
        const string XminSql = "SELECT xmin::text FROM conversation_wakes WHERE id = @id";
        const string StateSql = """
            SELECT string_agg(id::text || ':' || xmin::text || ':' || COALESCE(execution_scope_id::text, 'none'), ',' ORDER BY id)
            FROM conversation_wakes
            """;
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversation_wakes WHERE execution_scope_id IS NULL"));
        var heldBefore = await ScalarAsync<string>(cs, XminSql, ("id", held));
        var runtimeBefore = await ScalarAsync<string>(cs, XminSql, ("id", runtime));

        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(await ScalarAsync<Guid>(cs, "SELECT execution_scope_id FROM runs WHERE id = @id", ("id", run)),
            await ScalarAsync<Guid>(cs, "SELECT execution_scope_id FROM conversation_wakes WHERE id = @id", ("id", late)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT execution_scope_id IS NULL FROM conversation_wakes WHERE id = @id", ("id", held)));
        Assert.Equal(heldBefore, await ScalarAsync<string>(cs, XminSql, ("id", held)));
        Assert.Equal(runtimeBefore, await ScalarAsync<string>(cs, XminSql, ("id", runtime)));

        var afterFirst = await ScalarAsync<string>(cs, StateSql);
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(afterFirst, await ScalarAsync<string>(cs, StateSql));
    }

    // The schema's shape, independent of its name and of column numbers that dropped columns leave behind.
    private static async Task<string[]> CatalogAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            WITH tables AS (SELECT oid, relname FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relkind IN ('r', 'p'))
            SELECT 'column ' || t.relname || ' ' || row_number() OVER (PARTITION BY t.relname ORDER BY a.attnum) || ' ' || a.attname
                || ' ' || format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END
                || COALESCE(' default ' || pg_get_expr(d.adbin, d.adrelid), '')
            FROM tables t JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
            LEFT JOIN pg_attrdef d ON d.adrelid = t.oid AND d.adnum = a.attnum
            UNION ALL
            SELECT 'table ' || relname || ' rls ' || relrowsecurity || ' ' || relforcerowsecurity || ' ' || COALESCE(relacl::text, '')
            FROM pg_class WHERE oid IN (SELECT oid FROM tables)
            UNION ALL
            SELECT 'constraint ' || conrelid::regclass::text || ' ' || conname || ' ' || pg_get_constraintdef(oid) || ' ' || convalidated
            FROM pg_constraint WHERE connamespace = current_schema()::regnamespace
            UNION ALL
            SELECT 'index ' || indexname || ' ' || indexdef FROM pg_indexes WHERE schemaname = current_schema()
            UNION ALL
            SELECT 'trigger ' || tgrelid::regclass::text || ' ' || tgname || ' ' || pg_get_triggerdef(oid) || ' ' || tgenabled::text
            FROM pg_trigger WHERE NOT tgisinternal AND tgrelid IN (SELECT oid FROM tables)
            UNION ALL
            SELECT 'function ' || p.oid::regprocedure::text || ' ' || p.prosecdef || ' ' || COALESCE(p.proconfig::text, '') || ' '
                || COALESCE(p.proacl::text, '') || ' ' || md5(p.prosrc)
            FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace
            UNION ALL
            SELECT 'policy ' || tablename || ' ' || policyname || ' ' || cmd || ' ' || roles::text || ' ' || COALESCE(qual, '') || ' '
                || COALESCE(with_check, '')
            FROM pg_policies WHERE schemaname = current_schema()
            UNION ALL
            SELECT 'sequence ' || sequencename FROM pg_sequences WHERE schemaname = current_schema()
            """, connection);
        var schema = new NpgsqlConnectionStringBuilder(connectionString).SearchPath!.Split(',')[0];
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0).Replace(schema, "SCHEMA", StringComparison.Ordinal));
        rows.Sort(StringComparer.Ordinal);
        return [.. rows];
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
