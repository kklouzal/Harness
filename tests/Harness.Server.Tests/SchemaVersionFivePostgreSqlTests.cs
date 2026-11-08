using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 5 (review/whole-audit-20261106/schema-v5.md): a schema-4 database with data migrates in place, keeps its rows, and
/// ends with exactly the catalog a fresh schema-5 database has. Schema 4 is rebuilt here from a migrated schema by putting
/// back what schema 5 removed and taking away what it added; the review's catalog comparison against a database the
/// schema-4 release itself migrated checks that this delta is the whole difference. The rows schema 4's own test seeded
/// stay: a migration must not renumber, rename or rewrite them (schema-r2.md S-BUG-1 to 3).
/// </summary>
public sealed class SchemaVersionFivePostgreSqlTests
{
    // Everything schema 5 changed, as schema 4 had it.
    internal const string RestoreSchemaFourSql = SchemaVersionSixPostgreSqlTests.RestoreSchemaFiveSql + """
        UPDATE harness_schema_version SET version = 4;
        ALTER TABLE providers DROP COLUMN credential_kind, DROP COLUMN credential_ciphertext;
        DROP INDEX channel_outbox_source_run_idx, channel_outbox_source_message_idx, conversation_wakes_delivered_run_idx,
            conversation_wakes_steering_run_idx;
        CREATE UNIQUE INDEX conversations_id_owner_agent_idx ON conversations (id, owner_user_id, agent_id);
        DROP FUNCTION harness_owners_with_goal_evidence(), harness_owners_with_memory_index_jobs(),
            harness_owners_with_subagent_work(), harness_owners_with_device_jobs();
        -- Schema 4's withdrawal trigger cancelled runs in id order, without the comment on the order.
        DO $restore$ BEGIN
            EXECUTE regexp_replace(replace(pg_get_functiondef('withdraw_skill_contexts'::regproc),
                    'ORDER BY r.created_at,r.id', 'ORDER BY r.id'),
                '\n *-- In the order every multi-run cancellation locks runs[^\n]*\n *-- cancellation\), so two of them[^\n]*', '');
        END $restore$;
        """;

