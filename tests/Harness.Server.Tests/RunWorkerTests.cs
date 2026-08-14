using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LlamaCppSettingsTests
{
    [Fact]
    public void FromConfiguration_RequiresEveryConcreteSetting()
    {
        var missing = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(new ConfigurationBuilder().Build()));
        Assert.Contains("LlamaCpp:BaseUrl", missing.Message, StringComparison.Ordinal);

        var invalidUrl = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("not-a-url", "model", "30")));
        Assert.Contains("absolute HTTP", invalidUrl.Message, StringComparison.Ordinal);

        var invalidTimeout = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("http://localhost:8081", "model", "0")));
        Assert.Contains("1 to 600", invalidTimeout.Message, StringComparison.Ordinal);

        var query = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("http://localhost:8081/?key=value", "model", "30")));
        Assert.Contains("query or fragment", query.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FromConfiguration_ParsesConcreteSettings()
    {
        var settings = LlamaCppSettings.FromConfiguration(
            Configuration("http://localhost:8081/base", "local-model", "45"));

        Assert.Equal(new Uri("http://localhost:8081/base/"), settings.BaseUrl);
        Assert.Equal("local-model", settings.Model);
        Assert.Equal(TimeSpan.FromSeconds(45), settings.RequestTimeout);
    }

    private static IConfiguration Configuration(string url, string model, string timeout) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LlamaCpp:BaseUrl"] = url,
            ["LlamaCpp:Model"] = model,
            ["LlamaCpp:RequestTimeoutSeconds"] = timeout
        }).Build();
}

