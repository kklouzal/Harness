using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task NativeUndefinedCosineCannotBecomeRecallRankingOrReturnedJson()
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
        var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA,
            "user", "Legacy invalid cosine source must not be presented as a scored match.");
        await fixture.InsertAttachedFileAsync(source, "retained.txt", "file", "text/plain",
            System.Text.Encoding.UTF8.GetBytes("Full attachment source remains unchanged."), 0);
        await fixture.PrioritizeJobsAsync(source);
        Assert.True(await store.ProcessNextIndexJobAsync(token));
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync(token);
        Guid memoryId;
        await using (var identity = new NpgsqlCommand("SELECT memory_id FROM agent_memories WHERE source_message_id=@source", connection))
        {
            identity.Parameters.AddWithValue("source", source);
            memoryId = (Guid)(await identity.ExecuteScalarAsync(token))!;
        }
        await using (var native = new NpgsqlCommand("""
            SELECT extversion,'[0,0,0]'::public.vector OPERATOR(public.<=>) '[1,0,0]'::public.vector
            FROM pg_extension WHERE extname='vector';
            """, connection))
        {
            await using var reader = await native.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            output.WriteLine("vector_extension={0}; zero_cosine_distance={1}", reader.GetString(0), reader.GetDouble(1));
            Assert.True(double.IsNaN(reader.GetDouble(1)));
        }
        await using (var corrupt = new NpgsqlCommand(
            "UPDATE agent_memories SET embedding='[0,0,0]'::public.vector WHERE source_message_id=@source", connection))
        {
            corrupt.Parameters.AddWithValue("source", source);
            Assert.Equal(1, await corrupt.ExecuteNonQueryAsync(token));
        }
        var error = await Assert.ThrowsAsync<ProviderProtocolException>(() =>
            store.SearchAsync(fixture.OwnerA, fixture.AgentA, "legacy source", 4, token));
        Assert.Equal($"Stored memory embedding produced an invalid cosine score for message source {source:D}.", error.Message);
        Assert.DoesNotContain("Legacy invalid cosine source must", error.Message, StringComparison.Ordinal);
        var healthy = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "Healthy ready source.");
        await fixture.PrioritizeJobsAsync(healthy);
        Assert.True(await store.ProcessNextIndexJobAsync(token));
        var calls = 0;
        // Repair validation schedules no embedding work inline. A deliberately
        // unusable transport is safe until the normal worker is invoked later.
        var recovery = fixture.Store(new ControlledEmbeddingHandler(_ =>
        { calls++; throw new InvalidOperationException("Repair must not invoke the provider."); }));
        Assert.Equal(MemoryStore.IndexRetryResult.Conflict,
            await recovery.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source, healthy], token));
        Assert.False(await fixture.JobExistsAsync(source));
        Assert.True(await fixture.MemoryExistsAsync(source));
        Assert.Equal(MemoryStore.IndexRetryResult.NotFound,
            await recovery.RetryQuarantinedAsync(fixture.OwnerB, fixture.AgentA, [source], token));
        Assert.Equal(MemoryStore.IndexRetryResult.Retried,
            await recovery.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source], token));
        Assert.Equal(0, calls);
        Assert.True(await fixture.JobExistsAsync(source));
        Assert.False(await fixture.MemoryExistsAsync(source));
        Assert.Equal(MemoryStore.IndexRetryResult.Conflict,
            await recovery.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source], token));
        await fixture.PrioritizeJobsAsync(source);
        Assert.True(await store.ProcessNextIndexJobAsync(token));
        await using (var retained = new NpgsqlCommand("""
            SELECT memory.memory_id,message.content,(SELECT count(*) FROM message_attachments WHERE message_id=message.id)
            FROM messages message JOIN agent_memories memory ON memory.source_message_id=message.id WHERE message.id=@source;
            """, connection))
        {
            retained.Parameters.AddWithValue("source", source);
            await using var reader = await retained.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(memoryId, reader.GetGuid(0));
            Assert.Equal("Legacy invalid cosine source must not be presented as a scored match.", reader.GetString(1));
            Assert.Equal(1L, reader.GetInt64(2));
        }
        Assert.NotEmpty(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "legacy source", 4, token));
    }

    [PostgreSqlTheory]
    [InlineData("suppressed")]
    [InlineData("provenance")]
    [InlineData("source_projection")]
    [InlineData("leased")]
    public async Task ReadyCorruptionRepairRejectsChangedOrIneligibleAuthorityWithoutMutation(string guard)
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
        var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "Canonical repair source.");
        await fixture.PrioritizeJobsAsync(source);
        Assert.True(await store.ProcessNextIndexJobAsync(token));
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync(token);
        await using var alter = new NpgsqlCommand("UPDATE agent_memories SET embedding='[0,0,0]'::public.vector WHERE source_message_id=@source;" + (guard switch
        {
            "suppressed" => """
                WITH request AS (
                    INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,status)
                    VALUES(gen_random_uuid(),@owner,@agent,'forget','Deliberately forgotten repair source.',
                        sha256(convert_to('Deliberately forgotten repair source.','UTF8')),'curated') RETURNING id
                ) INSERT INTO agent_memory_recall_suppressions(owner_user_id,agent_id,memory_id,request_id)
                    SELECT @owner,@agent,@source,id FROM request;
                """,
            "provenance" => "UPDATE agent_memories SET embedding_provider_fingerprint=decode(repeat('f',64),'hex') WHERE source_message_id=@source;",
            "source_projection" => "UPDATE agent_memories SET content='Stale derived projection.' WHERE source_message_id=@source;",
            "leased" => "INSERT INTO memory_index_jobs(source_message_id,locked_at,lease_id) VALUES(@source,clock_timestamp(),gen_random_uuid());",
            _ => throw new ArgumentException("Unknown fixture guard.")
        }), connection);
        alter.Parameters.AddWithValue("source", source); alter.Parameters.AddWithValue("owner", fixture.OwnerA);
        alter.Parameters.AddWithValue("agent", fixture.AgentA);
        await alter.ExecuteNonQueryAsync(token);
        Assert.Equal(MemoryStore.IndexRetryResult.Conflict,
            await store.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source], token));
        Assert.True(await fixture.MemoryExistsAsync(source));
        Assert.Equal(guard == "leased", await fixture.JobExistsAsync(source));
    }
}
