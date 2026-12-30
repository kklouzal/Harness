using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Harness.Server.Tests;

// Settings -> Runtime -> Subagents (SubagentSettings.cs): bounded limits with an optimistic revision.
public sealed class SubagentSettingsEndpointTests
{
    [PostgreSqlFact]
    public async Task LimitsAreReadValidatedAndSavedAgainstTheirRevision()
    {
        // A private schema: the settings are instance-wide, and other tests read them.
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"subagent-settings-{Guid.NewGuid():N}", "Subagent settings"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var current = (await client.GetFromJsonAsync<SubagentSettings>("/api/settings/subagents", token))!;
            Assert.Equal(SubagentSettings.Defaults with { Revision = current.Revision }, current);
            Assert.Equal((SubagentSettings.Automatic, SubagentSettings.Automatic), (current.ActiveChildrenPerAgent, current.ActiveMembersPerTeam));

            foreach (var invalid in new[] { current with { ActiveChildrenPerAgent = 65 }, current with { ActiveChildrenPerAgent = -1 }, current with { RetirementMinutes = 4 },
                current with { ActivationMinutes = 241 }, current with { WaitTimeoutMinutes = 0 }, current with { CreationsPerRun = 129 },
                current with { MaxDepth = 5 }, current with { ActiveMembersPerTeam = -1 }, current with { ActiveMembersPerTeam = 65 }, current with { MessagesPerTurn = 9 },
                current with { MessagesPerActivation = 201 }, current with { TeamTokenBudget = 49_999 },
                current with { TeamTokenBudget = 50_000_001 } })
            {
                using var refused = await client.PutAsJsonAsync("/api/settings/subagents", invalid, token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
            using (var stale = await client.PutAsJsonAsync("/api/settings/subagents", current with { Revision = current.Revision + 7 }, token))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using (var saved = await client.PutAsJsonAsync("/api/settings/subagents",
                current with { ActiveChildrenPerAgent = 64, MaxDepth = 3, TeamTokenBudget = 50_000 }, token))
            {
                Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
                var body = (await saved.Content.ReadFromJsonAsync<SubagentSettings>(token))!;
                Assert.Equal((64, 3, 50_000L, current.Revision + 1), (body.ActiveChildrenPerAgent, body.MaxDepth, body.TeamTokenBudget, body.Revision));
            }
            var restored = (await client.GetFromJsonAsync<SubagentSettings>("/api/settings/subagents", token))!;
            using (var reset = await client.PutAsJsonAsync("/api/settings/subagents", SubagentSettings.Defaults with { Revision = restored.Revision }, token))
                Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
