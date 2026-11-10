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

            foreach (var invalid in new[] { current with { ActiveChildrenPerAgent = 17 }, current with { RetirementMinutes = 4 },
                current with { ActivationMinutes = 241 }, current with { WaitTimeoutMinutes = 0 }, current with { CreationsPerRun = 129 } })
            {
                using var refused = await client.PutAsJsonAsync("/api/settings/subagents", invalid, token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
            using (var stale = await client.PutAsJsonAsync("/api/settings/subagents", current with { Revision = current.Revision + 7 }, token))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using (var saved = await client.PutAsJsonAsync("/api/settings/subagents", current with { ActiveChildrenPerAgent = 6 }, token))
            {
                Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
                var body = (await saved.Content.ReadFromJsonAsync<SubagentSettings>(token))!;
                Assert.Equal((6, current.Revision + 1), (body.ActiveChildrenPerAgent, body.Revision));
            }
            var restored = (await client.GetFromJsonAsync<SubagentSettings>("/api/settings/subagents", token))!;
            using (var reset = await client.PutAsJsonAsync("/api/settings/subagents", SubagentSettings.Defaults with { Revision = restored.Revision }, token))
                Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
