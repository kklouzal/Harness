using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class IdentityEndpointTests
{
    // Spec 18: own identity and role only. The credential table's stamp and hash never reach this projection.
    [PostgreSqlFact]
    public async Task Me_ReturnsOnlyTheCallersOwnAccountSummary()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"me-{Guid.NewGuid():N}", "Me User"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"me-other-{Guid.NewGuid():N}", "Other User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, user);
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/api/me");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(["cloakUserId", "displayName", "id", "recoveryEmail", "recoveryEmailConfirmed", "role", "username"],
                document.RootElement.EnumerateObject().Select(property => property.Name).Order());
            Assert.Equal(user.Id, document.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("Me User", document.RootElement.GetProperty("displayName").GetString());
            Assert.Equal(AccountRoles.Administrator, document.RootElement.GetProperty("role").GetString());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("cloakUserId").ValueKind);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id, other.Id);
        }
    }
}

public sealed class DatabaseInitializerTests
{
    private const string Version2Sql = """
        CREATE TABLE users (
            id uuid PRIMARY KEY,
            trusted_lan_identity_key text NOT NULL UNIQUE,
            display_name text NOT NULL
        );
        CREATE TABLE agents (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name = btrim(name) AND char_length(name) BETWEEN 1 AND 100),
            system_prompt text NOT NULL CHECK (char_length(system_prompt) <= 10000),
            UNIQUE (id, owner_user_id)
        );
        CREATE TABLE conversations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            title text NOT NULL CHECK (title = btrim(title) AND char_length(title) BETWEEN 1 AND 200),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id)
        );
        CREATE TABLE messages (
            id uuid PRIMARY KEY,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            role text NOT NULL CHECK (role = 'user'),
            content text NOT NULL CHECK (btrim(content) <> '' AND char_length(content) <= 20000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        """;

    [Fact]
    public async Task Initialize_FailsClearlyWhenRequiredConfigurationIsMissing()
    {
        var configuration = new ConfigurationBuilder().Build();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TestDatabase.InitializeAsync(configuration));

