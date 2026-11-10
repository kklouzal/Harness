using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationEventsTests
{

    /// <summary>One of ConversationEventsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CompactionSuccessBoundaryPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task SuccessfulBoundaryLookupIsBoundedAcrossLongFailedHistoryAndPreservesOwnedCursors()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"compaction-success-boundary-{Guid.NewGuid():N}", "Compaction success boundary fixture"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var other = await PostgresTestSupport.CreateConversation(client);
                var oldest = await InsertActiveCompactionFollowedByFailures(cs, owner.Id, conversation.Id, 10000);
                var foreign = await InsertActiveCompactionFollowedByFailures(cs, owner.Id, other.Id, 1);
                var latest = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using (var insert = new NpgsqlCommand($"""
                    INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,status,
                        cutoff_kind,cutoff_source_id,cutoff_created_at,source_unit_count,source_rendered_tokens,
                        source_digest,output_rendered_tokens,context_tokens_before,context_tokens_after,
                        context_maximum_tokens,context_usage_unit,model,content,recent_content,created_at,completed_at,
                        {PostgresTestSupport.CompactionProviderColumns})
                    SELECT @latest,owner_user_id,conversation_id,status,cutoff_kind,cutoff_source_id,cutoff_created_at,
                        source_unit_count,source_rendered_tokens,source_digest,output_rendered_tokens,
                        context_tokens_before,context_tokens_after,context_maximum_tokens,context_usage_unit,
                        model,content,recent_content,created_at+interval '1 minute',completed_at+interval '1 minute',
                        {PostgresTestSupport.CompactionProviderValues}
                    FROM conversation_compactions WHERE id=@oldest;
                    ANALYZE conversation_compactions;
                    """, connection))
                {
                    insert.Parameters.AddWithValue("latest", latest);
                    insert.Parameters.AddWithValue("oldest", oldest);
                    await insert.ExecuteNonQueryAsync();
                }
                var path = $"/api/conversations/{conversation.Id}/compactions";
                var initial = (await client.GetFromJsonAsync<JsonElement[]>(path + "?history=true"))!;
                Assert.Equal(50, initial.Length);
                Assert.All(initial, row => Assert.Equal("failed", row.GetProperty("status").GetString()));
                var newest = (await client.GetFromJsonAsync<JsonElement[]>(path + "?succeededOnly=true&limit=1"))!;
                Assert.Equal(latest, Assert.Single(newest).GetProperty("id").GetGuid());
                var previous = (await client.GetFromJsonAsync<JsonElement[]>(path + $"?succeededOnly=true&limit=1&beforeId={latest}"))!;
                Assert.Equal(oldest, Assert.Single(previous).GetProperty("id").GetGuid());
                Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(path + $"?succeededOnly=true&limit=1&beforeId={oldest}"))!);
                Assert.Equal(new[] { oldest, latest }, (await client.GetFromJsonAsync<JsonElement[]>(path + "?succeededOnly=true"))!
                    .Select(row => row.GetProperty("id").GetGuid()));
                Assert.Contains((await client.GetFromJsonAsync<JsonElement[]>(path))!, row => row.GetProperty("id").GetGuid() == oldest);
                foreach (var invalid in new[] { "?limit=0", "?limit=51", "?limit=invalid", "?succeededOnly=invalid" })
                {
                    using var result = await client.GetAsync(path + invalid);
                    Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
                }
                using var foreignResult = await client.GetAsync(path + $"?succeededOnly=true&beforeId={foreign}");
                using var absentResult = await client.GetAsync(path + $"?succeededOnly=true&beforeId={Guid.NewGuid()}");
                Assert.Equal(HttpStatusCode.NotFound, foreignResult.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, absentResult.StatusCode);

                // The actual parameterized success predicate/order used by the
                // handler must select its partial index, not scan10000 failed rows.
                await using var plan = new NpgsqlCommand("""
                    EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)
                    SELECT id FROM conversation_compactions candidate
                    WHERE candidate.owner_user_id=@owner AND candidate.conversation_id=@conversation
                        AND (NOT @succeeded_only OR candidate.status='succeeded')
                    ORDER BY (NOT @history AND NOT @succeeded_only) DESC, candidate.created_at DESC,candidate.id DESC
                    LIMIT @limit;
                    """, connection);
                plan.Parameters.AddWithValue("owner", owner.Id);
                plan.Parameters.AddWithValue("conversation", conversation.Id);
                plan.Parameters.AddWithValue("succeeded_only", true);
                plan.Parameters.AddWithValue("history", false);
                plan.Parameters.AddWithValue("limit", 1);
                var planJson = (string)(await plan.ExecuteScalarAsync())!;
                Assert.Contains("conversation_compactions_owner_success_order_idx", planJson, StringComparison.Ordinal);
                using var parsed = JsonDocument.Parse(planJson);
                Assert.Equal(1, parsed.RootElement[0].GetProperty("Plan").GetProperty("Actual Rows").GetInt32());
                TestContext.Current.TestOutputHelper!.WriteLine("Owned success lookup plan: " + planJson);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
