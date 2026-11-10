using System.Net;
using Xunit;

namespace Harness.Server.Tests;

// GET /api/conversations/{id}/team/messages (docs/api.md#team-messages): a page before a (createdAt, id) cursor, given
// together; anything else is refused.
public sealed class TeamMessagesEndpointTests
{
    [PostgreSqlFact]
    public async Task OlderPagesTakeTheTimestampAndIdTogether()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"team-page-{Guid.NewGuid():N}", "Team page owner"));
        var token = TestContext.Current.CancellationToken;
        // The team endpoints use SubagentStore, whose retirement cancels jobs through ExecJobStore (execution roots).
        var workspace = Directory.CreateTempSubdirectory("harness-team-page-").FullName;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner, workspace);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var path = $"/api/conversations/{conversation.Id}/team/messages";
            var id = Guid.NewGuid();
            foreach (var (query, status) in new[]
                     {
                         ("", HttpStatusCode.OK),
                         ($"?before=2026-11-10T09%3A00%3A00.0000010Z&beforeId={id}", HttpStatusCode.OK),
                         ("?before=2026-11-10T09%3A00%3A00Z", HttpStatusCode.BadRequest),
                         ($"?beforeId={id}", HttpStatusCode.BadRequest),
                         ("?before=2026-11-10T09%3A00%3A00Z&beforeId=nope", HttpStatusCode.BadRequest),
                         ($"?before=yesterday&beforeId={id}", HttpStatusCode.BadRequest),
                         ($"?before=2026-11-10T09%3A00%3A00Z&beforeId={id}&limit=5", HttpStatusCode.BadRequest)
                     })
            {
                using var response = await client.GetAsync(path + query, token);
                Assert.True(response.StatusCode == status, $"{query}: {response.StatusCode}");
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }
}
