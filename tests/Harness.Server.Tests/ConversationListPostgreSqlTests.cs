using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// GET /api/conversations: the chat list of every agent of the caller, a page at a time, and a read by ID. That the list
/// leaves out coding conversations, scheduled jobs' own and subagents' is asserted where each kind is made
/// (CodingProjectsPostgreSqlTests, CronJobEndpointPostgreSqlTests, SubagentStreamTests).
/// </summary>
public sealed class ConversationListPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task PagesReachEveryChatOnceNewestActivityFirstAcrossAgents()
    {
        var token = TestContext.Current.CancellationToken;
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"list-owner-{Guid.NewGuid():N}", "List Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"list-other-{Guid.NewGuid():N}", "List Other"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = factory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var foreign = await PostgresTestSupport.CreateConversation(otherClient);
            var agents = new List<Guid>();
            foreach (var name in new[] { "Planner", "Writer" })
            {
                using var created = await client.PostAsJsonAsync("/api/agents", new { name, systemPrompt = "Work." }, token);
                agents.Add((await created.Content.ReadFromJsonAsync<AgentResponse>(token))!.Id);
            }
            var ids = new List<Guid>();
            for (var index = 0; index < 11; index++)
            {
                using var created = await client.PostAsJsonAsync($"/api/agents/{agents[index % 2]}/conversations", new { title = $"Chat {index}" }, token);
                ids.Add((await created.Content.ReadFromJsonAsync<ConversationResponse>(token))!.Id);
            }
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                // Four share one time, three have none (created before schema 21, no turn yet), the others their own.
                await using var stamp = new NpgsqlCommand("""
                    UPDATE conversations c SET created_at=CASE
                        WHEN o.position <= 4 THEN timestamptz '2026-03-01 10:00:00.123456+00'
                        WHEN o.position <= 7 THEN NULL
                        ELSE timestamptz '2026-03-01 10:00:00.123456+00' + (o.position - 9) * interval '1 microsecond' END
                    FROM unnest(@ids) WITH ORDINALITY o(id, position) WHERE c.id=o.id;
                    """, connection);
                stamp.Parameters.AddWithValue("ids", ids.ToArray());
                Assert.Equal(11, await stamp.ExecuteNonQueryAsync(token));
            }
            // A turn, not the creation, dates the oldest of them from here on.
            using (var turn = await client.PostAsJsonAsync($"/api/conversations/{ids[7]}/turns", new { content = "Go on" }, token))
                Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
            var expected = new[] { ids[7], ids[10], ids[9] }
                .Concat(ids[..4].Append(ids[8]).OrderByDescending(PostgreSqlUuidOrder, StringComparer.Ordinal))
                .Concat(ids[4..7].OrderByDescending(PostgreSqlUuidOrder, StringComparer.Ordinal)).ToArray();

            foreach (var limit in new[] { 1, 3, 4, 100 })
            {
                var seen = new List<Guid>();
                string? cursor = null;
                do
                {
                    var page = (await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>(
                        $"/api/conversations?limit={limit}" + (cursor is null ? "" : "&before=" + Uri.EscapeDataString(cursor)), token))!;
                    Assert.InRange(page.Conversations.Length, 1, limit);
                    seen.AddRange(page.Conversations.Select(item => item.Id));
                    cursor = page.NextCursor;
                } while (cursor is not null);
                Assert.Equal(expected, seen);
            }
            // One agent's chats in the same order.
            Assert.Equal(expected.Where(id => ids.IndexOf(id) % 2 == 1), (await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>(
                $"/api/conversations?agentId={agents[1]}", token))!.Conversations.Select(item => item.Id));

            // A position outlives its conversation: the page after a deleted one continues where it was.
            var first = (await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>("/api/conversations?limit=5", token))!;
            using (var removed = await client.DeleteAsync($"/api/conversations/{expected[4]}", token)) Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            Assert.Equal(expected[5..], (await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>(
                $"/api/conversations?before={first.NextCursor}", token))!.Conversations.Select(item => item.Id));

            // By ID: only what exists and is the caller's; a deleted, foreign or unknown one is simply missing.
            var read = (await client.GetFromJsonAsync<ConversationPage<JsonElement>>(
                $"/api/conversations?ids={expected[0]},{expected[4]},{foreign.Id},{Guid.NewGuid()},{expected[0]}", token))!;
            Assert.Null(read.NextCursor);
            Assert.Equal(expected[0], Assert.Single(read.Conversations).GetProperty("id").GetGuid());
            Assert.False(read.Conversations[0].TryGetProperty("cronJobId", out _));

            var fiftyOne = string.Join(',', Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()));
            foreach (var malformed in new[] { "limit=0", "limit=101", "before=", "before=12", "before=a1." + new string('0', 32),
                         "before=99999999999999999999." + new string('0', 32), "ids=", "ids=nope", $"ids={expected[0]:N}", $"ids={expected[0]},",
                         $"ids={fiftyOne}", $"ids={expected[0]}&limit=5" })
            {
                using var refused = await client.GetAsync($"/api/conversations?{malformed}", token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id); }
    }

    // PostgreSQL compares a uuid byte by byte as it is written, which is the order of its text.
    private static string PostgreSqlUuidOrder(Guid id) => id.ToString("N");
}
