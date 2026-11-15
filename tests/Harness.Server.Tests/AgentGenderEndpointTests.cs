using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// An agent's gender (AgentGender, docs/api.md "agent gender"): "female", "male" or null; set on create, kept by an
// update that omits it, replaced or cleared (null) by one that sends it, and refused with a 400 otherwise.
public sealed class AgentGenderEndpointTests
{
    [PostgreSqlFact]
    public async Task AgentsCreateUpdateAndListTheirGender()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"agent-gender-{Guid.NewGuid():N}", "Agent Gender"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            Task<HttpResponseMessage> Put(Guid id, string json) =>
                client.PutAsync($"/api/agents/{id}", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

            Guid agentId;
            using (var created = await client.PostAsJsonAsync("/api/agents", new { name = "Claudia", systemPrompt = "", gender = "female" }))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var body = await Body(created);
                Assert.Equal("female", body.GetProperty("gender").GetString());
                agentId = body.GetProperty("id").GetGuid();
            }
            // Omitted or null on create: not set.
            using (var plain = await client.PostAsJsonAsync("/api/agents", new { name = "Plain", systemPrompt = "" }))
                Assert.Equal(JsonValueKind.Null, (await Body(plain)).GetProperty("gender").ValueKind);
            using (var unset = await client.PostAsJsonAsync("/api/agents", new { name = "Unset", systemPrompt = "", gender = (string?)null }))
                Assert.Equal(JsonValueKind.Null, (await Body(unset)).GetProperty("gender").ValueKind);

            foreach (var invalid in new[] { "\"Female\"", "\"she\"", "\"other\"", "\"\"", "1", "true", "[\"female\"]", "{}" })
            {
                using var refused = await client.PostAsync("/api/agents", new StringContent(
                    $$"""{"name":"Invalid","systemPrompt":"","gender":{{invalid}}}""", System.Text.Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Equal(AgentGender.Error, (await Body(refused)).GetProperty("error").GetString());
                using var refusedUpdate = await Put(agentId, $$"""{"name":"Claudia","systemPrompt":"","gender":{{invalid}}}""");
                Assert.Equal(HttpStatusCode.BadRequest, refusedUpdate.StatusCode);
            }

            // An update without gender keeps it; a value replaces it; null clears it.
            using (var kept = await Put(agentId, """{"name":"Claudia","systemPrompt":"Hi"}"""))
                Assert.Equal("female", (await Body(kept)).GetProperty("gender").GetString());
            using (var replaced = await Put(agentId, """{"name":"Claudia","systemPrompt":"Hi","gender":"male"}"""))
                Assert.Equal("male", (await Body(replaced)).GetProperty("gender").GetString());
            using (var list = await client.GetAsync("/api/agents"))
            {
                var listed = (await Body(list)).EnumerateArray().ToDictionary(agent => agent.GetProperty("name").GetString()!,
                    agent => agent.GetProperty("gender").GetString() ?? "-");
                Assert.Equal(("male", "-"), (listed["Claudia"], listed["Plain"]));
            }
            using (var cleared = await Put(agentId, """{"name":"Claudia","systemPrompt":"Hi","gender":null}"""))
                Assert.Equal(JsonValueKind.Null, (await Body(cleared)).GetProperty("gender").ValueKind);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return document.RootElement.Clone();
    }
}
