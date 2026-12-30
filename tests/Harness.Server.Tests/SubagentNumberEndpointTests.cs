using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Setting the user's number of subagents (SubagentNumber), on an agent and on a conversation.
public sealed class SubagentNumberEndpointTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [PostgreSqlFact]
    public async Task AnAgentHasANumberAndAConversationItsOwn()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"subagent-number-{Guid.NewGuid():N}", "Subagent Number"));
        try
        {
            await using var app = new DatabaseApplicationFactory(cs, owner);
            using var client = app.CreateClient();
            var created = await Body(await client.PostAsJsonAsync("/api/agents", new { name = "Lead", systemPrompt = "Work." }, Token));
            Assert.Equal(-1, created.GetProperty("subagentNumber").GetInt32());
            Assert.Equal(4, (await Body(await client.PostAsJsonAsync("/api/agents", new { name = "Four", systemPrompt = "", subagentNumber = 4 }, Token)))
                .GetProperty("subagentNumber").GetInt32());
            var agent = $"/api/agents/{created.GetProperty("id").GetGuid()}";
            foreach (var invalid in new[] { -2, 33 })
            {
                using var refused = await client.PutAsJsonAsync(agent, new { name = "Lead", systemPrompt = "Work.", subagentNumber = invalid }, Token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("-1 (automatic), 0 (none) or a whole number up to 32", await refused.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
            }

            var conversation = (await Body(await client.PostAsJsonAsync($"{agent}/conversations", new { title = "Task" }, Token))).GetProperty("id").GetGuid();
            await ExecuteAsync(cs, """
                UPDATE execution_scopes SET provider_continuation_id='thread-1',provider_continuation_fingerprint=repeat('a',64) WHERE conversation_id=@id
                """, conversation);
            Task<object?> Thread() => ScalarAsync(cs, "SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id=@id", conversation);
            // A native provider's session goes on after any setting but another prompt; an omitted number stays.
            Assert.Equal(3, (await Body(await client.PutAsJsonAsync(agent, new { name = "Lead", systemPrompt = "Work.", subagentNumber = 3 }, Token)))
                .GetProperty("subagentNumber").GetInt32());
            Assert.Equal(3, (await Body(await client.PutAsJsonAsync(agent, new { name = "Leader", systemPrompt = "Work.", stepLimit = 9 }, Token)))
                .GetProperty("subagentNumber").GetInt32());
            Assert.Equal("thread-1", await Thread());
            using (await client.PutAsJsonAsync(agent, new { name = "Leader", systemPrompt = "Work well." }, Token)) { }
            Assert.IsType<DBNull>(await Thread());
            Assert.Equal([4, 3], (await client.GetFromJsonAsync<JsonElement>("/api/agents", Token)).EnumerateArray()
                .Where(row => row.GetProperty("name").GetString() is "Four" or "Leader").Select(row => row.GetProperty("subagentNumber").GetInt32()));

            var path = $"/api/conversations/{conversation}/subagent-number";
            async Task<int?> Own()
            {
                using var stream = await client.GetAsync($"/api/conversations/{conversation}/events", HttpCompletionOption.ResponseHeadersRead, Token);
                using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(Token));
                return (await SseFrames.NextAsync(reader, "conversation-state", Token)).Data.TryGetProperty("subagentNumber", out var number) ? number.GetInt32() : null;
            }
            Assert.Null(await Own());
            foreach (var number in new int?[] { 0, 32, -1, null })
            {
                using var saved = await client.PutAsJsonAsync(path, new { number }, Token);
                Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
                Assert.Equal(number, await Own());
            }
            using (var invalid = await client.PutAsJsonAsync(path, new { number = 33 }, Token)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (var unknown = await client.PutAsJsonAsync($"/api/conversations/{Guid.NewGuid()}/subagent-number", new { number = 1 }, Token))
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}");
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Token), cancellationToken: Token);
            return document.RootElement.Clone();
        }
    }

    private static async Task<object?> ScalarAsync(string cs, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(Token);
    }

    private static Task ExecuteAsync(string cs, string sql, Guid id) => ScalarAsync(cs, sql, id);
}
