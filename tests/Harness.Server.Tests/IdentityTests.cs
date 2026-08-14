using System.Net;
using System.Net.Http.Json;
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
            await using var verify = new NpgsqlCommand("""
                INSERT INTO messages (id, conversation_id, role, content)
                VALUES (@assistant_id, @conversation_id, 'assistant', 'Assistant works');
                INSERT INTO runs (id, owner_user_id, conversation_id, status)
                VALUES (@run_id, @user_id, @conversation_id, 'queued');
                SELECT id, role, content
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
            Assert.True(await reader.ReadAsync());
            Assert.Equal("assistant", reader.GetString(1));
            Assert.Equal("Assistant works", reader.GetString(2));
            Assert.False(await reader.ReadAsync());
            await reader.DisposeAsync();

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

    private static IConfiguration Configuration(string connectionString, string identityKey, string displayName) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["TrustedLan:IdentityKey"] = identityKey,
                ["TrustedLan:DisplayName"] = displayName
            })
            .Build();
}
