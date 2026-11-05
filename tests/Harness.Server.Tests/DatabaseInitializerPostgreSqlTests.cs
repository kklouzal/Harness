using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DatabaseInitializerPostgreSqlTests
{
    // Found installed by hand in a long-lived database's public schema, in no revision of the schema path: a
    // database with it would accept an ownerless message that a fresh one refuses. Migration removes it.
    [PostgreSqlFact]
    public async Task MigrationRemovesTheHandInstalledMessageOwnerTrigger()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"legacy-owner-{Guid.NewGuid():N}", "Legacy owner");
        await DatabaseInitializer.MigrateAsync(configuration);
        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync();
        await using (var install = new NpgsqlCommand("""
            CREATE FUNCTION harness_set_message_owner_user_id() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF NEW.owner_user_id IS NULL THEN
                    SELECT owner_user_id INTO NEW.owner_user_id FROM conversations WHERE id = NEW.conversation_id;
                END IF;
                RETURN NEW;
            END $body$;
            CREATE TRIGGER messages_set_owner_user_id BEFORE INSERT ON messages FOR EACH ROW
                EXECUTE FUNCTION harness_set_message_owner_user_id();
            """, connection))
            await install.ExecuteNonQueryAsync();

        await DatabaseInitializer.MigrateAsync(configuration);
        await DatabaseInitializer.MigrateAsync(configuration);

        await using var remaining = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM pg_trigger WHERE tgname = 'messages_set_owner_user_id' AND tgrelid = to_regclass('messages'))
                + (SELECT count(*) FROM pg_proc WHERE proname = 'harness_set_message_owner_user_id' AND pronamespace = current_schema()::regnamespace)
            """, connection);
        Assert.Equal(0L, (long)(await remaining.ExecuteScalarAsync())!);
    }

    [PostgreSqlFact]
    public async Task FreshSchemaInitializationCreatesDreamAndConsolidationDependenciesInOrder()
    {
        var baseConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"harness_fresh_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(baseConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection);
            await create.ExecuteNonQueryAsync();
            // Constraint names are not globally unique. This owned decoy makes
            // the relation-identity failure deterministic even without public tables.
            await using var decoy = new NpgsqlCommand($"""
                CREATE TABLE "{schema}".fence_decoy (
                    value integer CONSTRAINT exec_jobs_runtime_fence_check CHECK (value >= 0));
                """, connection);
            await decoy.ExecuteNonQueryAsync();
        }

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = $"{schema},public"
            };
            var configuration = PostgresTestSupport.Configuration(
                builder.ConnectionString, $"fresh-schema-{Guid.NewGuid():N}",
                "Fresh Schema User");
            var owner = await TestDatabase.InitializeAsync(configuration);

            await using var verifyConnection = new NpgsqlConnection(builder.ConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT
                  to_regclass('memory_maintenance_runs') IS NOT NULL,
                  to_regclass('memory_dream_pages') IS NOT NULL,
                  to_regclass('memory_consolidation_page_state') IS NOT NULL,
                  EXISTS (SELECT 1 FROM users WHERE id=@owner),
                  EXISTS (SELECT 1 FROM pg_constraint
                    WHERE conrelid='memory_maintenance_runs'::regclass
                      AND conname='memory_maintenance_runs_conversation_scope_fkey'),
                  to_regclass('runs_channel_failure_projection_idx') IS NOT NULL,
                  to_regclass('channel_outbox_presentation_work_idx') IS NOT NULL,
                  to_regclass('channel_outbox_sending_lease_idx') IS NOT NULL,
                  to_regclass('pending_user_questions') IS NOT NULL,
                  to_regclass('user_notification_events') IS NOT NULL,
                  to_regclass('web_push_subscriptions') IS NOT NULL,
                  EXISTS (SELECT 1 FROM pg_constraint
                    WHERE conrelid='user_notification_events'::regclass
                      AND conname='user_notification_events_question_execution_fkey'),
                  EXISTS (SELECT 1 FROM harness_schema_migrations
                    WHERE name='2026-09-04-pending-user-question-backfill'),
                  EXISTS (SELECT 1 FROM pg_constraint
                    WHERE conrelid='exec_jobs'::regclass
                      AND conname='exec_jobs_runtime_fence_check');
                """, verifyConnection);
            verify.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(reader.GetBoolean(3));
            Assert.True(reader.GetBoolean(4));
            Assert.True(reader.GetBoolean(5));
            Assert.True(reader.GetBoolean(6));
            Assert.True(reader.GetBoolean(7));
            Assert.True(reader.GetBoolean(8));
            Assert.True(reader.GetBoolean(9));
            Assert.True(reader.GetBoolean(10));
            Assert.True(reader.GetBoolean(11));
            Assert.True(reader.GetBoolean(12));
            Assert.True(reader.GetBoolean(13));
            await reader.DisposeAsync();

            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var run = Guid.NewGuid();
            var tool = Guid.NewGuid();
            var job = Guid.NewGuid();
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt)
                    VALUES(@agent,@owner,'Fence','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title)
                    VALUES(@conversation,@owner,@agent,'Fence');
                INSERT INTO runs(id,owner_user_id,conversation_id,status)
                    VALUES(@run,@owner,@conversation,'queued');
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                    sequence,run_sequence,provider_call_id,command,status)
                    VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'fence','true','pending');
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,
                    tool_execution_id,command,status)
                    VALUES(@job,@owner,@agent,@conversation,@run,@tool,'true','queued');
                """, verifyConnection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                seed.Parameters.AddWithValue("tool", tool);
                seed.Parameters.AddWithValue("job", job);
                Assert.Equal(5, await seed.ExecuteNonQueryAsync());
            }
            for (var pass = 0; pass < 2; pass++)
            {
                if (pass != 0) await TestDatabase.InitializeAsync(configuration);
                foreach (var invalid in new (Guid? Instance, long? Generation)[]
                {
                    (null, 1), (Guid.NewGuid(), null), (Guid.NewGuid(), -1)
                })
                {
                    await using var reject = new NpgsqlCommand("""
                        UPDATE exec_jobs SET execution_runtime_instance_id=@instance,
                            execution_runtime_generation=@generation WHERE id=@job;
                        """, verifyConnection);
                    reject.Parameters.AddWithValue("job", job);
                    reject.Parameters.Add("instance", NpgsqlDbType.Uuid).Value = (object?)invalid.Instance ?? DBNull.Value;
                    reject.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)invalid.Generation ?? DBNull.Value;
                    var failure = await Assert.ThrowsAsync<PostgresException>(() => reject.ExecuteNonQueryAsync());
                    Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                    Assert.Equal("exec_jobs_runtime_fence_check", failure.ConstraintName);
                }
                await using var valid = new NpgsqlCommand("""
                    UPDATE exec_jobs SET execution_runtime_instance_id=@instance,
                        execution_runtime_generation=0 WHERE id=@job;
                    """, verifyConnection);
                valid.Parameters.AddWithValue("instance", Guid.NewGuid());
                valid.Parameters.AddWithValue("job", job);
                Assert.Equal(1, await valid.ExecuteNonQueryAsync());
            }

            // An explicitly late temp schema must not let a persistent namesake
            // become the parser-owned migration reference.
            await using (var namesake = new NpgsqlCommand($"""
                CREATE TABLE "{schema}".expected_attachment_file_checks (
                    byte_length bigint, content bytea,
                    CONSTRAINT expected_attachment_legacy_bytes_check CHECK (byte_length BETWEEN 0 AND 1),
                    CONSTRAINT expected_attachment_current_bytes_check CHECK (byte_length BETWEEN 0 AND 2),
                    CONSTRAINT expected_attachment_content_check CHECK (octet_length(content)=byte_length));
                """, verifyConnection))
                await namesake.ExecuteNonQueryAsync();
            await using (var persistent = new NpgsqlCommand("""
                SELECT pg_get_constraintdef(oid) FROM pg_constraint
                WHERE conrelid=@relation::regclass AND conname='expected_attachment_current_bytes_check';
                """, verifyConnection))
            {
                persistent.Parameters.AddWithValue("relation", $"{schema}.expected_attachment_file_checks");
                var original = Assert.IsType<string>(await persistent.ExecuteScalarAsync());
                var lateTemporarySchema = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
                { SearchPath = $"{schema},public,pg_temp", Pooling = false }.ConnectionString;
                await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                    lateTemporarySchema, configuration["TestDatabase:IdentityKey"]!, "Fresh Schema User"));
                Assert.Equal(original, await persistent.ExecuteScalarAsync());
            }

            // Unknown canonical or independent limits are not rewritten to make
            // startup succeed. A failed migration leaves the exact policy intact.
            foreach (var canonical in new[] { false, true })
            {
                await using (var custom = new NpgsqlCommand(canonical ? """
                    ALTER TABLE message_attachments ADD CONSTRAINT message_attachments_byte_length_check
                        CHECK (byte_length BETWEEN 0 AND 1024);
                    """ : """
                    ALTER TABLE message_attachments ADD CONSTRAINT independent_attachment_size_check
                        CHECK (byte_length <= 1024);
                    """, verifyConnection))
                    await custom.ExecuteNonQueryAsync();
                var name = canonical ? "message_attachments_byte_length_check" : "independent_attachment_size_check";
                await using var constraint = new NpgsqlCommand("""
                    SELECT pg_get_constraintdef(oid) FROM pg_constraint
                    WHERE conrelid='message_attachments'::regclass AND conname=@name;
                    """, verifyConnection);
                constraint.Parameters.AddWithValue("name", name);
                var original = Assert.IsType<string>(await constraint.ExecuteScalarAsync());
                var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(configuration));
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                Assert.Contains("unrecognized", failure.MessageText, StringComparison.Ordinal);
                Assert.Equal(original, await constraint.ExecuteScalarAsync());
                if (!canonical)
                {
                    await using var remove = new NpgsqlCommand(
                        "ALTER TABLE message_attachments DROP CONSTRAINT independent_attachment_size_check", verifyConnection);
                    await remove.ExecuteNonQueryAsync();
                }
            }
        }
        finally
        {
            await using var connection = new NpgsqlConnection(baseConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE;", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task InitializationCanonicalizesHistoricalFileToolNames()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(
            connectionString,
            $"file-tool-rename-{Guid.NewGuid():N}",
            "File Tool Rename User");
        var owner = await TestDatabase.InitializeAsync(configuration);

        try
        {
            var agentId = Guid.NewGuid();
            var conversationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Worker', 'Policy');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Conversation');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run, @owner, @conversation, 'queued');
                    INSERT INTO messages (
                        id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (
                        @message, @owner, @conversation, @run, 0, 'user', 'Use a file tool');
                    INSERT INTO tool_executions (
                        id, owner_user_id, agent_id, conversation_id, run_id,
                        sequence, run_sequence, provider_call_id, provider_turn_id,
                        provider_tool_name, provider_arguments_json, provider_result_content,
                        command, status, stdout, stderr, exit_code,
                        requested_at, completed_at)
                    SELECT gen_random_uuid(), @owner, @agent, @conversation, @run,
                           ordinal::integer, ordinal::integer, 'call_' || ordinal, @turn,
                           name, '{}', '{}', 'notes.txt', 'succeeded', '', '', 0,
                           clock_timestamp(), clock_timestamp()
                    FROM unnest(ARRAY['read_file', 'edit_file', 'create_file'])
                        WITH ORDINALITY AS historical(name, ordinal);
                    """, connection);
                insert.Parameters.AddWithValue("agent", agentId);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversationId);
                insert.Parameters.AddWithValue("run", runId);
                insert.Parameters.AddWithValue("message", Guid.NewGuid());
                insert.Parameters.AddWithValue("turn", Guid.NewGuid());
                await insert.ExecuteNonQueryAsync();
            }

            _ = await TestDatabase.InitializeAsync(configuration);

            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT provider_tool_name
                FROM tool_executions
                WHERE run_id = @run
                ORDER BY sequence;
                """, verifyConnection);
            verify.Parameters.AddWithValue("run", runId);
            var names = new List<string>();
            await using var reader = await verify.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));

            Assert.Equal(["file_read", "file_edit", "file_create"], names);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }
}
