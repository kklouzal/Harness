using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DatabaseInitializerPostgreSqlTests
{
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