    [PostgreSqlFact]
    public async Task SchemaFourMigratesInPlaceKeepingItsRowsAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        var freshConfiguration = PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema5-fresh-{Guid.NewGuid():N}", "Fresh");
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema5-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(freshConfiguration, token);
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaFourSql);
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT prosrc LIKE '%ORDER BY r.id%' AND prosrc NOT LIKE '%created_at,r.id%' AND prosrc NOT LIKE '%multi-run%'
            FROM pg_proc WHERE oid = 'withdraw_skill_contexts'::regproc
            """));

        Guid agent = Guid.NewGuid(), conversation = Guid.NewGuid(), run = Guid.NewGuid(), userMessage = Guid.NewGuid(),
            assistant = Guid.NewGuid(), tool = Guid.NewGuid(), account = Guid.NewGuid(), binding = Guid.NewGuid(),
            inbound = Guid.NewGuid(), card = Guid.NewGuid(), elicitation = Guid.NewGuid(), reply = Guid.NewGuid(), wake = Guid.NewGuid();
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
            -- The run's reply, which names its run and message (schema 5 indexes both for their foreign keys).
            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, source_run_id, source_run_sequence,
                    source_message_id, conversation_kind, native_scope_id, native_conversation_id, content, status, binding_id,
                    route_generation, connection_generation)
                SELECT @reply, @owner, @account, @inbound, @run, 1, @assistant, 'group', 'server', 'channel', 'Let me look.',
                    'sent', id, route_generation, 1
                FROM channel_bindings WHERE id = @binding;
            -- A wake delivered as the run's turn while steering it (both run references schema 5 indexes).
            INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at, delivered_at,
                    delivery_kind, delivered_run_id, steering_run_id)
                VALUES (@wake, @owner, @conversation, 'runtime', gen_random_uuid(), 'Continue', clock_timestamp(),
                    clock_timestamp(), 'turn', @run, @run);
            """, ("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run), ("user_message", userMessage),
            ("assistant", assistant), ("tool", tool), ("account", account), ("binding", binding), ("inbound", inbound), ("card", card),
            ("elicitation", elicitation), ("reply", reply), ("wake", wake));
        const string RowsSql = """
            SELECT concat_ws('|',
                (SELECT string_agg(id::text || ':' || run_sequence || ':' || role || ':' || content, ',' ORDER BY id) FROM messages),
                (SELECT string_agg(id::text || ':' || run_sequence || ':' || provider_tool_name || ':' || status, ',' ORDER BY id)
                    FROM tool_executions),
                (SELECT string_agg(id::text || ':' || status || ':' || COALESCE(channel_origin_event_id::text, '-'), ',' ORDER BY id)
                    FROM runs),
                (SELECT string_agg(id::text || ':' || COALESCE(source_run_id::text, '-') || ':' || COALESCE(source_run_sequence::text, '-')
                    || ':' || COALESCE(source_message_id::text, '-') || ':' || COALESCE(source_elicitation_id::text, '-') || ':' || status,
                    ',' ORDER BY id) FROM channel_outbox),
                (SELECT string_agg(id::text || ':' || delivery_kind || ':' || delivered_run_id || ':' || steering_run_id, ',' ORDER BY id)
                    FROM conversation_wakes),
                (SELECT string_agg(id::text, ',' ORDER BY id) FROM conversations),
                (SELECT string_agg(id::text || ':' || name || ':' || model || ':' || enabled, ',' ORDER BY id) FROM providers))
            """;
        var before = await ScalarAsync<string>(cs, RowsSql);

        // The schema-5 server refuses a schema-4 database until the migration has run, as the schema-4 server refuses
        // a schema-5 one.
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 4 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            await DatabaseInitializer.RequireSchemaVersionAsync(connection, token);
        }
        // Every row is still there and holds what it held (providers gain their credential columns, below).
        Assert.Equal(before, await ScalarAsync<string>(cs, RowsSql));
        Assert.Equal(1, await ScalarAsync<int>(cs, "SELECT run_sequence FROM messages WHERE id = @id", ("id", assistant)));
        Assert.Equal("read_file", await ScalarAsync<string>(cs, "SELECT provider_tool_name FROM tool_executions WHERE id = @id", ("id", tool)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT source_run_id IS NULL FROM channel_outbox WHERE id = @id", ("id", card)));
        Assert.False(await ScalarAsync<bool>(cs,
            "SELECT to_regclass(format('%I.conversations_id_owner_agent_idx', current_schema())) IS NOT NULL"));
        // Existing providers have no credential. A credential is a kind with its ciphertext, sized as an MCP credential's.
        Assert.True(await ScalarAsync<long>(cs, "SELECT count(*) FROM providers") > 0);
        Assert.Equal(0L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM providers WHERE credential_kind <> 'none' OR credential_ciphertext IS NOT NULL"));
        const string SetCredentialSql = """
            UPDATE providers SET credential_kind = @kind,
                credential_ciphertext = CASE WHEN @length < 0 THEN NULL ELSE decode(repeat('00', @length), 'hex') END
            WHERE id = (SELECT id FROM providers ORDER BY id LIMIT 1)
            """;
        foreach (var (kind, length) in new[] { ("bearer", -1), ("none", 38), ("other", 38), ("basic", 37), ("headers", 300001) })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, SetCredentialSql, ("kind", kind), ("length", length)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        }
        foreach (var (kind, length) in new[] { ("basic", 38), ("bearer", 300000), ("headers", 512), ("none", -1) })
            await ExecuteAsync(cs, SetCredentialSql, ("kind", kind), ("length", length));

        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    // Schema 5 drops the copy of conversations_id_owner_agent_key's index only where no foreign key is bound to it: a
    // database whose history bound one (pg_constraint.conindid) would otherwise fail the migration on DROP INDEX.
    [PostgreSqlFact]
    public async Task TheDuplicateConversationIndexIsKeptWhileAForeignKeyIsBoundToIt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema5-bound-{Guid.NewGuid():N}", "Bound");
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = schema.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaFourSql);
        // The copy older than the constraint's index, as on a database whose copy came first: a new foreign key binds to it.
        await ExecuteAsync(cs, """
            ALTER TABLE conversations DROP CONSTRAINT conversations_id_owner_agent_key CASCADE;
            CREATE TABLE schema5_bound_probe (conversation_id uuid, owner_user_id uuid, agent_id uuid,
                CONSTRAINT schema5_bound_probe_fkey FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                    REFERENCES conversations (id, owner_user_id, agent_id));
            ALTER TABLE conversations ADD CONSTRAINT conversations_id_owner_agent_key UNIQUE (id, owner_user_id, agent_id);
            """);
        const string BoundSql = """
            SELECT conindid::regclass::text FROM pg_constraint
            WHERE conname = 'schema5_bound_probe_fkey' AND connamespace = current_schema()::regnamespace
            """;
        Assert.Equal("conversations_id_owner_agent_idx", await ScalarAsync<string>(cs, BoundSql));

        await DatabaseInitializer.MigrateAsync(configuration, token);
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("conversations_id_owner_agent_idx", await ScalarAsync<string>(cs, BoundSql));
    }

    // Schema 4 removed the conversion code for shapes older than schema 3, and schema 5's steps assume schema 4's, so an older
    // database (or one from before version records) is refused untouched instead of being stamped current; a newer one is a
    // newer build's and is not stamped back.
    [PostgreSqlFact]
    public async Task MigrationRefusesSchemasItCannotConvertAndChangesNothing()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema5-refuse-{Guid.NewGuid():N}", "Refuse");
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = schema.ConnectionString;

        foreach (var version in new[] { DatabaseInitializer.OldestMigratableSchemaVersion - 1, DatabaseInitializer.SchemaVersion + 1 })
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
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema5-wakes-{Guid.NewGuid():N}", "Wakes");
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
    internal static async Task<string[]> CatalogAsync(string connectionString)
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

    internal static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
