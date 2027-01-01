using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The reconciliation sweep covers every owner and the shared embedding default, so the test has the instance to itself.
public sealed class MemoryIndexBackfillPostgreSqlTests
{
    // An idle server no longer rescans every message every pass: a sweep visits each message once in
    // bounded batches, a completed sweep of an unchanged profile set reads only the profiles, and a
    // profile change starts a new sweep. Rewound messages are never enqueued.
    [PostgreSqlFact]
    public async Task BackfillSweepsOncePerProfileGenerationInBoundedBatchesAndSkipsHiddenMessages()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"backfill-sweep-{Guid.NewGuid():N}", "Backfill sweep");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid();
        var visible = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }; var hidden = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            async Task ExecuteAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("owner", owner.Id); command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("conversation", conversation); command.Parameters.AddWithValue("hidden", hidden);
                command.Parameters.AddWithValue("visible", visible);
                await command.ExecuteNonQueryAsync(token);
            }
            async Task<int> QueuedAsync()
            {
                await using var command = new NpgsqlCommand("""
                    SELECT count(*)::integer FROM memory_index_jobs WHERE source_message_id=ANY(@ids);
                    """, connection);
                command.Parameters.AddWithValue("ids", visible.Append(hidden).ToArray());
                return (int)(await command.ExecuteScalarAsync(token))!;
            }
            async Task<bool> HiddenQueuedAsync()
            {
                await using var command = new NpgsqlCommand(
                    "SELECT EXISTS(SELECT 1 FROM memory_index_jobs WHERE source_message_id=@hidden)", connection);
                command.Parameters.AddWithValue("hidden", hidden);
                return (bool)(await command.ExecuteScalarAsync(token))!;
            }
            await ExecuteAsync("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'backfill', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'backfill');
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                SELECT id, @owner, @conversation, 'user', 'visible ' || id FROM unnest(@visible) id
                UNION ALL SELECT @hidden, @owner, @conversation, 'user', 'rewound';
                UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@hidden;
                -- Not yet indexed and not queued: only the sweep can find them.
                DELETE FROM memory_index_jobs WHERE source_message_id=ANY(@visible) OR source_message_id=@hidden;
                """);
            // The sweep only enqueues; no provider is called.
            var http = new NoHttp();
            MemoryStore Started() => new(configuration, new ProviderRegistryStore(configuration), new ProviderAdapterCatalog([
                new LlamaCppProviderAdapter(new OpenAiCompatibleContextService(http), new ProviderStatusProbe(http),
                    new OpenAiChatTransport(http), new OpenAiEmbeddingTransport(http), new LlamaCppRerankTransport(http))]));
            var store = Started();
            const int bound = MemoryStore.BackfillBatchSize * MemoryStore.MaxBackfillBatchesPerPass;
            async Task<int> SweepAsync()
            {
                var passes = 0;
                int visited;
                do
                {
                    visited = await store.EnqueueBackfillAsync(token);
                    Assert.InRange(visited, 0, bound);
                    Assert.True(++passes < 1_000);
                } while (visited > 0);
                return passes;
            }
            Assert.True(await SweepAsync() >= 2);
            Assert.Equal(3, await QueuedAsync());
            Assert.False(await HiddenQueuedAsync());

            // A completed sweep of the unchanged generation scans nothing.
            await ExecuteAsync("DELETE FROM memory_index_jobs WHERE source_message_id=ANY(@visible);");
            Assert.Equal(0, await store.EnqueueBackfillAsync(token));
            Assert.Equal(0, await QueuedAsync());

            // A changed default embedding profile starts a new sweep.
            await ExecuteAsync("""
                UPDATE providers p SET model='backfill-changed-model'
                FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id;
                """);
            Assert.True(await store.EnqueueBackfillAsync(token) > 0);
            await SweepAsync();
            Assert.Equal(3, await QueuedAsync());
            Assert.False(await HiddenQueuedAsync());

            // The request timeout is part of the attempt identity only: changing it rebuilds no
            // vector, so it starts no sweep, but it re-arms quarantined jobs once.
            await ExecuteAsync("""
                UPDATE memory_index_jobs SET quarantined_at=clock_timestamp(), failure_kind='permanent',
                    failure_code='attempts_exhausted', last_error='quarantined for the test'
                WHERE source_message_id=ANY(@visible);
                UPDATE providers p SET request_timeout_seconds=p.request_timeout_seconds + 1
                FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id;
                """);
            Assert.Equal(0, await store.EnqueueBackfillAsync(token));
            await using (var quarantined = new NpgsqlCommand(
                "SELECT count(*)::integer FROM memory_index_jobs WHERE source_message_id=ANY(@ids) AND quarantined_at IS NULL", connection))
            {
                quarantined.Parameters.AddWithValue("ids", visible);
                Assert.Equal(3, (int)(await quarantined.ExecuteScalarAsync(token))!);

                // A release with another attempt version tries what the one before gave up once more, at its first
                // start; what this release gave up itself waits for a person, also after a restart.
                await ExecuteAsync("""
                    UPDATE memory_index_jobs SET quarantined_at=clock_timestamp(), failure_kind='permanent', failure_code='http_400',
                        last_error='quarantined for the test',
                        provider_fingerprint=CASE WHEN source_message_id=@visible[1] THEN sha256('an earlier release') ELSE provider_fingerprint END
                    WHERE source_message_id=ANY(@visible);
                    """);
                store = Started();
                await SweepAsync();
                Assert.Equal(1, (int)(await quarantined.ExecuteScalarAsync(token))!);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("The backfill sweep makes no provider request.");
    }
}
