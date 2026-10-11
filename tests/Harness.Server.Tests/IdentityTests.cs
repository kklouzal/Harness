using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class IdentityEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly HttpClient _client;

    public IdentityEndpointTests(TestApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Me_ReturnsOnlyStableInternalIdAndDisplayName()
    {
        using var response = await _client.GetAsync("/api/me");
        var json = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<CurrentUserResponse>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TestApplicationFactory.User.Id, body?.Id);
        Assert.Equal(TestApplicationFactory.User.DisplayName, body?.DisplayName);
        Assert.Equal(2, document.RootElement.EnumerateObject().Count());
    }

    private sealed record CurrentUserResponse(Guid Id, string DisplayName);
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
            () => DatabaseInitializer.InitializeAsync(configuration));

        Assert.Contains("ConnectionStrings:Postgres", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Initialize_FailsClearlyWhenTrustedLanIdentityIsMissing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = "Host=unused"
            })
            .Build();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DatabaseInitializer.InitializeAsync(configuration));

        Assert.Contains("TrustedLan:IdentityKey", exception.Message, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task Initialize_PreservesIdAndUpdatesDisplayName_WhenIntegrationDatabaseIsConfigured()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;

        var identityKey = $"identity-test-{Guid.NewGuid():N}";
        try
        {
            var first = await DatabaseInitializer.InitializeAsync(Configuration(connectionString, identityKey, "First Name"));
            var second = await DatabaseInitializer.InitializeAsync(Configuration(connectionString, identityKey, "Updated Name"));

            Assert.Equal(first.Id, second.Id);
            Assert.Equal("Updated Name", second.DisplayName);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "DELETE FROM users WHERE trusted_lan_identity_key = @identity_key",
                connection);
            command.Parameters.AddWithValue("identity_key", identityKey);
            await command.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_RuntimeSettingsUsesConfiguredReserveWithoutProviderMetadata()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var identityKey = $"runtime-settings-initialize-{Guid.NewGuid():N}";
        var configuration = new ConfigurationBuilder()
            .AddConfiguration(Configuration(connectionString, identityKey, "Runtime Settings Initialize"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlamaCpp:ReservedCompletionTokens"] = "2048"
            })
            .Build();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var reset = new NpgsqlCommand("DROP TABLE IF EXISTS runtime_settings", connection))
        {
            await reset.ExecuteNonQueryAsync();
        }

        try
        {
            await DatabaseInitializer.InitializeAsync(configuration);

            await using var command = new NpgsqlCommand(
                "SELECT reserved_completion_tokens FROM runtime_settings WHERE singleton = TRUE",
                connection);
            Assert.Equal(2048, (int?)await command.ExecuteScalarAsync());
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand("""
                DELETE FROM users WHERE trusted_lan_identity_key = @identity_key;
                DELETE FROM runtime_settings;
                """, connection);
            cleanup.Parameters.AddWithValue("identity_key", identityKey);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_UpgradesVersion2RoleConstraintAndPreservesExistingMessage()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"upgrade_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var userId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
            {
                await createSchema.ExecuteNonQueryAsync();
            }

            await using (var version2Connection = new NpgsqlConnection(schemaConnectionString))
            {
                await version2Connection.OpenAsync();
                await using var createVersion2 = new NpgsqlCommand(Version2Sql + """
                    INSERT INTO users (id, trusted_lan_identity_key, display_name)
                    VALUES (@user_id, 'upgrade-user', 'Version 2 User');
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent_id, @user_id, 'Existing agent', 'Existing prompt');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation_id, @user_id, @agent_id, 'Existing conversation');
                    INSERT INTO messages (id, conversation_id, role, content)
                    VALUES (@message_id, @conversation_id, 'user', 'Preserve me');
                    """, version2Connection);
                createVersion2.Parameters.AddWithValue("user_id", userId);
                createVersion2.Parameters.AddWithValue("agent_id", agentId);
                createVersion2.Parameters.AddWithValue("conversation_id", conversationId);
                createVersion2.Parameters.AddWithValue("message_id", messageId);
                await createVersion2.ExecuteNonQueryAsync();
            }

            var user = await DatabaseInitializer.InitializeAsync(
                Configuration(schemaConnectionString, "upgrade-user", "Upgraded User"));
            Assert.Equal(userId, user.Id);

            await using var upgradedConnection = new NpgsqlConnection(schemaConnectionString);
            await upgradedConnection.OpenAsync();
            await using (var promptUpdate = new NpgsqlCommand(
                "UPDATE agents SET system_prompt = @prompt WHERE id = @id", upgradedConnection))
            {
                promptUpdate.Parameters.AddWithValue("id", agentId);
                var prompt = promptUpdate.Parameters.AddWithValue("prompt", new string('p', 49_152));
                Assert.Equal(1, await promptUpdate.ExecuteNonQueryAsync());
                prompt.Value = string.Concat(Enumerable.Repeat("😀", 12_288));
                Assert.Equal(1, await promptUpdate.ExecuteNonQueryAsync());
                prompt.Value = (string)prompt.Value + "a";
                var error = await Assert.ThrowsAsync<PostgresException>(() => promptUpdate.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("agents_system_prompt_bytes_check", error.ConstraintName);
            }

            // A database created by a release with the 32 KiB bound is widened in place at startup.
            await using (var narrowed = new NpgsqlCommand("""
                UPDATE agents SET system_prompt = 'short' WHERE id = @id;
                ALTER TABLE agents DROP CONSTRAINT agents_system_prompt_bytes_check;
                ALTER TABLE agents ADD CONSTRAINT agents_system_prompt_bytes_check CHECK (octet_length(system_prompt) <= 32768);
                """, upgradedConnection))
            {
                narrowed.Parameters.AddWithValue("id", agentId);
                await narrowed.ExecuteNonQueryAsync();
            }
            await DatabaseInitializer.InitializeAsync(
                Configuration(schemaConnectionString, "upgrade-user", "Upgraded User"));
            await using (var widened = new NpgsqlCommand(
                "UPDATE agents SET system_prompt = @prompt WHERE id = @id", upgradedConnection))
            {
                widened.Parameters.AddWithValue("id", agentId);
                var prompt = widened.Parameters.AddWithValue("prompt", new string('p', 49_152));
                Assert.Equal(1, await widened.ExecuteNonQueryAsync());
                prompt.Value = new string('p', 49_153);
                var error = await Assert.ThrowsAsync<PostgresException>(() => widened.ExecuteNonQueryAsync());
                Assert.Equal("agents_system_prompt_bytes_check", error.ConstraintName);
            }

            await using var verify = new NpgsqlCommand("""
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                VALUES (@assistant_id, @user_id, @conversation_id, 'assistant', 'Assistant works');
                INSERT INTO runs (id, owner_user_id, conversation_id, status)
                VALUES (@run_id, @user_id, @conversation_id, 'queued');
                SELECT id, role, content, owner_user_id, run_id
                FROM messages
                WHERE conversation_id = @conversation_id
                ORDER BY created_at, id;
                """, upgradedConnection);
            verify.Parameters.AddWithValue("assistant_id", Guid.NewGuid());
            verify.Parameters.AddWithValue("run_id", Guid.NewGuid());
            verify.Parameters.AddWithValue("user_id", userId);
            verify.Parameters.AddWithValue("conversation_id", conversationId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(messageId, reader.GetGuid(0));
            Assert.Equal("user", reader.GetString(1));
            Assert.Equal("Preserve me", reader.GetString(2));
            Assert.Equal(userId, reader.GetGuid(3));
            Assert.True(reader.IsDBNull(4));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("assistant", reader.GetString(1));
            Assert.Equal("Assistant works", reader.GetString(2));
            Assert.Equal(userId, reader.GetGuid(3));
            Assert.True(reader.IsDBNull(4));
            Assert.False(await reader.ReadAsync());
            await reader.DisposeAsync();

            await using (var insertBoundaryContent = new NpgsqlCommand("""
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                VALUES (@id, @user_id, @conversation_id, 'assistant', repeat('¢', 524288))
                RETURNING octet_length(content), char_length(content);
                """, upgradedConnection))
            {
                insertBoundaryContent.Parameters.AddWithValue("id", Guid.NewGuid());
                insertBoundaryContent.Parameters.AddWithValue("user_id", userId);
                insertBoundaryContent.Parameters.AddWithValue("conversation_id", conversationId);
                await using var boundary = await insertBoundaryContent.ExecuteReaderAsync();
                Assert.True(await boundary.ReadAsync());
                Assert.Equal(1_048_576, boundary.GetInt32(0));
                Assert.Equal(524_288, boundary.GetInt32(1));
            }

            await using (var insertExcessiveContent = new NpgsqlCommand("""
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                VALUES (@id, @user_id, @conversation_id, 'assistant', repeat('¢', 524288) || 'x');
                """, upgradedConnection))
            {
                insertExcessiveContent.Parameters.AddWithValue("id", Guid.NewGuid());
                insertExcessiveContent.Parameters.AddWithValue("user_id", userId);
                insertExcessiveContent.Parameters.AddWithValue("conversation_id", conversationId);
                var excessive = await Assert.ThrowsAsync<PostgresException>(
                    () => insertExcessiveContent.ExecuteNonQueryAsync());
                Assert.Equal("messages_content_check", excessive.ConstraintName);
            }

            await using var ownerColumnVerify = new NpgsqlCommand("""
                SELECT is_nullable
                FROM information_schema.columns
                WHERE table_schema = current_schema()
                  AND table_name = 'messages'
                  AND column_name = 'owner_user_id';
                """, upgradedConnection);
            Assert.Equal("NO", (string)(await ownerColumnVerify.ExecuteScalarAsync())!);

            await using var schemaVerify = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.tables
                    WHERE table_schema = current_schema()
                      AND table_name = 'tool_executions'
                );
                """, upgradedConnection);
            Assert.True((bool)(await schemaVerify.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_BackfillsLegacyRunTranscriptWithoutSequenceCollisions()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"run_sequence_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(schemaConnectionString, "run-sequence-user", "Run Sequence User");
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var userMessageId = Guid.NewGuid();
        var assistantMessageId = Guid.NewGuid();
        var firstToolId = Guid.NewGuid();
        var secondToolId = Guid.NewGuid();

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            var user = await DatabaseInitializer.InitializeAsync(configuration);
            await using (var legacyConnection = new NpgsqlConnection(schemaConnectionString))
            {
                await legacyConnection.OpenAsync();
                await using var seedLegacyRows = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent_id, @user_id, 'Existing agent', 'Existing prompt');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation_id, @user_id, @agent_id, 'Existing conversation');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run_id, @user_id, @conversation_id, 'succeeded');
                    ALTER TABLE messages DROP COLUMN run_sequence CASCADE;
                    ALTER TABLE tool_executions DROP COLUMN run_sequence CASCADE;
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, role, content)
                    VALUES
                        (@user_message_id, @user_id, @conversation_id, @run_id, 'user', 'Existing request'),
                        (@assistant_message_id, @user_id, @conversation_id, @run_id, 'assistant', 'Existing result');
                    INSERT INTO tool_executions (
                        id, owner_user_id, agent_id, conversation_id, run_id, sequence,
                        provider_call_id, command, status, exit_code, started_at, completed_at)
                    VALUES
                        (@first_tool_id, @user_id, @agent_id, @conversation_id, @run_id, 1,
                         'legacy-call-1', 'first', 'succeeded', 0,
                         TIMESTAMPTZ '2026-01-01 00:00:00+00', TIMESTAMPTZ '2026-01-01 00:00:00+00'),
                        (@second_tool_id, @user_id, @agent_id, @conversation_id, @run_id, 2,
                         'legacy-call-2', 'second', 'succeeded', 0,
                         TIMESTAMPTZ '2026-01-01 00:00:00+00', TIMESTAMPTZ '2026-01-01 00:00:00+00');
                    """, legacyConnection);
                seedLegacyRows.Parameters.AddWithValue("agent_id", agentId);
                seedLegacyRows.Parameters.AddWithValue("user_id", user.Id);
                seedLegacyRows.Parameters.AddWithValue("conversation_id", conversationId);
                seedLegacyRows.Parameters.AddWithValue("run_id", runId);
                seedLegacyRows.Parameters.AddWithValue("user_message_id", userMessageId);
                seedLegacyRows.Parameters.AddWithValue("assistant_message_id", assistantMessageId);
                seedLegacyRows.Parameters.AddWithValue("first_tool_id", firstToolId);
                seedLegacyRows.Parameters.AddWithValue("second_tool_id", secondToolId);
                await seedLegacyRows.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(configuration);
            await DatabaseInitializer.InitializeAsync(configuration);

            await using var upgradedConnection = new NpgsqlConnection(schemaConnectionString);
            await upgradedConnection.OpenAsync();
            await using var verify = new NpgsqlCommand("""
                SELECT kind, run_sequence, value
                FROM (
                    SELECT 'message' AS kind, run_sequence, content AS value
                    FROM messages
                    WHERE run_id = @run_id
                    UNION ALL
                    SELECT 'tool' AS kind, run_sequence, command AS value
                    FROM tool_executions
                    WHERE run_id = @run_id
                ) transcript
                ORDER BY run_sequence, kind, value;
                """, upgradedConnection);
            verify.Parameters.AddWithValue("run_id", runId);
            await using var reader = await verify.ExecuteReaderAsync();
            var transcript = new List<(string Kind, int Sequence, string Value)>();
            while (await reader.ReadAsync())
                transcript.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));

            Assert.Equal(
                [
                    ("message", 0, "Existing request"),
                    ("tool", 1, "first"),
                    ("tool", 2, "second"),
                    ("message", 3, "Existing result")
                ],
                transcript);
            Assert.Equal(transcript.Count, transcript.Select(item => item.Sequence).Distinct().Count());
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_ValidatesCanonicalNotValidChecksAndPreservesUnrelatedChecks()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"not_valid_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(schemaConnectionString, "not-valid-user", "Not Valid User");

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            await DatabaseInitializer.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var replaceChecks = new NpgsqlCommand("""
                ALTER TABLE messages DROP CONSTRAINT messages_role_check;
                ALTER TABLE messages ADD CONSTRAINT messages_role_check
                    CHECK (role IN ('user', 'assistant')) NOT VALID;
                ALTER TABLE messages ADD CONSTRAINT operator_messages_role_policy
                    CHECK (role <> 'operator_reserved');
                ALTER TABLE runs DROP CONSTRAINT runs_status_check;
                ALTER TABLE runs ADD CONSTRAINT runs_status_check
                    CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'cancelled')) NOT VALID;
                ALTER TABLE runs ADD CONSTRAINT operator_runs_status_policy
                    CHECK (status <> 'operator_reserved');
                """, connection))
                await replaceChecks.ExecuteNonQueryAsync();

            await DatabaseInitializer.InitializeAsync(configuration);

            await using var verify = new NpgsqlCommand("""
                SELECT conname, convalidated
                FROM pg_constraint
                WHERE conrelid IN ('messages'::regclass, 'runs'::regclass)
                  AND conname IN (
                    'messages_role_check', 'runs_status_check',
                    'operator_messages_role_policy', 'operator_runs_status_policy')
                ORDER BY conname;
                """, connection);
            await using var reader = await verify.ExecuteReaderAsync();
            var checks = new Dictionary<string, bool>();
            while (await reader.ReadAsync()) checks.Add(reader.GetString(0), reader.GetBoolean(1));

            Assert.Equal(4, checks.Count);
            Assert.All(checks, check => Assert.True(check.Value, check.Key));
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_FailsAndRollsBackWhenNotValidCanonicalCheckHasLegacyOutOfDomainRow()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"invalid_legacy_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(schemaConnectionString, "legacy-user", "Legacy User");
        var userId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            await DatabaseInitializer.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var seedLegacyRow = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent_id, @user_id, 'Legacy agent', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation_id, @user_id, @agent_id, 'Legacy conversation');
                ALTER TABLE messages DROP CONSTRAINT messages_role_check;
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                VALUES (gen_random_uuid(), @user_id, @conversation_id, 'legacy-system', 'Legacy row');
                ALTER TABLE messages ADD CONSTRAINT messages_role_check
                    CHECK (role IN ('user', 'assistant')) NOT VALID;
                """, connection))
            {
                seedLegacyRow.Parameters.AddWithValue("agent_id", agentId);
                seedLegacyRow.Parameters.AddWithValue("user_id", userId);
                seedLegacyRow.Parameters.AddWithValue("conversation_id", conversationId);
                await using var lookupUser = new NpgsqlCommand(
                    "SELECT id FROM users WHERE trusted_lan_identity_key = 'legacy-user'", connection);
                userId = (Guid)(await lookupUser.ExecuteScalarAsync())!;
                seedLegacyRow.Parameters["user_id"].Value = userId;
                await seedLegacyRow.ExecuteNonQueryAsync();
            }

            var exception = await Assert.ThrowsAsync<PostgresException>(
                () => DatabaseInitializer.InitializeAsync(configuration));
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
            Assert.Equal("messages_role_check", exception.ConstraintName);

            await using var verify = new NpgsqlCommand("""
                SELECT convalidated
                FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND conname = 'messages_role_check';
                """, connection);
            Assert.False((bool)(await verify.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_PreservesUnrelatedChecksAndIsStructurallyIdempotent()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"initializer_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(schemaConnectionString, "initializer-user", "Initializer User");

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            await DatabaseInitializer.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var addUnrelatedChecks = new NpgsqlCommand("""
                ALTER TABLE messages ADD CONSTRAINT operator_messages_role_policy
                    CHECK (role <> 'operator_reserved');
                ALTER TABLE runs ADD CONSTRAINT operator_runs_status_policy
                    CHECK (status <> 'operator_reserved');

                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_check
                    CHECK ((status = 'running') = (completed_at IS NULL));
                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_check1
                    CHECK ((status = 'malformed_arguments') = (command IS NULL));
                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_check2
                    CHECK (status = 'running' OR completed_at >= started_at);
                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_check3
                    CHECK (sequence < 1000000000);

                ALTER TABLE messages DROP CONSTRAINT messages_run_identity_fkey;
                ALTER TABLE messages DROP CONSTRAINT messages_owner_conversation_fkey;
                ALTER TABLE messages DROP CONSTRAINT messages_run_role_check;
                ALTER TABLE messages ADD CONSTRAINT messages_owner_conversation_fkey
                    FOREIGN KEY (conversation_id) REFERENCES conversations (id);
                ALTER TABLE messages ADD CONSTRAINT messages_run_role_check
                    CHECK (run_id IS NULL OR role = 'user');
                ALTER TABLE messages ADD CONSTRAINT messages_run_identity_fkey
                    FOREIGN KEY (run_id) REFERENCES runs (id);
                """, connection))
                await addUnrelatedChecks.ExecuteNonQueryAsync();

            var collidingCheckOid = await ReadConstraintOid(
                connection, "tool_executions", "tool_executions_check3");

            await DatabaseInitializer.InitializeAsync(configuration);
            var before = await ReadInitializerStructure(connection);
            await DatabaseInitializer.InitializeAsync(configuration);
            var after = await ReadInitializerStructure(connection);

            Assert.Equal(before, after);
            Assert.Contains(before, item => item.Name == "operator_messages_role_policy");
            Assert.Contains(before, item => item.Name == "operator_runs_status_policy");
            Assert.DoesNotContain(before, item => item.Name is "tool_executions_check"
                                                        or "tool_executions_check1"
                                                        or "tool_executions_check2");
            Assert.Contains(before, item => item.Name == "tool_executions_check3"
                                               && item.ObjectId == collidingCheckOid
                                               && item.Definition.Contains(
                                                   "sequence < 1000000000",
                                                   StringComparison.Ordinal));
            Assert.Single(before, item => item.Name == "messages_role_check");
            Assert.Single(before, item => item.Name == "runs_status_check");
            Assert.Contains(before, item => item.Name == "messages_owner_conversation_fkey"
                                               && item.Definition.Contains(
                                                   "FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE",
                                                   StringComparison.Ordinal));
            Assert.Contains(before, item => item.Name == "messages_run_role_check"
                                               && item.Definition.Contains(
                                                   "CHECK (((run_id IS NULL) OR (role = ANY (ARRAY['user'::text, 'assistant'::text]))))",
                                                   StringComparison.Ordinal));
            Assert.Contains(before, item => item.Name == "messages_run_identity_fkey"
                                               && item.Definition.Contains(
                                                   "FOREIGN KEY (run_id, owner_user_id, conversation_id) REFERENCES runs(id, owner_user_id, conversation_id) ON DELETE CASCADE",
                                                   StringComparison.Ordinal));
            Assert.Contains(before, item => item.Name == "messages_run_user_idx"
                                               && item.Definition.Contains("UNIQUE", StringComparison.Ordinal)
                                               && item.Definition.Contains("WHERE ((run_id IS NOT NULL) AND (role = 'user'::text))", StringComparison.Ordinal));
            Assert.DoesNotContain(before, item => item.Name == "tool_executions_owner_run_order_idx");
            Assert.Contains(before, item => item.Name == "tool_executions_run_id_sequence_key"
                                               && item.Definition.Contains("UNIQUE (run_id, sequence)", StringComparison.Ordinal));
            var toolChecks = before
                .Where(item => item.Kind == "constraint"
                               && item.Name.StartsWith("tool_executions_", StringComparison.Ordinal)
                               && item.Definition.StartsWith("CHECK ", StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(
                [
                    "tool_executions_check3",
                    "tool_executions_command_check",
                    "tool_executions_command_status_check",
                    "tool_executions_error_check",
                    "tool_executions_error_terminal_status_check",
                    "tool_executions_exit_code_terminal_status_check",
                    "tool_executions_failed_exit_nonzero_check",
                    "tool_executions_lifecycle_times_check",
                    "tool_executions_provider_arguments_json_check",
                    "tool_executions_provider_call_id_check",
                    "tool_executions_provider_correction_check",
                    "tool_executions_provider_pair_summary_check",
                    "tool_executions_provider_payload_check",
                    "tool_executions_provider_result_content_check",
                    "tool_executions_provider_result_lifecycle_check",
                    "tool_executions_provider_summary_lifecycle_check",
                    "tool_executions_provider_tool_name_check",
                    "tool_executions_run_sequence_check",
                    "tool_executions_sequence_check",
                    "tool_executions_status_check",
                    "tool_executions_stderr_check",
                    "tool_executions_stdout_check",
                    "tool_executions_succeeded_exit_zero_check"
                ],
                toolChecks.Select(item => item.Name));
            Assert.All(toolChecks, item => Assert.NotNull(item.ObjectId));
            Assert.Contains(toolChecks, item => item.Name == "tool_executions_command_check"
                                                && item.Definition.Contains(
                                                    "char_length(command) <= 16384",
                                                    StringComparison.Ordinal));
            Assert.Contains(toolChecks, item => item.Name == "tool_executions_status_check"
                                                && item.Definition.Contains("'pending'::text", StringComparison.Ordinal)
                                                && item.Definition.Contains("'running'::text", StringComparison.Ordinal)
                                                && item.Definition.Contains("'succeeded'::text", StringComparison.Ordinal));
            Assert.Contains(toolChecks, item => item.Name == "tool_executions_lifecycle_times_check"
                                                && item.Definition.Contains(
                                                    "started_at IS NULL) AND (completed_at IS NULL)",
                                                    StringComparison.Ordinal)
                                                && item.Definition.Contains(
                                                    "completed_at >= COALESCE(started_at, requested_at)",
                                                    StringComparison.Ordinal));
            Assert.Contains(toolChecks, item => item.Name == "tool_executions_error_terminal_status_check"
                                                && item.Definition.Contains("'timed_out'::text", StringComparison.Ordinal)
                                                && item.Definition.Contains("error IS NOT NULL", StringComparison.Ordinal)
                                                && item.Definition.Contains("error IS NULL", StringComparison.Ordinal));
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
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
    public async Task Initialize_ReconcilesMalformedReasoningMessagesStructure()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"reasoning_reconcile_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(
            schemaConnectionString, "reasoning-reconcile-user", "Reasoning Reconcile User");

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            var owner = await DatabaseInitializer.InitializeAsync(configuration);
            var other = await DatabaseInitializer.InitializeAsync(Configuration(
                schemaConnectionString, "reasoning-reconcile-other", "Other User"));
            var ownerAgentId = Guid.NewGuid();
            var otherAgentId = Guid.NewGuid();
            var ownerConversationId = Guid.NewGuid();
            var otherConversationId = Guid.NewGuid();
            var ownerRunId = Guid.NewGuid();
            var otherRunId = Guid.NewGuid();

            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var createMalformedTable = new NpgsqlCommand("""
                DROP TABLE reasoning_messages;
                CREATE TABLE reasoning_messages (
                    id uuid,
                    owner_user_id uuid,
                    conversation_id uuid,
                    run_id uuid,
                    run_sequence integer CONSTRAINT reasoning_messages_run_sequence_check
                        CHECK (run_sequence >= -100),
                    content text CONSTRAINT reasoning_messages_content_check
                        CHECK (char_length(content) <= 100000),
                    created_at timestamp with time zone,
                    CONSTRAINT reasoning_messages_pkey PRIMARY KEY (run_id),
                    CONSTRAINT reasoning_messages_owner_user_fkey
                        FOREIGN KEY (owner_user_id) REFERENCES users (id),
                    CONSTRAINT reasoning_messages_owner_conversation_fkey
                        FOREIGN KEY (conversation_id) REFERENCES conversations (id),
                    CONSTRAINT reasoning_messages_run_identity_fkey
                        FOREIGN KEY (run_id) REFERENCES runs (id),
                    CONSTRAINT reasoning_messages_run_id_run_sequence_key UNIQUE (run_sequence)
                );
                CREATE INDEX reasoning_messages_conversation_order_idx
                    ON reasoning_messages (created_at, conversation_id);

                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES
                    (@owner_agent_id, @owner_id, 'Owner agent', ''),
                    (@other_agent_id, @other_id, 'Other agent', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES
                    (@owner_conversation_id, @owner_id, @owner_agent_id, 'Owner conversation'),
                    (@other_conversation_id, @other_id, @other_agent_id, 'Other conversation');
                INSERT INTO runs (id, owner_user_id, conversation_id, status)
                VALUES
                    (@owner_run_id, @owner_id, @owner_conversation_id, 'succeeded'),
                    (@other_run_id, @other_id, @other_conversation_id, 'succeeded');
                """, connection))
            {
                createMalformedTable.Parameters.AddWithValue("owner_agent_id", ownerAgentId);
                createMalformedTable.Parameters.AddWithValue("other_agent_id", otherAgentId);
                createMalformedTable.Parameters.AddWithValue("owner_id", owner.Id);
                createMalformedTable.Parameters.AddWithValue("other_id", other.Id);
                createMalformedTable.Parameters.AddWithValue("owner_conversation_id", ownerConversationId);
                createMalformedTable.Parameters.AddWithValue("other_conversation_id", otherConversationId);
                createMalformedTable.Parameters.AddWithValue("owner_run_id", ownerRunId);
                createMalformedTable.Parameters.AddWithValue("other_run_id", otherRunId);
                await createMalformedTable.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(configuration);
            await DatabaseInitializer.InitializeAsync(configuration);

            var reasoningId = Guid.NewGuid();
            await using (var insertValid = new NpgsqlCommand("""
                INSERT INTO reasoning_messages (
                    id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @conversation_id, @run_id, 1, 'Durable reasoning');
                """, connection))
            {
                insertValid.Parameters.AddWithValue("id", reasoningId);
                insertValid.Parameters.AddWithValue("owner_id", owner.Id);
                insertValid.Parameters.AddWithValue("conversation_id", ownerConversationId);
                insertValid.Parameters.AddWithValue("run_id", ownerRunId);
                await insertValid.ExecuteNonQueryAsync();
            }

            async Task<PostgresException> Reject(string sql, params (string Name, object Value)[] parameters)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
                return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            }

            var negativeSequence = await Reject("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @conversation_id, @run_id, -1, 'Invalid sequence')
                """,
                ("id", Guid.NewGuid()), ("owner_id", owner.Id),
                ("conversation_id", ownerConversationId), ("run_id", ownerRunId));
            Assert.Equal("reasoning_messages_run_sequence_check", negativeSequence.ConstraintName);

            var emptyContent = await Reject("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @conversation_id, @run_id, 2, '')
                """,
                ("id", Guid.NewGuid()), ("owner_id", owner.Id),
                ("conversation_id", ownerConversationId), ("run_id", ownerRunId));
            Assert.Equal("reasoning_messages_content_check", emptyContent.ConstraintName);

            await using (var insertBoundaryContent = new NpgsqlCommand("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @conversation_id, @run_id, 2, repeat('¢', 524288))
                RETURNING octet_length(content), char_length(content)
                """, connection))
            {
                insertBoundaryContent.Parameters.AddWithValue("id", Guid.NewGuid());
                insertBoundaryContent.Parameters.AddWithValue("owner_id", owner.Id);
                insertBoundaryContent.Parameters.AddWithValue("conversation_id", ownerConversationId);
                insertBoundaryContent.Parameters.AddWithValue("run_id", ownerRunId);
                await using var boundary = await insertBoundaryContent.ExecuteReaderAsync();
                Assert.True(await boundary.ReadAsync());
                Assert.Equal(1_048_576, boundary.GetInt32(0));
                Assert.Equal(524_288, boundary.GetInt32(1));
            }

            var excessiveContent = await Reject("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @conversation_id, @run_id, 3, repeat('¢', 524288) || 'x')
                """,
                ("id", Guid.NewGuid()), ("owner_id", owner.Id),
                ("conversation_id", ownerConversationId), ("run_id", ownerRunId));
            Assert.Equal("reasoning_messages_content_check", excessiveContent.ConstraintName);

            var wrongOwner = await Reject("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @other_id, @owner_conversation_id, @owner_run_id, 3, 'Wrong owner')
                """,
                ("id", Guid.NewGuid()), ("other_id", other.Id),
                ("owner_conversation_id", ownerConversationId), ("owner_run_id", ownerRunId));
            Assert.Contains(
                wrongOwner.ConstraintName,
                new[] { "reasoning_messages_owner_conversation_fkey", "reasoning_messages_run_identity_fkey" });

            var wrongRun = await Reject("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @owner_conversation_id, @other_run_id, 2, 'Wrong run')
                """,
                ("id", Guid.NewGuid()), ("owner_id", owner.Id),
                ("owner_conversation_id", ownerConversationId), ("other_run_id", otherRunId));
            Assert.Equal("reasoning_messages_run_identity_fkey", wrongRun.ConstraintName);

            var duplicateSequence = await Reject("""
                INSERT INTO reasoning_messages
                    (id, owner_user_id, conversation_id, run_id, run_sequence, content)
                VALUES (@id, @owner_id, @conversation_id, @run_id, 1, 'Duplicate sequence')
                """,
                ("id", Guid.NewGuid()), ("owner_id", owner.Id),
                ("conversation_id", ownerConversationId), ("run_id", ownerRunId));
            Assert.Equal("reasoning_messages_run_id_run_sequence_key", duplicateSequence.ConstraintName);

            await using var verifyStructure = new NpgsqlCommand("""
                SELECT indexdef
                FROM pg_indexes
                WHERE schemaname = current_schema()
                  AND tablename = 'reasoning_messages'
                  AND indexname = 'reasoning_messages_conversation_order_idx';
                """, connection);
            Assert.Contains(
                "(conversation_id, created_at, id)",
                (string)(await verifyStructure.ExecuteScalarAsync())!,
                StringComparison.Ordinal);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_ToolCommandLimitMatchesExecContractForFreshAndMigratedSchemas()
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

            var owner = await DatabaseInitializer.InitializeAsync(configuration);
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

            await using (var removeFreshBoundary = new NpgsqlCommand(
                "DELETE FROM tool_executions WHERE run_id = @run", connection))
            {
                removeFreshBoundary.Parameters.AddWithValue("run", runId);
                await removeFreshBoundary.ExecuteNonQueryAsync();
            }

            await using (var restoreLegacyLimit = new NpgsqlCommand("""
                ALTER TABLE tool_executions DROP CONSTRAINT tool_executions_command_check;
                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_command_check CHECK (
                    command IS NULL OR
                    (btrim(command) <> '' AND char_length(command) <= 8192));
                """, connection))
                await restoreLegacyLimit.ExecuteNonQueryAsync();

            await DatabaseInitializer.InitializeAsync(configuration);
            await DatabaseInitializer.InitializeAsync(configuration);
            await PersistToolLifecycle(connection, owner.Id, agentId, conversationId, runId,
                Guid.NewGuid(), "migrated-limit", acceptedCommand, sequence: 2);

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
    public async Task Initialize_BackfillsLegacyExecTimeoutFromDurableSettingsOnceAndEnforcesBounds()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"exec_timeout_{Guid.NewGuid():N}";
        var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema
        }.ConnectionString;
        var configuration = Configuration(
            schemaConnectionString, "exec-timeout-user", "Exec Timeout User");
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var toolId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand(
                $"CREATE SCHEMA {schema}", administrativeConnection))
                await createSchema.ExecuteNonQueryAsync();

            var owner = await DatabaseInitializer.InitializeAsync(configuration);
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using (var seedLegacyJob = new NpgsqlCommand("""
                UPDATE runtime_settings
                SET background_exec_timeout_seconds = 4321;
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Exec agent', 'Exec prompt');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Exec conversation');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), clock_timestamp());
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, stdout, stderr, exit_code,
                    requested_at, started_at, completed_at)
                VALUES (
                    @tool, @owner, @agent, @conversation, @run, 1, 1,
                    'legacy-exec-job', 'printf legacy', 'succeeded', '', '', 0,
                    clock_timestamp(), clock_timestamp(), clock_timestamp());
                INSERT INTO exec_jobs (
                    id, owner_user_id, agent_id, conversation_id, originating_run_id,
                    tool_execution_id, command, status, created_at, started_at, completed_at,
                    exit_code)
                VALUES (
                    @job, @owner, @agent, @conversation, @run,
                    @tool, 'printf legacy', 'succeeded', clock_timestamp(), clock_timestamp(),
                    clock_timestamp(), 0);
                ALTER TABLE exec_jobs DROP CONSTRAINT exec_jobs_timeout_seconds_check;
                ALTER TABLE exec_jobs DROP CONSTRAINT exec_jobs_timeout_policy_check;
                ALTER TABLE exec_jobs DROP COLUMN timeout_seconds;
                ALTER TABLE exec_jobs DROP COLUMN timeout_policy;
                ALTER TABLE exec_jobs DROP COLUMN steer_on_complete;
                """, connection))
            {
                seedLegacyJob.Parameters.AddWithValue("agent", agentId);
                seedLegacyJob.Parameters.AddWithValue("owner", owner.Id);
                seedLegacyJob.Parameters.AddWithValue("conversation", conversationId);
                seedLegacyJob.Parameters.AddWithValue("run", runId);
                seedLegacyJob.Parameters.AddWithValue("tool", toolId);
                seedLegacyJob.Parameters.AddWithValue("job", jobId);
                await seedLegacyJob.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(configuration);

            await using (var verifyBackfill = new NpgsqlCommand("""
                SELECT timeout_policy, timeout_seconds, status, exit_code,
                       steer_on_complete
                FROM exec_jobs WHERE id = @job;
                """, connection))
            {
                verifyBackfill.Parameters.AddWithValue("job", jobId);
                await using var reader = await verifyBackfill.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("default", reader.GetString(0));
                Assert.Equal(4321, reader.GetInt32(1));
                Assert.Equal("succeeded", reader.GetString(2));
                Assert.Equal(0, reader.GetInt32(3));
                Assert.False(reader.GetBoolean(4));
            }

            await using (var changeDurableSetting = new NpgsqlCommand("""
                UPDATE runtime_settings
                SET background_exec_timeout_seconds = 7654;
                """, connection))
                await changeDurableSetting.ExecuteNonQueryAsync();

            await DatabaseInitializer.InitializeAsync(configuration);
            Assert.Equal(4321, await ScalarInt(connection,
                "SELECT timeout_seconds FROM exec_jobs WHERE id = @id", jobId));

            await AssertExecJobTimeoutRejected(connection, owner.Id, agentId, conversationId,
                runId, 0, "default");
            await AssertExecJobTimeoutRejected(connection, owner.Id, agentId, conversationId,
                runId, 604801, "override");
            await AssertExecJobTimeoutRejected(connection, owner.Id, agentId, conversationId,
                runId, 1, "unlimited");
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Initialize_ToolOutputByteLimitsMatchExecContractForFreshAndMigratedSchemas()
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

            var owner = await DatabaseInitializer.InitializeAsync(configuration);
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

            await using (var removeFreshBoundary = new NpgsqlCommand(
                "DELETE FROM tool_executions WHERE run_id = @run", connection))
            {
                removeFreshBoundary.Parameters.AddWithValue("run", runId);
                await removeFreshBoundary.ExecuteNonQueryAsync();
            }

            await using (var restoreLegacyLimits = new NpgsqlCommand("""
                ALTER TABLE tool_executions DROP CONSTRAINT tool_executions_stdout_check;
                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_stdout_check
                    CHECK (char_length(stdout) <= 70000);
                ALTER TABLE tool_executions DROP CONSTRAINT tool_executions_stderr_check;
                ALTER TABLE tool_executions ADD CONSTRAINT tool_executions_stderr_check
                    CHECK (char_length(stderr) <= 70000);
                """, connection))
                await restoreLegacyLimits.ExecuteNonQueryAsync();

            var missingProviderResultId = Guid.NewGuid();
            var exactProviderResultId = Guid.NewGuid();
            var legacyStdoutWithoutProviderResult =
                new string('¢', 32_751) + new string('€', 12);
            var legacyStdoutWithProviderResult =
                new string('€', 21_850) + new string('x', 10);
            var legacyStderr = new string('界', 21_850);
            Assert.InRange(Encoding.UTF8.GetByteCount(legacyStdoutWithoutProviderResult),
                ExecTool.MaxOutputBytes + 1, 70_000);
            Assert.InRange(Encoding.UTF8.GetByteCount(legacyStdoutWithProviderResult),
                ExecTool.MaxOutputBytes + 1, 70_000);
            Assert.InRange(Encoding.UTF8.GetByteCount(legacyStderr),
                ExecTool.MaxOutputBytes + 1, 70_000);
            await using (var seedLegacyRows = new NpgsqlCommand("""
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, stdout, stderr, exit_code,
                    provider_result_content, requested_at, started_at, completed_at)
                VALUES
                    (@missing_id, @owner, @agent, @conversation, @run, 4, 4,
                     'legacy-missing-provider-result', 'legacy command', 'succeeded',
                     @missing_stdout, @legacy_stderr, 0, NULL,
                     clock_timestamp(), clock_timestamp(), clock_timestamp()),
                    (@exact_id, @owner, @agent, @conversation, @run, 5, 5,
                     'legacy-exact-provider-result', 'legacy command', 'succeeded',
                     @exact_stdout, '', 0, @exact_stdout,
                     clock_timestamp(), clock_timestamp(), clock_timestamp());
                """, connection))
            {
                seedLegacyRows.Parameters.AddWithValue("missing_id", missingProviderResultId);
                seedLegacyRows.Parameters.AddWithValue("exact_id", exactProviderResultId);
                seedLegacyRows.Parameters.AddWithValue("owner", owner.Id);
                seedLegacyRows.Parameters.AddWithValue("agent", agentId);
                seedLegacyRows.Parameters.AddWithValue("conversation", conversationId);
                seedLegacyRows.Parameters.AddWithValue("run", runId);
                seedLegacyRows.Parameters.AddWithValue(
                    "missing_stdout", legacyStdoutWithoutProviderResult);
                seedLegacyRows.Parameters.AddWithValue("legacy_stderr", legacyStderr);
                seedLegacyRows.Parameters.AddWithValue("exact_stdout", legacyStdoutWithProviderResult);
                await seedLegacyRows.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(configuration);
            var afterFirstMigration = await ReadLegacyToolOutputs(
                connection, missingProviderResultId, exactProviderResultId);
            await DatabaseInitializer.InitializeAsync(configuration);
            var afterSecondMigration = await ReadLegacyToolOutputs(
                connection, missingProviderResultId, exactProviderResultId);
            Assert.Equal(afterFirstMigration, afterSecondMigration);

            Assert.Equal(legacyStdoutWithoutProviderResult,
                afterFirstMigration.MissingProviderResultContent);
            Assert.Equal(legacyStdoutWithProviderResult,
                afterFirstMigration.ExactProviderResultContent);
            AssertBoundedLegacyPreview(afterFirstMigration.MissingStdout);
            AssertBoundedLegacyPreview(afterFirstMigration.MissingStderr);
            AssertBoundedLegacyPreview(afterFirstMigration.ExactStdout);
            Assert.Equal("", afterFirstMigration.ExactStderr);
            await AssertToolOutputLimits(
                connection, owner.Id, agentId, conversationId, runId, acceptedOutput, "migrated", 6);
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static void AssertBoundedLegacyPreview(string preview)
    {
        Assert.InRange(Encoding.UTF8.GetByteCount(preview),
            ExecTool.MaxOutputBytes - 3, ExecTool.MaxOutputBytes);
        Assert.EndsWith(DatabaseInitializer.LegacyToolOutputPreviewMarker, preview,
            StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', preview);
    }

    private static async Task<LegacyToolOutputs> ReadLegacyToolOutputs(
        NpgsqlConnection connection,
        Guid missingProviderResultId,
        Guid exactProviderResultId)
    {
        await using var command = new NpgsqlCommand("""
            SELECT missing.stdout, missing.stderr, missing.provider_result_content,
                   exact.stdout, exact.stderr, exact.provider_result_content
            FROM tool_executions missing
            CROSS JOIN tool_executions exact
            WHERE missing.id = @missing_id AND exact.id = @exact_id;
            """, connection);
        command.Parameters.AddWithValue("missing_id", missingProviderResultId);
        command.Parameters.AddWithValue("exact_id", exactProviderResultId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new LegacyToolOutputs(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5));
    }

    private sealed record LegacyToolOutputs(
        string MissingStdout,
        string MissingStderr,
        string MissingProviderResultContent,
        string ExactStdout,
        string ExactStderr,
        string ExactProviderResultContent);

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

    private static async Task<int> ScalarInt(
        NpgsqlConnection connection,
        string sql,
        Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task AssertExecJobTimeoutRejected(
        NpgsqlConnection connection,
        Guid ownerId,
        Guid agentId,
        Guid conversationId,
        Guid runId,
        int timeoutSeconds,
        string timeoutPolicy)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                provider_call_id, command, status, requested_at)
            SELECT
                @tool, @owner, @agent, @conversation, @run,
                COALESCE(MAX(sequence), 0) + 1, COALESCE(MAX(run_sequence), 0) + 1,
                @provider_call_id, 'printf rejected', 'pending', clock_timestamp()
            FROM tool_executions
            WHERE run_id = @run;
            INSERT INTO exec_jobs (
                id, owner_user_id, agent_id, conversation_id, originating_run_id,
                tool_execution_id, command, status, timeout_policy, timeout_seconds)
            VALUES (
                @id, @owner, @agent, @conversation, @run,
                @tool, 'printf rejected', 'queued', @timeout_policy, @timeout_seconds);
            """, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("tool", Guid.NewGuid());
        command.Parameters.AddWithValue("provider_call_id", $"rejected-{Guid.NewGuid():N}");
        command.Parameters.AddWithValue("timeout_policy", timeoutPolicy);
        command.Parameters.AddWithValue("timeout_seconds", timeoutSeconds);
        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => command.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        Assert.Equal("exec_jobs_timeout_seconds_check", exception.ConstraintName);
    }

    private static async Task<StructureItem[]> ReadInitializerStructure(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 'constraint', conname, pg_get_constraintdef(oid), oid::bigint
            FROM pg_constraint
            WHERE (conrelid IN ('messages'::regclass, 'runs'::regclass)
                   AND (contype = 'c'
                        OR conname IN (
                            'messages_owner_conversation_fkey',
                            'messages_run_identity_fkey')))
               OR (conrelid = 'tool_executions'::regclass
                   AND contype IN ('c', 'u'))
            UNION ALL
            SELECT 'index', indexname, indexdef, NULL::bigint
            FROM pg_indexes
            WHERE schemaname = current_schema()
              AND (tablename = 'tool_executions'
                   OR (tablename = 'messages' AND indexname = 'messages_run_user_idx'))
            ORDER BY 1, 2, 3;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<StructureItem>();
        while (await reader.ReadAsync())
            result.Add(new StructureItem(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3)));
        return result.ToArray();
    }

    private static IConfiguration Configuration(string connectionString, string identityKey, string displayName) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["TrustedLan:IdentityKey"] = identityKey,
                ["TrustedLan:DisplayName"] = displayName
            })
            .Build();

    private sealed record StructureItem(string Kind, string Name, string Definition, long? ObjectId);
}