        Assert.Contains("ConnectionStrings:Postgres", exception.Message, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task Initialize_RuntimeSettingsUsesConfiguredReserveWithoutProviderMetadata()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = schema.ConnectionString,
                ["LlamaCpp:ReservedCompletionTokens"] = "2048"
            })
            .Build();

        await DatabaseInitializer.MigrateAsync(configuration);

        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT reserved_completion_tokens FROM runtime_settings WHERE singleton = TRUE",
            connection);
        Assert.Equal(2048, (int?)await command.ExecuteScalarAsync());
    }

    private static async Task<long> ReadConstraintOid(
        NpgsqlConnection connection,
        string tableName,
        string constraintName)
    {
        await using var command = new NpgsqlCommand("""
            SELECT oid::bigint
            FROM pg_constraint
            WHERE conrelid = @table_name::regclass
              AND conname = @constraint_name;
            """, connection);
        command.Parameters.AddWithValue("table_name", tableName);
        command.Parameters.AddWithValue("constraint_name", constraintName);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [PostgreSqlFact]
    public async Task Initialize_ToolCommandLimitMatchesExecContract()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"tool_command_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(
            schemaConnectionString, "tool-command-user", "Tool Command User");
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var acceptedCommand = new string('x', ExecTool.MaxCommandLength);

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand(
                $"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            var owner = await TestDatabase.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var seedLifecycle = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Tool agent', 'Tool prompt');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Tool conversation');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                """, connection))
            {
                seedLifecycle.Parameters.AddWithValue("agent", agentId);
                seedLifecycle.Parameters.AddWithValue("owner", owner.Id);
                seedLifecycle.Parameters.AddWithValue("conversation", conversationId);
                seedLifecycle.Parameters.AddWithValue("run", runId);
                await seedLifecycle.ExecuteNonQueryAsync();
            }

            await PersistToolLifecycle(connection, owner.Id, agentId, conversationId, runId,
                Guid.NewGuid(), "fresh-limit", acceptedCommand, sequence: 1);


            await using var rejectExcessive = new NpgsqlCommand("""
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, requested_at)
                VALUES (
                    @id, @owner, @agent, @conversation, @run, 3, 3,
                    'schema-reject', @command, 'pending', clock_timestamp());
                """, connection);
            rejectExcessive.Parameters.AddWithValue("id", Guid.NewGuid());
            rejectExcessive.Parameters.AddWithValue("owner", owner.Id);
            rejectExcessive.Parameters.AddWithValue("agent", agentId);
            rejectExcessive.Parameters.AddWithValue("conversation", conversationId);
            rejectExcessive.Parameters.AddWithValue("run", runId);
            rejectExcessive.Parameters.AddWithValue("command", acceptedCommand + "x");
            var excessive = await Assert.ThrowsAsync<PostgresException>(
                () => rejectExcessive.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, excessive.SqlState);
            Assert.Equal("tool_executions_command_check", excessive.ConstraintName);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_ToolOutputByteLimitsMatchExecContract()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"tool_output_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(
            schemaConnectionString, "tool-output-user", "Tool Output User");
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        const string spillMarker =
            "\n[HARNESS_SPILL path=.harness/exec-output/00000000000000000000000000000000/stdout.log offset=0 total_bytes=65536]";
        var remainingBytes = ExecTool.MaxOutputBytes - Encoding.UTF8.GetByteCount(spillMarker);
        var acceptedOutput = new string('¢', remainingBytes / 2)
                             + new string('x', remainingBytes % 2)
                             + spillMarker;
        Assert.Equal(ExecTool.MaxOutputBytes, Encoding.UTF8.GetByteCount(acceptedOutput));

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand(
                $"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            var owner = await TestDatabase.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var seedLifecycle = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Tool agent', 'Tool prompt');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Tool conversation');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                """, connection))
            {
                seedLifecycle.Parameters.AddWithValue("agent", agentId);
                seedLifecycle.Parameters.AddWithValue("owner", owner.Id);
                seedLifecycle.Parameters.AddWithValue("conversation", conversationId);
                seedLifecycle.Parameters.AddWithValue("run", runId);
                await seedLifecycle.ExecuteNonQueryAsync();
            }

            await AssertToolOutputLimits(
                connection, owner.Id, agentId, conversationId, runId, acceptedOutput, "fresh", 1);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertToolOutputLimits(
        NpgsqlConnection connection,
        Guid ownerId,
        Guid agentId,
        Guid conversationId,
        Guid runId,
        string acceptedOutput,
        string phase,
        int firstSequence)
    {
        await using (var readChecks = new NpgsqlCommand("""
            SELECT conname, pg_get_constraintdef(oid, true)
            FROM pg_constraint
            WHERE conrelid = 'tool_executions'::regclass
              AND conname IN ('tool_executions_stdout_check', 'tool_executions_stderr_check')
            ORDER BY conname;
            """, connection))
        await using (var reader = await readChecks.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal("tool_executions_stderr_check", reader.GetString(0));
            Assert.Contains("octet_length(stderr) <= 65536", reader.GetString(1),
                StringComparison.Ordinal);
            Assert.True(await reader.ReadAsync());
            Assert.Equal("tool_executions_stdout_check", reader.GetString(0));
            Assert.Contains("octet_length(stdout) <= 65536", reader.GetString(1),
                StringComparison.Ordinal);
            Assert.False(await reader.ReadAsync());
        }

        async Task InsertOutput(string providerCallId, int sequence, string stdout, string stderr)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, stdout, stderr, requested_at)
                VALUES (
                    @id, @owner, @agent, @conversation, @run, @sequence, @sequence,
                    @provider_call_id, 'printf output', 'pending', @stdout, @stderr,
                    clock_timestamp());
                """, connection);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("owner", ownerId);
            insert.Parameters.AddWithValue("agent", agentId);
            insert.Parameters.AddWithValue("conversation", conversationId);
            insert.Parameters.AddWithValue("run", runId);
            insert.Parameters.AddWithValue("sequence", sequence);
            insert.Parameters.AddWithValue("provider_call_id", providerCallId);
            insert.Parameters.AddWithValue("stdout", stdout);
            insert.Parameters.AddWithValue("stderr", stderr);
            await insert.ExecuteNonQueryAsync();
        }

        await InsertOutput($"{phase}-boundary", firstSequence, acceptedOutput, acceptedOutput);

        var oversizedOutput = acceptedOutput + "¢";
        Assert.True(Encoding.UTF8.GetByteCount(oversizedOutput) > ExecTool.MaxOutputBytes);
        var stdoutViolation = await Assert.ThrowsAsync<PostgresException>(() => InsertOutput(
            $"{phase}-stdout-oversize", firstSequence + 1, oversizedOutput, ""));
        Assert.Equal(PostgresErrorCodes.CheckViolation, stdoutViolation.SqlState);
        Assert.Equal("tool_executions_stdout_check", stdoutViolation.ConstraintName);

        var stderrViolation = await Assert.ThrowsAsync<PostgresException>(() => InsertOutput(
            $"{phase}-stderr-oversize", firstSequence + 2, "", oversizedOutput));
        Assert.Equal(PostgresErrorCodes.CheckViolation, stderrViolation.SqlState);
        Assert.Equal("tool_executions_stderr_check", stderrViolation.ConstraintName);
    }

    private static async Task PersistToolLifecycle(
        NpgsqlConnection connection,
        Guid ownerId,
        Guid agentId,
        Guid conversationId,
        Guid runId,
        Guid toolId,
        string providerCallId,
        string command,
        int sequence)
    {
        await using var persist = new NpgsqlCommand("""
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                provider_call_id, command, status, requested_at)
            VALUES (
                @id, @owner, @agent, @conversation, @run, @sequence, @sequence,
                @provider_call_id, @command, 'pending', clock_timestamp());
            UPDATE tool_executions
            SET status = 'running', started_at = clock_timestamp()
            WHERE id = @id;
            UPDATE tool_executions
            SET status = 'succeeded', stdout = 'done', exit_code = 0,
                completed_at = clock_timestamp()
            WHERE id = @id;
            SELECT command, status, exit_code
            FROM tool_executions
            WHERE id = @id;
            """, connection);
        persist.Parameters.AddWithValue("id", toolId);
        persist.Parameters.AddWithValue("owner", ownerId);
        persist.Parameters.AddWithValue("agent", agentId);
        persist.Parameters.AddWithValue("conversation", conversationId);
        persist.Parameters.AddWithValue("run", runId);
        persist.Parameters.AddWithValue("sequence", sequence);
        persist.Parameters.AddWithValue("provider_call_id", providerCallId);
        persist.Parameters.AddWithValue("command", command);
        await using var reader = await persist.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(ExecTool.MaxCommandLength, reader.GetString(0).Length);
        Assert.Equal("succeeded", reader.GetString(1));
        Assert.Equal(0, reader.GetInt32(2));
    }

    private static IConfiguration Configuration(string connectionString, string identityKey, string displayName) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["TestDatabase:IdentityKey"] = identityKey,
                ["TestDatabase:DisplayName"] = displayName,
                ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
                ["LlamaCpp:Model"] = "test-model",
                ["LlamaCpp:RequestTimeoutSeconds"] = "120"
            })
            .Build();
}