public sealed class RunWorkerPostgreSqlTests
{
    [Fact]
    public void AggregateContextLimit_AcceptsExactBytes_AndRejectsOneMoreMultibyteByte()
    {
        var aggregateBytes = 0;
        RunWorker.AddContextContentBytes(
            ref aggregateBytes,
            new string('a', RunWorker.MaxAggregateContextContentBytes - 2));
        RunWorker.AddContextContentBytes(ref aggregateBytes, "¢");
        Assert.Equal(RunWorker.MaxAggregateContextContentBytes, aggregateBytes);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            RunWorker.AddContextContentBytes(ref aggregateBytes, "b"));
        Assert.Equal(
            "Provider context exceeded the 1 MiB aggregate UTF-8 content limit.",
            exception.Message);
        Assert.Equal(RunWorker.MaxAggregateContextContentBytes, aggregateBytes);
    }

    [PostgreSqlFact]
    public async Task ProviderRequestContainsExactOrderedContext_AndSuccessIsAtomic()
    {
        var fixture = await CreateFixture();
        try
        {
            var requests = new List<string>();
            using var client = new HttpClient(new StubHandler(async request =>
            {
                Assert.Equal(new Uri("http://stub/prefix/v1/chat/completions"), request.RequestUri);
                requests.Add(await request.Content!.ReadAsStringAsync());
                return Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"Assistant answer"}}]}""");
            }));
            var claim = await RunWorker.ClaimAsync(fixture.ConnectionString);
            Assert.NotNull(claim);

            await RunWorker.ExecuteClaimedRunAsync(
                fixture.ConnectionString,
                new LlamaCppSettings(new Uri("http://stub/prefix/"), "test-model", TimeSpan.FromSeconds(10)),
                client,
                claim!);

            Assert.Single(requests);
            using var body = JsonDocument.Parse(requests[0]);
            Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
            Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
            Assert.Equal(
                new[]
                {
                    ("system", "Exact system prompt"),
                    ("user", "First user"),
                    ("assistant", "Earlier assistant"),
                    ("user", "Second user")
                },
                body.RootElement.GetProperty("messages").EnumerateArray()
                    .Select(item => (item.GetProperty("role").GetString()!, item.GetProperty("content").GetString()!))
                    .ToArray());

            var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
            Assert.Equal("succeeded", state.Status);
            Assert.Equal(new[] { "First user", "Earlier assistant", "Second user", "Assistant answer" }, state.Messages);
            Assert.Equal(2, state.AssistantCount);
        }
        finally
        {
            await FeatureEndpointTests.DeleteUsersForTests(fixture.ConnectionString, fixture.UserId);
        }
    }

    [PostgreSqlFact]
    public async Task ProviderFailurePersistsFailureWithoutAssistantMessage()
    {
        var fixture = await CreateFixture();
        try
        {
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":null}}]}"""))));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunWorker.ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    client,
                    claim));
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.Id, exception.Message);

            var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
            Assert.Equal("failed", state.Status);
            Assert.Equal(1, state.AssistantCount);
            Assert.DoesNotContain("Assistant answer", state.Messages);
        }
        finally
        {
            await FeatureEndpointTests.DeleteUsersForTests(fixture.ConnectionString, fixture.UserId);
        }
    }

    [PostgreSqlFact]
    public async Task OversizeContextPersistsFailureWithoutProviderCallOrAssistantMessage()
    {
        var fixture = await CreateFixture();
        try
        {
            await AddOversizeContext(fixture.ConnectionString, fixture.ConversationId);
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(_ =>
            {
                providerCalls++;
                return Task.FromResult(Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"unexpected"}}]}"""));
            }));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunWorker.ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    client,
                    claim));
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.Id, exception.Message);

            Assert.Equal(0, providerCalls);
            var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
            Assert.Equal("failed", state.Status);
            Assert.Equal(1, state.AssistantCount);
            Assert.DoesNotContain("unexpected", state.Messages);
            Assert.Equal(
                "Provider context exceeded the 1 MiB aggregate UTF-8 content limit.",
                await ReadRunError(fixture.ConnectionString, fixture.RunId));
        }
        finally
        {
            await FeatureEndpointTests.DeleteUsersForTests(fixture.ConnectionString, fixture.UserId);
        }
    }

    [PostgreSqlFact]
    public async Task StartupMarksOnlyRunningRowsFailed()
    {
        var fixture = await CreateFixture();
        try
        {
            await RunWorker.ClaimAsync(fixture.ConnectionString);
            await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
            var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
            Assert.Equal("failed", state.Status);
        }
        finally
        {
            await FeatureEndpointTests.DeleteUsersForTests(fixture.ConnectionString, fixture.UserId);
        }
    }

    private static async Task<Fixture> CreateFixture()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await DatabaseInitializer.InitializeAsync(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["TrustedLan:IdentityKey"] = $"worker-{Guid.NewGuid():N}",
                ["TrustedLan:DisplayName"] = "Worker User"
            }).Build());
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var sql = """
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent_id, @user_id, 'Worker', 'Exact system prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            VALUES (@conversation_id, @user_id, @agent_id, 'Conversation');
            INSERT INTO messages (id, conversation_id, role, content, created_at) VALUES
              (@message_a, @conversation_id, 'user', 'First user', '2026-01-01T00:00:01Z'),
              (@message_b, @conversation_id, 'assistant', 'Earlier assistant', '2026-01-01T00:00:02Z'),
              (@message_c, @conversation_id, 'user', 'Second user', '2026-01-01T00:00:03Z');
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run_id, @user_id, @conversation_id, 'queued');
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("user_id", user.Id);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("message_a", Guid.NewGuid());
        command.Parameters.AddWithValue("message_b", Guid.NewGuid());
        command.Parameters.AddWithValue("message_c", Guid.NewGuid());
        command.Parameters.AddWithValue("run_id", runId);
        await command.ExecuteNonQueryAsync();
        return new Fixture(connectionString, user.Id, conversationId, runId);
    }

    private static async Task<State> ReadState(string connectionString, Guid runId, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT status FROM runs WHERE id = @run_id;
            SELECT role, content FROM messages WHERE conversation_id = @conversation_id ORDER BY created_at, id;
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        var status = reader.GetString(0);
        await reader.NextResultAsync();
        var messages = new List<string>();
        var assistants = 0;
        while (await reader.ReadAsync())
        {
            if (reader.GetString(0) == "assistant") assistants++;
            messages.Add(reader.GetString(1));
        }
        return new State(status, messages.ToArray(), assistants);
    }

    private static async Task AddOversizeContext(string connectionString, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var importer = await connection.BeginBinaryImportAsync(
            "COPY messages (id, conversation_id, role, content, created_at) FROM STDIN (FORMAT BINARY)");
        for (var index = 0; index < 53; index++)
        {
            await importer.StartRowAsync();
            await importer.WriteAsync(Guid.NewGuid());
            await importer.WriteAsync(conversationId);
            await importer.WriteAsync("user");
            await importer.WriteAsync(new string('x', 20_000));
            await importer.WriteAsync(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc).AddSeconds(index));
        }
        await importer.CompleteAsync();
    }

    private static async Task<string?> ReadRunError(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT error FROM runs WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", runId);
        return (string?)await command.ExecuteScalarAsync();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) => new(statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed record Fixture(string ConnectionString, Guid UserId, Guid ConversationId, Guid RunId);
    private sealed record State(string Status, string[] Messages, int AssistantCount);
}
