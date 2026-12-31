using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryStorePostgreSqlTests(ITestOutputHelper output)
{
    [PostgreSqlFact]
    public async Task RecallPlanReadsEachChunkOnceWithoutSpillingAndReturnsWholeSourceOnceAtNativeDimensions()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        var token = deadline.Token;
        await using var fixture = await Fixture.CreateAsync();
        const int dimensions = 1536;
        const int sources = 1000;
        const string query = "complete source target";
        await fixture.UpdateDefaultEmbeddingProviderAsync("plan-fixture-1536", dimensions);
        var configuration = PostgresTestSupport.Configuration(InstanceScope.ConnectionString!, "unused", "Unused");
        var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
            .GetDefaultEmbeddingAsync(fixture.OwnerA, token));
        var queryVector = Enumerable.Range(0, dimensions).Select(i => i % 2 == 0 ? 1f : -1f).ToArray();
        var otherVector = Enumerable.Range(0, dimensions).Select(i => (float)Math.Sin(i * 0.13 + 0.7)).ToArray();
        static string Vector(IEnumerable<float> values) => "[" + string.Join(",", values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]";
        var ids = Enumerable.Range(0, sources).Select(_ => Guid.NewGuid()).ToArray();
        var contents = Enumerable.Range(0, sources).Select(i => i == 0
            ? "complete source target: retain the entire original text, not a chunk excerpt"
            : $"synthetic memory source {i}").ToArray();
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(token);
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
            SELECT id,@owner,@conversation,'user',content,'2026-10-01T00:00:00Z'::timestamptz
            FROM unnest(@ids::uuid[],@contents::text[]) AS source(id,content);
            INSERT INTO agent_memories(memory_id,owner_user_id,agent_id,conversation_id,source_message_id,
                role,content,content_hash,embedding,embedding_provider,embedding_model,embedding_dimensions,
                index_version,created_at,embedding_provider_fingerprint)
            SELECT m.id,m.owner_user_id,@agent,m.conversation_id,m.id,m.role,m.content,
                sha256(convert_to(m.content,'UTF8')),
                CASE WHEN m.id=@target THEN @negative::public.vector ELSE @other::public.vector END,
                @provider,@model,@dimensions,@version,m.created_at,@fingerprint
            FROM messages m WHERE m.id=ANY(@ids);
            INSERT INTO agent_memory_embedding_chunks(source_message_id,owner_user_id,agent_id,
                provider_fingerprint,dimensions,ordinal,embedding)
            SELECT am.source_message_id,am.owner_user_id,am.agent_id,am.embedding_provider_fingerprint,
                am.embedding_dimensions,ordinal,
                CASE WHEN am.source_message_id=@target AND ordinal=31
                    THEN @query_vector::public.vector ELSE @other::public.vector END
            FROM agent_memories am CROSS JOIN LATERAL generate_series(1,
                CASE WHEN am.source_message_id=@target THEN 31 ELSE 1 END) ordinal
            WHERE am.source_message_id=ANY(@ids);
            DELETE FROM memory_index_jobs WHERE source_message_id=ANY(@ids);
            """, connection) { CommandTimeout = 30 })
        {
            seed.Parameters.AddWithValue("ids", ids);
            seed.Parameters.AddWithValue("contents", contents);
            seed.Parameters.AddWithValue("owner", fixture.OwnerA);
            seed.Parameters.AddWithValue("agent", fixture.AgentA);
            seed.Parameters.AddWithValue("conversation", fixture.ConversationA);
            seed.Parameters.AddWithValue("target", ids[0]);
            seed.Parameters.AddWithValue("negative", Vector(queryVector.Select(v => -v)));
            seed.Parameters.AddWithValue("other", Vector(otherVector));
            seed.Parameters.AddWithValue("query_vector", Vector(queryVector));
            seed.Parameters.AddWithValue("provider", provider.Id.ToString("D"));
            seed.Parameters.AddWithValue("model", provider.Model);
            seed.Parameters.AddWithValue("dimensions", dimensions);
            seed.Parameters.AddWithValue("version", AttachmentIndexProjection.Version);
            seed.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, EmbeddingIndexProfile.Fingerprint(provider));
            await seed.ExecuteNonQueryAsync(token);
        }

        // Use the exact production query, with no ANN approximation or fixture-only ranking path.
        // First sample is cache-uncontrolled; subsequent samples are warm. There is no speedup claim.
        output.WriteLine("postgres={0}; runtime={1}; dimensions={2}; sources={3}; windows={4}; query_sha256={5}",
            connection.PostgreSqlVersion, Environment.Version, dimensions, sources, sources * 2 + 30,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MemoryStore.SearchSql))));
        for (var sample = 0; sample < 3; sample++)
        {
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + MemoryStore.SearchSql,
                connection)
            { CommandTimeout = 30 };
            explain.Parameters.AddWithValue("owner_user_id", fixture.OwnerA);
            explain.Parameters.AddWithValue("agent_id", fixture.AgentA);
            explain.Parameters.AddWithValue("query", query);
            explain.Parameters.AddWithValue("embedding_provider", provider.Id.ToString("D"));
            explain.Parameters.AddWithValue("embedding_model", provider.Model);
            explain.Parameters.AddWithValue("embedding_dimensions", dimensions);
            explain.Parameters.AddWithValue("provider_fingerprint", NpgsqlDbType.Bytea, EmbeddingIndexProfile.Fingerprint(provider));
            explain.Parameters.AddWithValue("index_version", AttachmentIndexProjection.Version);
            explain.Parameters.AddWithValue("embedding", Vector(queryVector));
            explain.Parameters.AddWithValue("candidate_limit", 80);
            explain.Parameters.AddWithValue("in_context", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids[^20..]);
            explain.Parameters.AddWithValue("current_run", NpgsqlDbType.Uuid, Guid.NewGuid());
            explain.Parameters.AddWithValue("loaded_through", 0);
            var raw = Assert.IsType<string>(await explain.ExecuteScalarAsync(token));
            output.WriteLine("sample={0}; cache={1}; plan={2}", sample,
                sample == 0 ? "uncontrolled" : "warm-after-query", raw);
            using var plan = JsonDocument.Parse(raw);
            var chunkScans = Walk(plan.RootElement[0].GetProperty("Plan"))
                .Where(node => node.TryGetProperty("Relation Name", out var relation)
                    && relation.GetString() == "agent_memory_embedding_chunks").ToArray();
            Assert.NotEmpty(chunkScans);
            // Each chunk is compared at most once per search, whether the plan reads the agent's chunks in one pass or looks
            // them up by source, and nothing spills to disk.
            Assert.InRange(chunkScans.Sum(node => node.GetProperty("Actual Rows").GetDouble() * node.GetProperty("Actual Loops").GetDouble()),
                0, sources + HarnessProviderLimits.MaxEmbeddingChunks - 2);
            Assert.All(Walk(plan.RootElement[0].GetProperty("Plan")), node =>
                Assert.Equal(0, node.TryGetProperty("Temp Written Blocks", out var spilled) ? spilled.GetDouble() : 0));
        }

        var handler = new EmbeddingHandler(_ => queryVector);
        var results = await fixture.Store(handler).SearchAsync(fixture.OwnerA, fixture.AgentA, query, 10, token);
        Assert.Equal(1, handler.CallCount);
        var target = Assert.Single(results, result => result.Id == ids[0]);
        Assert.Equal(contents[0], target.Content);
        Assert.Equal(1, target.SemanticScore, precision: 6);
        Assert.Equal(ids[0], results[0].Id);
        Assert.Equal(results.Count, results.Select(result => result.Id).Distinct().Count());
        Assert.All(results, result => Assert.Equal(fixture.ConversationA, result.ConversationId));

        static IEnumerable<JsonElement> Walk(JsonElement node)
        {
            yield return node;
            if (!node.TryGetProperty("Plans", out var plans)) yield break;
            foreach (var child in plans.EnumerateArray())
                foreach (var descendant in Walk(child)) yield return descendant;
        }
    }
}
