using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DatabaseInitializerPostgreSqlTests
{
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
            var owner = await DatabaseInitializer.InitializeAsync(configuration);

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
                    WHERE name='2026-09-04-pending-user-question-backfill');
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
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString,
            $"file-tool-rename-{Guid.NewGuid():N}",
            "File Tool Rename User");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);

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

            _ = await DatabaseInitializer.InitializeAsync(configuration);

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
