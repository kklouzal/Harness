using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PersistentGoalEndpointsTests
{
    [PostgreSqlFact]
    public async Task GoalPagesAndRevisionHistoryAreBoundedOwnedAndScopeLocked()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"goals-owner-{Guid.NewGuid():N}", "Goal owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"goals-other-{Guid.NewGuid():N}", "Other owner"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = factory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var secondConversation = await PostgresTestSupport.CreateConversation(client);
            Guid scope;
            var goals = Enumerable.Range(1, 3).Select(index => new PersistentGoal(Guid.NewGuid(), index,
                null, $"Goal {index}", index == 3 ? "satisfied" : "active", 1, [], [])).ToArray();
            var constraint = new PersistentGoalDetail(Guid.NewGuid(), 4, "constraint", "Approval required.", null, false, 1)
            { SupportPending = true };
            goals[0] = goals[0] with { Details = [constraint] };
            goals[1] = goals[1] with
            {
                ParentId = goals[0].Id,
                ConstraintRefs = [constraint.Id],
                Details = [new(Guid.NewGuid(), 5, "dependency", "Requires third goal.", goals[2].Id, false, 1)]
            };
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var select = new NpgsqlCommand(
                    "SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", connection);
                select.Parameters.AddWithValue("conversation", conversation.Id);
                scope = (Guid)(await select.ExecuteScalarAsync())!;
                await using var transaction = await connection.BeginTransactionAsync();
                await using var ledger = new NpgsqlCommand("INSERT INTO goal_ledgers(scope_id) VALUES(@scope)", connection, transaction);
                ledger.Parameters.AddWithValue("scope", scope);
                await ledger.ExecuteNonQueryAsync();
                await PersistentGoalStore.SaveNodesAsync(connection, transaction, scope, [], goals, null, CancellationToken.None);
                var revised = goals.Select(goal => goal == goals[0] ? goal with { Revision = 2, State = "satisfied" } : goal).ToArray();
                await PersistentGoalStore.SaveNodesAsync(connection, transaction, scope, goals, revised, null, CancellationToken.None);
                await transaction.CommitAsync();
            }
            var path = $"/api/conversations/{conversation.Id}/goals";
            var first = await client.GetFromJsonAsync<JsonElement>(path + "?limit=1");
            Assert.Equal(scope, first.GetProperty("scopeId").GetGuid());
            Assert.Equal(goals[0].Id, first.GetProperty("goals")[0].GetProperty("id").GetGuid());
            var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);
            var next = await client.GetFromJsonAsync<JsonElement>(path + "?limit=1&after=" + cursor);
            var child = next.GetProperty("goals")[0];
            Assert.Equal(goals[1].Id, child.GetProperty("id").GetGuid());
            Assert.Equal("g1", child.GetProperty("parentRef").GetString());
            Assert.Equal("d4", Assert.Single(child.GetProperty("constraintRefs").EnumerateArray()).GetString());
            Assert.Equal("g3", child.GetProperty("details")[0].GetProperty("relatedGoalRef").GetString());
            Assert.True(child.GetProperty("supportPending").GetBoolean());
            using var switched = await client.GetAsync($"/api/conversations/{secondConversation.Id}/goals?after={cursor}");
            Assert.Equal(HttpStatusCode.Conflict, switched.StatusCode);
            using var unowned = await otherClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, unowned.StatusCode);
            using var invalid = await client.GetAsync(path + "?limit=51");
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var malformed = await client.GetAsync(path + "?after=not-base64");
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            var filtered = await client.GetFromJsonAsync<JsonElement>(path + "?state=satisfied");
            Assert.Equal(2, filtered.GetProperty("goals").GetArrayLength());

            var historyPath = path + $"/{goals[0].Id}/history";
            var history = await client.GetFromJsonAsync<JsonElement>(historyPath + "?limit=1");
            Assert.Equal("1", history.GetProperty("revisions")[0].GetProperty("revision").GetString());
            var historyCursor = Uri.EscapeDataString(history.GetProperty("nextCursor").GetString()!);
            var last = await client.GetFromJsonAsync<JsonElement>(historyPath + "?after=" + historyCursor);
            Assert.Equal("2", last.GetProperty("revisions")[0].GetProperty("revision").GetString());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("nextCursor").ValueKind);
            using var otherHistory = await otherClient.GetAsync(historyPath);
            Assert.Equal(HttpStatusCode.NotFound, otherHistory.StatusCode);
            using var wrongGoal = await client.GetAsync(path + $"/{goals[1].Id}/history?after=" + historyCursor);
            Assert.Equal(HttpStatusCode.BadRequest, wrongGoal.StatusCode);

            // Escaped, these no longer fit one response. The person is told why nothing is shown.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var grow = new NpgsqlCommand("""
                    UPDATE goal_history SET payload=payload || jsonb_build_object('outcome', repeat('<', 100000)) WHERE scope_id=@scope;
                    UPDATE goal_nodes SET payload=payload || jsonb_build_object('outcome', repeat('<', 100000)) WHERE scope_id=@scope;
                    """, connection);
                grow.Parameters.AddWithValue("scope", scope);
                await grow.ExecuteNonQueryAsync();
            }
            foreach (var (tooLarge, reason) in new[] { (path, "one page of goals"), (historyPath, "one page of its history") })
            {
                using var refused = await client.GetAsync(tooLarge);
                Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
                Assert.Contains(reason, (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString(),
                    StringComparison.Ordinal);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }
}
