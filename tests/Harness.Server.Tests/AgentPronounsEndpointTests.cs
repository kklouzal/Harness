using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// An agent's pronouns (AgentPronouns, docs/api.md "agent pronouns"): created, kept by an update that omits them,
// replaced or cleared by one that sends them, and refused with a 400 when invalid.
public sealed class AgentPronounsEndpointTests
{
    [PostgreSqlFact]
    public async Task AgentsCreateUpdateAndListTheirPronouns()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"agent-pronouns-{Guid.NewGuid():N}", "Agent Pronouns"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();

            // Trimmed, NFC-normalized and kept in order; omitted is none.
            Guid agentId;
            using (var created = await client.PostAsJsonAsync("/api/agents", new { name = "Claudia", systemPrompt = "", pronouns = new[] { " she", "her ", "hers" } }))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var body = await Body(created);
                Assert.Equal(["she", "her", "hers"], Pronouns(body));
                agentId = body.GetProperty("id").GetGuid();
            }
            using (var plain = await client.PostAsJsonAsync("/api/agents", new { name = "Plain", systemPrompt = "" }))
                Assert.Empty(Pronouns(await Body(plain)));
            using (var accented = await client.PostAsJsonAsync("/api/agents", new { name = "Accented", systemPrompt = "", pronouns = new[] { "e\u0301l", "xem’s", "fae-r" } }))
                Assert.Equal(["\u00e9l", "xem’s", "fae-r"], Pronouns(await Body(accented)));

            foreach (var invalid in new object[]
                     {
                         new[] { "a", "b", "c", "d" }, new[] { "" }, new[] { "  " }, new[] { new string('a', 21) }, new[] { "he2" },
                         new[] { "s he" }, new[] { "he", "HE" }, new[] { "-" }, new[] { "he!" }, new string?[] { null }, "she", new[] { 1 },
                     })
            {
                using var refused = await client.PostAsJsonAsync("/api/agents", new { name = "Invalid", systemPrompt = "", pronouns = invalid });
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                using var refusedUpdate = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Claudia", systemPrompt = "", pronouns = invalid });
                Assert.Equal(HttpStatusCode.BadRequest, refusedUpdate.StatusCode);
            }
            using (var refused = await client.PostAsJsonAsync("/api/agents", new { name = "Invalid", systemPrompt = "", pronouns = new[] { "he", "HE" } }))
                Assert.Contains("at most 3 different words", (await Body(refused)).GetProperty("error").GetString(), StringComparison.Ordinal);

            // An update without pronouns (or with null) keeps them; a list replaces them; an empty list clears them.
            using (var kept = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Claudia", systemPrompt = "Hi" }))
                Assert.Equal(["she", "her", "hers"], Pronouns(await Body(kept)));
            using (var kept = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Claudia", systemPrompt = "Hi", pronouns = (string[]?)null }))
                Assert.Equal(["she", "her", "hers"], Pronouns(await Body(kept)));
            using (var replaced = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Claudia", systemPrompt = "Hi", pronouns = new[] { "they", "them" } }))
                Assert.Equal(["they", "them"], Pronouns(await Body(replaced)));
            using (var list = await client.GetAsync("/api/agents"))
            {
                var listed = (await Body(list)).EnumerateArray().ToDictionary(agent => agent.GetProperty("name").GetString()!, agent => string.Join('/', Pronouns(agent)));
                Assert.Equal(("\u00e9l/xem’s/fae-r", "they/them", ""), (listed["Accented"], listed["Claudia"], listed["Plain"]));
            }
            using (var cleared = await client.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Claudia", systemPrompt = "Hi", pronouns = Array.Empty<string>() }))
                Assert.Empty(Pronouns(await Body(cleared)));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static string[] Pronouns(JsonElement agent) => [.. agent.GetProperty("pronouns").EnumerateArray().Select(value => value.GetString()!)];

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return document.RootElement.Clone();
    }
}
