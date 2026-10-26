using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The per-agent step limit is part of the agent's editable fields and is copied
// onto each run when that run is admitted.
public sealed class AgentStepLimitEndpointTests
{
    [PostgreSqlFact]
    public async Task AgentsCreateUpdateAndListTheirOptionalStepLimit()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"agent-step-limit-{Guid.NewGuid():N}", "Agent Step Limit"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();

            using (var created = await client.PostAsJsonAsync("/api/agents", new { name = "Bounded", systemPrompt = "", stepLimit = 12 }))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                Assert.Equal(12, (await Body(created)).GetProperty("stepLimit").GetInt32());
            }
            Guid agentId;
            using (var unlimited = await client.PostAsJsonAsync("/api/agents", new { name = "Open", systemPrompt = "" }))
            {
                var body = await Body(unlimited);
                Assert.Equal(JsonValueKind.Null, body.GetProperty("stepLimit").ValueKind);
                agentId = body.GetProperty("id").GetGuid();
            }
            foreach (var invalid in new object[] { 0, 10_001, -1 })
            {
                using var refused = await client.PostAsJsonAsync("/api/agents", new { name = "Invalid", systemPrompt = "", stepLimit = invalid });
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                using var refusedUpdate = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Open", systemPrompt = "", stepLimit = invalid });
                Assert.Equal(HttpStatusCode.BadRequest, refusedUpdate.StatusCode);
            }

            using (var updated = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Open", systemPrompt = "", stepLimit = 3 }))
                Assert.Equal(3, (await Body(updated)).GetProperty("stepLimit").GetInt32());
            var conversation = await CreateConversationAsync(client, agentId);
            using (var turn = await client.PostAsJsonAsync($"/api/conversations/{conversation}/turns", new { content = "Go" }))
            {
                Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
                var run = (await Body(turn)).GetProperty("run");
                Assert.Equal(JsonValueKind.Null, run.GetProperty("stopReason").ValueKind);
                Assert.Equal(3, await RunStepLimitAsync(cs, run.GetProperty("id").GetGuid()));
            }

            // PUT replaces every editable field: an omitted limit is unlimited again.
            using (var cleared = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Open", systemPrompt = "" }))
                Assert.Equal(JsonValueKind.Null, (await Body(cleared)).GetProperty("stepLimit").ValueKind);
            using var list = await client.GetAsync("/api/agents");
            Assert.Equal([12, null], (await Body(list)).EnumerateArray()
                .Select(agent => agent.GetProperty("stepLimit").ValueKind == JsonValueKind.Null ? (int?)null : agent.GetProperty("stepLimit").GetInt32()));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return document.RootElement.Clone();
    }

    private static async Task<Guid> CreateConversationAsync(HttpClient client, Guid agentId)
    {
        using var response = await client.PostAsJsonAsync($"/api/agents/{agentId}/conversations", new { title = "Limited" });
        Assert.True(response.IsSuccessStatusCode);
        return (await Body(response)).GetProperty("id").GetGuid();
    }

    private static async Task<int?> RunStepLimitAsync(string cs, Guid runId)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT step_limit FROM runs WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", runId);
        return await command.ExecuteScalarAsync() is int value ? value : null;
    }
}
