using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryStorePostgreSqlTests
{
    private sealed class DelegatingStub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class ResponseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request, token); }

    private sealed class ControlledEmbeddingHandler(Func<CancellationToken, Task<float[]>> embed) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            Assert.NotNull(body.RootElement.GetProperty("input").GetString());
            var values = await embed(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                { data = new[] { new { index = 0, embedding = values } } }), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class EmbeddingHandler(Func<string, float[]> embedding) : HttpMessageHandler
    {
        internal int CallCount { get; private set; }
        internal List<string> Inputs { get; } = [];

        internal Task<HttpResponseMessage> SendForTestAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            SendAsync(request, cancellationToken);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var input = document.RootElement.GetProperty("input");
            string[] texts = input.ValueKind == JsonValueKind.String ? [input.GetString()!] : [.. input.EnumerateArray().Select(text => text.GetString()!)];
            Inputs.AddRange(texts);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    data = texts.Select((text, index) => new { index, embedding = embedding(text) })
                }))
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return response;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _connectionString;
        internal Guid OwnerA { get; }
        internal Guid OwnerB { get; }
        internal Guid AgentA { get; }
        internal Guid AgentB { get; }
        internal Guid AgentOtherOwner { get; }
        internal Guid ConversationA { get; }
        internal Guid ConversationB { get; }
        internal Guid ConversationOtherOwner { get; }

        private Fixture(
            string connectionString,
            Guid ownerA,
            Guid ownerB,
            Guid agentA,
            Guid agentB,
            Guid agentOtherOwner,
            Guid conversationA,
            Guid conversationB,
            Guid conversationOtherOwner)
        {
            _connectionString = connectionString;
            OwnerA = ownerA;
            OwnerB = ownerB;
            AgentA = agentA;
            AgentB = agentB;
            AgentOtherOwner = agentOtherOwner;
            ConversationA = conversationA;
            ConversationB = conversationB;
            ConversationOtherOwner = conversationOtherOwner;
        }

        internal static async Task<Fixture> CreateAsync()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var ownerA = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"memory-a-{Guid.NewGuid():N}", "Memory A"));
            var ownerB = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"memory-b-{Guid.NewGuid():N}", "Memory B"));
            var fixture = new Fixture(
                connectionString, ownerA.Id, ownerB.Id,
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await fixture.InsertAgentAsync(ownerA.Id, fixture.AgentA, "agent-a");
            await fixture.InsertAgentAsync(ownerA.Id, fixture.AgentB, "agent-b");
            await fixture.InsertAgentAsync(ownerB.Id, fixture.AgentOtherOwner, "agent-other-owner");
            await fixture.InsertConversationRowAsync(ownerA.Id, fixture.AgentA, fixture.ConversationA, "conversation-a");
            await fixture.InsertConversationRowAsync(ownerA.Id, fixture.AgentB, fixture.ConversationB, "conversation-b");
            await fixture.InsertConversationRowAsync(ownerB.Id, fixture.AgentOtherOwner, fixture.ConversationOtherOwner, "conversation-other");
            return fixture;
        }

        internal MemoryStore Store(HttpMessageHandler handler) => Store(handler, null);

        internal MemoryStore Store(HttpMessageHandler handler, ProviderOutageTracker? outages)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = _connectionString
            }).Build();
            var factory = new Factory(handler);
            var context = new OpenAiCompatibleContextService(factory);
            var status = new ProviderStatusProbe(factory);
            var transport = new OpenAiChatTransport(factory);
            var embeddings = new OpenAiEmbeddingTransport(factory);
            var catalog = new ProviderAdapterCatalog([
                new LlamaCppProviderAdapter(context, status, transport, embeddings, new LlamaCppRerankTransport(factory)),
                new VllmProviderAdapter(context, status, transport, embeddings, new LlamaCppRerankTransport(factory))]);
            return new MemoryStore(
                configuration,
                new ProviderRegistryStore(configuration),
                catalog, outages: outages);
        }

        internal async Task<Guid> ReplaceDefaultEmbeddingProviderAsync()
        {
            var providerId = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO providers (
                    id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order, embedding_dimensions)
                SELECT @id, NULL, 'Replacement embeddings', type, base_url, model,
                       request_timeout_seconds, TRUE, display_order + 100, embedding_dimensions
                FROM providers
                WHERE id = (SELECT default_embedding_provider_id FROM provider_defaults WHERE owner_user_id IS NULL);
                UPDATE provider_defaults
                SET default_embedding_provider_id = @id
                WHERE owner_user_id IS NULL;
                """, command =>
            {
                command.Parameters.AddWithValue("id", providerId);
            });
            return providerId;
        }

        internal Task UpdateDefaultEmbeddingProviderAsync(string model, int dimensions) => ExecuteAsync("""
            UPDATE providers p
            SET model = @model, embedding_dimensions = @dimensions
            FROM provider_defaults d
            WHERE d.owner_user_id IS NULL
              AND p.id = d.default_embedding_provider_id
            """, command =>
        {
            command.Parameters.AddWithValue("model", model);
            command.Parameters.AddWithValue("dimensions", dimensions);
        });

        internal async Task<Guid> InsertConversationAsync(Guid ownerId, Guid agentId, string title)
        {
            var id = Guid.NewGuid();
            await InsertConversationRowAsync(ownerId, agentId, id, title);
            return id;
        }

        internal async Task<Guid> InsertMessageAsync(
            Guid agentId,
            Guid conversationId,
            string role,
            string content,
            DateTime? createdAt = null)
        {
            var ownerId = agentId == AgentOtherOwner ? OwnerB : OwnerA;
            var id = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                VALUES (@id, @owner_id, @conversation_id, @role, @content, @created_at)
                """, command =>
            {
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("owner_id", ownerId);
                command.Parameters.AddWithValue("conversation_id", conversationId);
                command.Parameters.AddWithValue("role", role);
                command.Parameters.AddWithValue("content", content);
                command.Parameters.AddWithValue("created_at", createdAt ?? DateTime.UtcNow);
            });
            return id;
        }

        internal Task UpdateMessageAsync(Guid id, string content) => ExecuteAsync(
            "UPDATE messages SET content = @content WHERE id = @id", command =>
            {
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("content", content);
            });

        internal Task InsertAttachedFileAsync(
            Guid messageId, string name, string kind, string mediaType,
            byte[] content, int ordinal) => ExecuteAsync("""
            INSERT INTO message_attachments (
                id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                original_file_name, kind, media_type, byte_length, sha256, content,
                workspace_relative_path, attached_at)
            VALUES (@id, @owner, @agent, @conversation, @message, @ordinal,
                @name, @kind, @media, @length, @sha256, @content, @path, clock_timestamp())
            """, command =>
            {
                var id = Guid.NewGuid();
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("owner", OwnerA);
                command.Parameters.AddWithValue("agent", AgentA);
                command.Parameters.AddWithValue("conversation", ConversationA);
                command.Parameters.AddWithValue("message", messageId);
                command.Parameters.AddWithValue("ordinal", ordinal);
                command.Parameters.AddWithValue("name", name);
                command.Parameters.AddWithValue("kind", kind);
                command.Parameters.AddWithValue("media", mediaType);
                command.Parameters.AddWithValue("length", content.LongLength);
                command.Parameters.AddWithValue("sha256", SHA256.HashData(content));
                command.Parameters.AddWithValue("content", content);
                command.Parameters.AddWithValue("path", $"inbox/{id:D}/{name}");
            });

        internal Task HideMessageAsync(Guid sourceId) => ExecuteAsync(
            "UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@id",
            command => command.Parameters.AddWithValue("id", sourceId));

        internal async Task<(int FailureAttempts, bool Quarantined, DateTime AvailableAt)> ReadJobAsync(Guid sourceId)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT failure_attempts, quarantined_at IS NOT NULL, available_at FROM memory_index_jobs WHERE source_message_id=@id", connection);
            command.Parameters.AddWithValue("id", sourceId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetInt32(0), reader.GetBoolean(1), reader.GetDateTime(2));
        }

        internal async Task<bool> JobExistsAsync(Guid sourceId) => (long)await ScalarAsync(
            "SELECT count(*) FROM memory_index_jobs WHERE source_message_id = @id",
            command => command.Parameters.AddWithValue("id", sourceId)) > 0;

        internal Task PrioritizeJobsAsync(Guid sourceId) => ExecuteAsync("""
            UPDATE memory_index_jobs
            SET available_at = CASE WHEN source_message_id = @id THEN clock_timestamp()
                                    ELSE clock_timestamp() + interval '1 hour' END,
                locked_at = NULL
            """, command => command.Parameters.AddWithValue("id", sourceId));

        internal Task PrioritizeScopedJobsAsync() => ExecuteAsync("""
            UPDATE memory_index_jobs j
            SET available_at = CASE WHEN EXISTS (
                    SELECT 1 FROM messages m
                    JOIN conversations c ON c.id = m.conversation_id AND c.owner_user_id = m.owner_user_id
                    WHERE m.id = j.source_message_id
                      AND m.owner_user_id = @owner_id AND c.agent_id = @agent_id)
                THEN clock_timestamp() ELSE clock_timestamp() + interval '1 hour' END,
                locked_at = NULL
            """, command =>
        {
            command.Parameters.AddWithValue("owner_id", OwnerA);
            command.Parameters.AddWithValue("agent_id", AgentA);
        });

        internal Task PrioritizeFixtureJobsAsync() => ExecuteAsync("""
            UPDATE memory_index_jobs j
            SET available_at = CASE WHEN EXISTS (
                    SELECT 1 FROM messages m
                    WHERE m.id = j.source_message_id AND m.owner_user_id = ANY(@ids))
                THEN clock_timestamp() ELSE clock_timestamp() + interval '1 hour' END,
                locked_at = NULL
            """, command => command.Parameters.AddWithValue("ids", new[] { OwnerA, OwnerB }));

        internal async Task<bool> MemoryExistsAsync(Guid sourceId) => (long)await ScalarAsync(
            "SELECT count(*) FROM agent_memories WHERE source_message_id = @id",
            command => command.Parameters.AddWithValue("id", sourceId)) > 0;

        internal async Task<Guid> ReadMemoryIdAsync(Guid sourceId) => (Guid)await ScalarAsync(
            "SELECT memory_id FROM agent_memories WHERE source_message_id = @id",
            command => command.Parameters.AddWithValue("id", sourceId));

        // As a repair of a malformed vector leaves it, and the migration to schema 77: no vector, and a job that keeps the id.
        internal Task LoseVectorAsync(Guid sourceId, Guid memoryId) => ExecuteAsync("""
            INSERT INTO memory_index_jobs (source_message_id, memory_id) VALUES (@source, @memory);
            DELETE FROM agent_memories WHERE source_message_id=@source;
            """, command =>
        {
            command.Parameters.AddWithValue("source", sourceId);
            command.Parameters.AddWithValue("memory", memoryId);
        });

        internal async Task<(byte[] Hash, string Provider, string Model, int Dimensions, string Content)> ReadMemoryMetadataAsync(Guid sourceId)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT content_hash, embedding_provider, embedding_model, embedding_dimensions, content FROM agent_memories WHERE source_message_id = @id", connection);
            command.Parameters.AddWithValue("id", sourceId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetFieldValue<byte[]>(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4));
        }

        internal async Task<long> CountScopedMemoriesAsync() => (long)await ScalarAsync(
            "SELECT count(*) FROM agent_memories WHERE owner_user_id = @owner_id AND agent_id = @agent_id",
            command =>
            {
                command.Parameters.AddWithValue("owner_id", OwnerA);
                command.Parameters.AddWithValue("agent_id", AgentA);
            });

        internal async Task<long> CountScopedJobsAndMemoriesAsync() => (long)await ScalarAsync("""
            SELECT count(*)
            FROM messages m
            JOIN conversations c ON c.id = m.conversation_id AND c.owner_user_id = m.owner_user_id
            WHERE m.owner_user_id = @owner_id AND c.agent_id = @agent_id
              AND m.role IN ('user', 'assistant')
            """, command =>
        {
            command.Parameters.AddWithValue("owner_id", OwnerA);
            command.Parameters.AddWithValue("agent_id", AgentA);
        });

        internal async Task InsertCompactionAsync()
        {
            await ExecuteAsync("""
                INSERT INTO conversation_compactions (
                    id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id,
                    cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest,
                    output_rendered_tokens, model, content, error, created_at, completed_at,
                    provider_name, provider_type, provider_base_url, provider_model,
                    provider_request_timeout_seconds)
                VALUES (
                    @id, @owner_id, @conversation_id, 'failed', 'ordinary_turn', @cutoff_source_id,
                    clock_timestamp(), 1, 1, @digest, NULL, 'summary-model', NULL, 'test failure',
                    clock_timestamp(), clock_timestamp(), 'summary', 'llama.cpp',
                    'http://provider.invalid/', 'summary-model', 30)
                """, command =>
            {
                command.Parameters.AddWithValue("id", Guid.NewGuid());
                command.Parameters.AddWithValue("owner_id", OwnerA);
                command.Parameters.AddWithValue("conversation_id", ConversationA);
                command.Parameters.AddWithValue("cutoff_source_id", Guid.NewGuid());
                command.Parameters.AddWithValue("digest", new string('a', 64));
            });
        }

        private Task InsertAgentAsync(Guid ownerId, Guid agentId, string name) => ExecuteAsync(
            "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner_id, @name, '')",
            command =>
            {
                command.Parameters.AddWithValue("id", agentId);
                command.Parameters.AddWithValue("owner_id", ownerId);
                command.Parameters.AddWithValue("name", name);
            });

        internal Task MakeHeartbeatAsync(Guid conversationId) => ExecuteAsync("""
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, isolated, next_run_at, kind)
            SELECT gen_random_uuid(), owner_user_id, agent_id, id, 'Look around.', 3600, 600, TRUE, clock_timestamp(), 'heartbeat' FROM conversations WHERE id=@id
            """, command => command.Parameters.AddWithValue("id", conversationId));

        private Task InsertConversationRowAsync(Guid ownerId, Guid agentId, Guid conversationId, string title) => ExecuteAsync(
            "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner_id, @agent_id, @title)",
            command =>
            {
                command.Parameters.AddWithValue("id", conversationId);
                command.Parameters.AddWithValue("owner_id", ownerId);
                command.Parameters.AddWithValue("agent_id", agentId);
                command.Parameters.AddWithValue("title", title);
            });

        // Makes the conversation a multi-user channel binding's conversation.
        internal Task BindMultiUserAsync(Guid agentId, Guid conversationId) => ExecuteAsync("""
            INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
            VALUES(@account,@owner,'Multi-user account','cloak','{}','authenticated',TRUE);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                conversation_kind,native_scope_id,native_conversation_id,multi_user)
            VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Multi-user room','group','server','room',TRUE);
            """, command =>
            {
                command.Parameters.AddWithValue("account", Guid.NewGuid());
                command.Parameters.AddWithValue("owner", agentId == AgentOtherOwner ? OwnerB : OwnerA);
                command.Parameters.AddWithValue("agent", agentId);
                command.Parameters.AddWithValue("conversation", conversationId);
            });

        public async Task ExecuteAsync(string sql, Action<NpgsqlCommand> parameters)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            parameters(command);
            await command.ExecuteNonQueryAsync();
        }

        private async Task<object> ScalarAsync(string sql, Action<NpgsqlCommand> parameters)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            parameters(command);
            return (await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await ExecuteAsync(
                "DELETE FROM conversation_compactions WHERE owner_user_id = ANY(@ids)",
                command => command.Parameters.AddWithValue("ids", new[] { OwnerA, OwnerB }));
            await PostgresTestSupport.DeleteUsers(_connectionString, OwnerA, OwnerB);
        }
    }

    /// <summary>One of MemoryStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryStorePostgreSqlCases1
    {
        [PostgreSqlFact]
        public async Task DurableMessages_AreQueuedAndIndexedWithoutCallingProviderOnWrite()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var handler = new EmbeddingHandler(_ => [1, 0, 0]);
                var store = fixture.Store(handler);

                var sourceId = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "remember alpha");

                Assert.Equal(0, handler.CallCount);
                Assert.True(await fixture.JobExistsAsync(sourceId));
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                Assert.Equal(1, handler.CallCount);
                Assert.False(await fixture.JobExistsAsync(sourceId));
                Assert.True(await fixture.MemoryExistsAsync(sourceId));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        // Pause on provider outage: an embedding provider that is down defers index jobs to the outage's next attempt without
        // spending their bounded retries (eight failures quarantine a job), and they are indexed once it answers.
        [PostgreSqlFact]
        public async Task IndexJobsWaitForADownEmbeddingProviderWithoutSpendingAttempts()
        {
            var fixture = await Fixture.CreateAsync();
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var probe = new ProviderOutageTests.ScriptedProbe();
            await using var tracker = new ProviderOutageTracker(probe, new ProviderOutageTests.RecordingOutageStore(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderOutageTracker>.Instance, time);
            try
            {
                var down = true;
                var embeddings = new EmbeddingHandler(_ => [1, 0, 0]);
                var handler = new DelegatingStub(async (request, token) => down
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }
                    : await embeddings.SendForTestAsync(request, token));
                var store = fixture.Store(handler, tracker);
                var sourceId = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "remember beta");
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    await fixture.PrioritizeJobsAsync(sourceId);
                    // The pass ends with it, so the other waiting messages are not claimed one by one.
                    Assert.False(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                    Assert.InRange(store.NextIndexJobDue!.Value, BackgroundProviderLoadGate.RecheckDelay, TimeSpan.FromMinutes(5));
                }
                var job = await fixture.ReadJobAsync(sourceId);
                Assert.Equal((0, false), (job.FailureAttempts, job.Quarantined));
                var outage = Assert.Single(tracker.Current());
                Assert.Equal("HTTP 503", outage.Failure);
                Assert.True(job.AvailableAt >= outage.NextAttemptAt.AddMilliseconds(-1));
                // Only the call that found it down reached the provider: later jobs waited without calling it.
                Assert.Equal(1, handler.CallCount);

                down = false;
                probe.Next(outage.ProviderId, ProviderProbeResult.Up(new ProviderConfig(outage.ProviderId, null, outage.ProviderName,
                    ProviderTypes.LlamaCpp, null, "m", TimeSpan.FromSeconds(1), true, 0)));
                await ProviderOutageTests.Armed(time, tracker, outage.ProviderId);
                time.Advance(TimeSpan.FromSeconds(30));
                await ProviderOutageTests.Eventually(() => !tracker.IsDown(outage.ProviderId));
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                Assert.True(await fixture.MemoryExistsAsync(sourceId));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        // One provider for conversations and embeddings: a failing embedding route holds the indexing alone and pauses no
        // conversation, while a server that cannot be reached is down for both.
        [PostgreSqlFact]
        public async Task AFailingEmbeddingRouteOfAProviderThatAlsoChatsHoldsOnlyTheIndexing()
        {
            var fixture = await Fixture.CreateAsync();
            await using var tracker = new ProviderOutageTracker(new ProviderOutageTests.ScriptedProbe(), new ProviderOutageTests.RecordingOutageStore(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderOutageTracker>.Instance, new ManualTimeProvider(DateTimeOffset.UtcNow));
            try
            {
                await fixture.ExecuteAsync("""
                    UPDATE providers p SET configuration=p.configuration || '{"useFor": ["conversations", "embeddings"]}'
                    FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id
                    """, _ => { });
                var handler = new DelegatingStub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }));
                var store = fixture.Store(handler, tracker);
                var sourceId = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "remember gamma");
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    await fixture.PrioritizeJobsAsync(sourceId);
                    // The pass ends with it, so the other waiting messages are not claimed one by one.
                    Assert.False(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                    Assert.InRange(store.NextIndexJobDue!.Value, BackgroundProviderLoadGate.RecheckDelay, TimeSpan.FromMinutes(5));
                }
                Assert.Empty(tracker.Current());
                Assert.Equal(1, handler.CallCount);
                var job = await fixture.ReadJobAsync(sourceId);
                Assert.Equal((0, false), (job.FailureAttempts, job.Quarantined));
                Assert.InRange(job.AvailableAt, DateTime.UtcNow, DateTime.UtcNow + MemoryStore.EmbeddingHold);

                var unreachable = fixture.Store(new DelegatingStub((_, _) => throw new HttpRequestException("connection refused")), tracker);
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.False(await unreachable.ProcessNextIndexJobAsync(CancellationToken.None));
                Assert.Single(tracker.Current());
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        // Owner decision 2026-11-10 (MultiUserMemoryLookups): a multi-user channel cannot look memory up, but what was said there
        // is still indexed and the agent's memory_search recalls it in the owner's private conversations.
        [PostgreSqlFact]
        public async Task MultiUserChannelMessagesAreIndexedAndRecalledElsewhere()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
                await fixture.BindMultiUserAsync(fixture.AgentA, fixture.ConversationA);
                var sourceId = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "The team picnic moved to Saturday.");
                Assert.True(await fixture.JobExistsAsync(sourceId));
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                Assert.Equal("The team picnic moved to Saturday.", Assert.Single(await store.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "picnic", 10, CancellationToken.None)).Content);
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task AttachedTextAndBinaryMetadataAreReindexedWithTheMessage()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var handler = new EmbeddingHandler(_ => [1, 0, 0]);
                var store = fixture.Store(handler);
                var sourceId = await fixture.InsertMessageAsync(
                    fixture.AgentA, fixture.ConversationA, "user", "Please remember these files.");
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));

                await fixture.InsertAttachedFileAsync(
                    sourceId, "profile.txt", "file", "text/plain",
                    Encoding.UTF8.GetBytes("My birthday is February 8th."), 0);
                await fixture.InsertAttachedFileAsync(
                    sourceId, "portrait.png", "image", "image/png",
                    [0x89, 0x50, 0x4E, 0x47], 1);

                Assert.True(await fixture.JobExistsAsync(sourceId));
                Assert.Empty(await store.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "birthday", 10, CancellationToken.None));
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                var memory = await fixture.ReadMemoryMetadataAsync(sourceId);
                Assert.Contains("My birthday is February 8th.", memory.Content, StringComparison.Ordinal);
                Assert.Contains("name: portrait.png", memory.Content, StringComparison.Ordinal);
                Assert.Contains("kind: image", memory.Content, StringComparison.Ordinal);
                Assert.Equal("title: none | text: " + memory.Content, handler.Inputs[^1]);
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task StaleContentAndEmbeddingModel_AreRegenerated()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var firstHandler = new EmbeddingHandler(_ => [1, 0, 0]);
                var firstStore = fixture.Store(firstHandler);
                var sourceId = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "assistant", "first value");
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await firstStore.ProcessNextIndexJobAsync(CancellationToken.None));
                var original = await fixture.ReadMemoryMetadataAsync(sourceId);

                await fixture.UpdateMessageAsync(sourceId, "changed value");
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await firstStore.ProcessNextIndexJobAsync(CancellationToken.None));
                var changed = await fixture.ReadMemoryMetadataAsync(sourceId);
                Assert.NotEqual(Convert.ToHexString(original.Hash), Convert.ToHexString(changed.Hash));
                Assert.Equal("changed value", changed.Content);

                await fixture.UpdateDefaultEmbeddingProviderAsync("embedding-v2", 3);
                var secondHandler = new EmbeddingHandler(_ => [0, 1, 0]);
                var secondStore = fixture.Store(secondHandler);
                await secondStore.EnqueueBackfillAsync(CancellationToken.None);
                Assert.True(await fixture.JobExistsAsync(sourceId));
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await secondStore.ProcessNextIndexJobAsync(CancellationToken.None));
                var regenerated = await fixture.ReadMemoryMetadataAsync(sourceId);
                Assert.Equal("embedding-v2", regenerated.Model);
                Assert.Equal(1, secondHandler.CallCount);
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task DefaultProviderIdentityChange_QueuesEveryOwnersMemory_AndExcludesItUntilRegenerated()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var initialHandler = new EmbeddingHandler(_ => [1, 0, 0]);
                var initialStore = fixture.Store(initialHandler);
                var sourceId = await fixture.InsertMessageAsync(
                    fixture.AgentA, fixture.ConversationA, "user", "owner alpha");
                var otherSourceId = await fixture.InsertMessageAsync(
                    fixture.AgentOtherOwner, fixture.ConversationOtherOwner, "user", "other alpha");
                await fixture.PrioritizeFixtureJobsAsync();
                while (await initialStore.ProcessNextIndexJobAsync(CancellationToken.None)) { }

                var original = await fixture.ReadMemoryMetadataAsync(sourceId);
                var replacementProviderId = await fixture.ReplaceDefaultEmbeddingProviderAsync();
                var replacementHandler = new EmbeddingHandler(_ => [0, 1, 0]);
                var replacementStore = fixture.Store(replacementHandler);

                await replacementStore.EnqueueBackfillAsync(CancellationToken.None);

                Assert.Equal(0, replacementHandler.CallCount);
                // One shared embedding service: its change affects both owners, and each only ever sees its own memories.
                Assert.True(await fixture.JobExistsAsync(sourceId));
                Assert.True(await fixture.JobExistsAsync(otherSourceId));
                Assert.Empty(await replacementStore.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None));
                Assert.Equal(1, replacementHandler.CallCount);

                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await replacementStore.ProcessNextIndexJobAsync(CancellationToken.None));
                var regenerated = await fixture.ReadMemoryMetadataAsync(sourceId);
                Assert.NotEqual(original.Provider, regenerated.Provider);
                Assert.Equal(replacementProviderId.ToString("D"), regenerated.Provider);
                Assert.Equal("owner alpha", Assert.Single(await replacementStore.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None)).Content);
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task ModelAndDimensionChange_QueuesMemory_AndExcludesIncompatibleVectorUntilRegenerated()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var initialStore = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
                var sourceId = await fixture.InsertMessageAsync(
                    fixture.AgentA, fixture.ConversationA, "assistant", "dimension alpha");
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await initialStore.ProcessNextIndexJobAsync(CancellationToken.None));

                await fixture.UpdateDefaultEmbeddingProviderAsync("embedding-v4", 4);
                var changedHandler = new EmbeddingHandler(_ => [0, 1, 0, 0]);
                var changedStore = fixture.Store(changedHandler);
                await changedStore.EnqueueBackfillAsync(CancellationToken.None);

                Assert.Equal(0, changedHandler.CallCount);
                Assert.True(await fixture.JobExistsAsync(sourceId));
                Assert.Empty(await changedStore.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None));
                Assert.Equal(1, changedHandler.CallCount);

                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await changedStore.ProcessNextIndexJobAsync(CancellationToken.None));
                var regenerated = await fixture.ReadMemoryMetadataAsync(sourceId);
                Assert.Equal("embedding-v4", regenerated.Model);
                Assert.Equal(4, regenerated.Dimensions);
                Assert.Single(await changedStore.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task Search_RanksHybridEvidenceAndSuppressesDuplicatesAndConversationMonopoly()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var handler = new EmbeddingHandler(input => input == "alpha target" ? [1, 0, 0] : [0.9f, 0.1f, 0]);
                var store = fixture.Store(handler);
                var conversationB = await fixture.InsertConversationAsync(fixture.OwnerA, fixture.AgentA, "second");

                foreach (var (conversation, content, createdAt) in new[]
                {
                    (fixture.ConversationA, "alpha target exact", DateTime.UtcNow.AddDays(-5)),
                    (fixture.ConversationA, "alpha target exact", DateTime.UtcNow.AddDays(-4)),
                    (fixture.ConversationA, "alpha target detail one", DateTime.UtcNow.AddDays(-3)),
                    (fixture.ConversationA, "alpha target detail two", DateTime.UtcNow.AddDays(-2)),
                    (conversationB, "alpha target from another conversation", DateTime.UtcNow.AddDays(-1))
                })
                {
                    await fixture.InsertMessageAsync(fixture.AgentA, conversation, "user", content, createdAt);
                }
                await fixture.PrioritizeScopedJobsAsync();
                while (await store.ProcessNextIndexJobAsync(CancellationToken.None)) { }

                var results = await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "alpha target", 5, CancellationToken.None);

                Assert.Equal(3, results.Count);
                Assert.Equal(results.Count, results.Select(result => result.Content).Distinct(StringComparer.Ordinal).Count());
                Assert.Equal(2, results.Count(result => result.ConversationId == fixture.ConversationA));
                Assert.Contains(results, result => result.ConversationId == conversationB);
                Assert.All(results, result =>
                {
                    Assert.True(double.IsFinite(result.Score));
                    Assert.True(double.IsFinite(result.SemanticScore));
                    Assert.InRange(result.LexicalScore, 0, 1);
                    Assert.InRange(result.RecencyScore, 0, 1);
                    Assert.Contains("alpha", result.MatchedTerms);
                    Assert.Contains("target", result.MatchedTerms);
                });
                Assert.True(results.Zip(results.Skip(1), (left, right) => left.Score >= right.Score).All(value => value));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task GetReadsAuthoritativeMessageAndSearchAndGetEnforceOwnerAgentScope()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var handler = new EmbeddingHandler(_ => [1, 0, 0]);
                var store = fixture.Store(handler);
                var sourceId = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "private alpha");
                await fixture.InsertMessageAsync(fixture.AgentB, fixture.ConversationB, "user", "other-agent alpha");
                await fixture.InsertMessageAsync(fixture.AgentOtherOwner, fixture.ConversationOtherOwner, "user", "other-owner alpha");
                await fixture.PrioritizeFixtureJobsAsync();
                while (await store.ProcessNextIndexJobAsync(CancellationToken.None)) { }
                var memoryId = await fixture.ReadMemoryIdAsync(sourceId);

                var own = await store.GetAsync(fixture.OwnerA, fixture.AgentA, memoryId, CancellationToken.None);
                Assert.NotNull(own);
                Assert.Equal(sourceId, own.SourceMessageId);
                Assert.Equal("private alpha", own.Content);
                Assert.Null(await store.GetAsync(fixture.OwnerA, fixture.AgentB, memoryId, CancellationToken.None));
                Assert.Null(await store.GetAsync(fixture.OwnerB, fixture.AgentOtherOwner, memoryId, CancellationToken.None));

                var ownResults = await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None);
                Assert.Single(ownResults);
                Assert.Equal("private alpha", ownResults[0].Content);
                Assert.DoesNotContain(ownResults, result => result.Content.Contains("other-", StringComparison.Ordinal));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task AMessageWithoutItsVectorKeepsItsNeutralIdAndRebuildsAttachmentProjectionForGet()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
                var sourceId = await fixture.InsertMessageAsync(
                    fixture.AgentA, fixture.ConversationA, "user", "archived reference");
                await fixture.InsertAttachedFileAsync(sourceId, "facts.txt", "file", "text/plain",
                    Encoding.UTF8.GetBytes("The durable detail is forty-two."), 0);
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                var memoryId = await fixture.ReadMemoryIdAsync(sourceId);

                await fixture.LoseVectorAsync(sourceId, memoryId);

                var recalled = await store.GetAsync(
                    fixture.OwnerA, fixture.AgentA, memoryId, CancellationToken.None);
                Assert.NotNull(recalled);
                Assert.Equal(memoryId, recalled.Id);
                Assert.Equal(sourceId, recalled.SourceMessageId);
                Assert.Contains("facts.txt", recalled.Content, StringComparison.Ordinal);
                Assert.Contains("The durable detail is forty-two.", recalled.Content,
                    StringComparison.Ordinal);
                Assert.False(await fixture.MemoryExistsAsync(sourceId));

                await fixture.UpdateMessageAsync(sourceId, "corrected archived reference");
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                Assert.Equal(memoryId, await fixture.ReadMemoryIdAsync(sourceId));
                var reactivated = await store.GetAsync(
                    fixture.OwnerA, fixture.AgentA, memoryId, CancellationToken.None);
                Assert.NotNull(reactivated);
                Assert.Contains("corrected archived reference", reactivated.Content,
                    StringComparison.Ordinal);
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task ForgetSuppressionRemovesFallbackRecallWithoutDeletingConversationOrIndex()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
                var sourceId = await fixture.InsertMessageAsync(
                    fixture.AgentA, fixture.ConversationA, "user", "obsolete Seattle residence");
                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                var memoryId = await fixture.ReadMemoryIdAsync(sourceId);
                var queue = new MemoryEditQueue(InstanceScope.ConnectionString!);
                await queue.EnqueueAsync(
                    fixture.OwnerA, fixture.AgentA, MemoryEditAction.Forget,
                    "Forget that Seattle is the current residence.");
                var claim = await queue.ClaimBatchAsync(10);

                Assert.True(await queue.ApplyAndCompleteAsync(
                    claim, [], [], [sourceId], [new(sourceId, "obsolete Seattle residence")]));

                Assert.Null(await store.GetAsync(
                    fixture.OwnerA, fixture.AgentA, memoryId, CancellationToken.None));
                Assert.Empty(await store.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "Seattle residence", 10, CancellationToken.None));
                Assert.Empty(await store.SearchLexicalAsync(
                    fixture.OwnerA, fixture.AgentA, "Seattle residence", 10, CancellationToken.None));
                Assert.True(await fixture.MemoryExistsAsync(sourceId));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task ForgetSuppressionCoversConversationMessagesBeforeAndAfterIndexing()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
                var sourceId = await fixture.InsertMessageAsync(
                    fixture.AgentA, fixture.ConversationA, "user", "obsolete Tucson residence");
                var source = Assert.Single(await store.SearchLexicalAsync(
                    fixture.OwnerA, fixture.AgentA, "Tucson residence", 10, CancellationToken.None));
                Assert.Equal(sourceId, source.SuppressionId);
                Assert.False(await fixture.MemoryExistsAsync(sourceId));

                var queue = new MemoryEditQueue(InstanceScope.ConnectionString!);
                await queue.EnqueueAsync(
                    fixture.OwnerA, fixture.AgentA, MemoryEditAction.Forget,
                    "Forget that Tucson is the current residence.");
                var claim = await queue.ClaimBatchAsync(10);
                Assert.True(await queue.ApplyAndCompleteAsync(
                    claim, [], [], [sourceId], [new(sourceId, source.Content)]));
                Assert.Empty(await store.SearchLexicalAsync(
                    fixture.OwnerA, fixture.AgentA, "Tucson residence", 10, CancellationToken.None));

                await fixture.PrioritizeJobsAsync(sourceId);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                var memoryId = await fixture.ReadMemoryIdAsync(sourceId);
                Assert.Null(await store.GetAsync(
                    fixture.OwnerA, fixture.AgentA, memoryId, CancellationToken.None));
                Assert.Empty(await store.SearchAsync(
                    fixture.OwnerA, fixture.AgentA, "Tucson residence", 10, CancellationToken.None));
                Assert.True(await fixture.MemoryExistsAsync(sourceId));
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }
    }

    /// <summary>One of MemoryStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryStorePostgreSqlCases2
    {
        [PostgreSqlFact]
        public async Task OnlyDurableUserAndAssistantMessagesEnterTheIndexRecordSet()
        {
            var fixture = await Fixture.CreateAsync();
            try
            {
                var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
                await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "durable user");
                await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "assistant", "durable assistant");
                await fixture.InsertCompactionAsync();
                await fixture.PrioritizeScopedJobsAsync();
                while (await store.ProcessNextIndexJobAsync(CancellationToken.None)) { }

                Assert.Equal(2, await fixture.CountScopedMemoriesAsync());
                Assert.Equal(2, await fixture.CountScopedJobsAndMemoriesAsync());
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }

        [PostgreSqlFact]
        public async Task AReplacedIndexLeaseCannotPublishFromAnOlderStatementSnapshot()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "Original fact.");
            var initialStore = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
            await fixture.PrioritizeJobsAsync(source);
            Assert.True(await initialStore.ProcessNextIndexJobAsync(TestContext.Current.CancellationToken));
            await fixture.UpdateMessageAsync(source, "Corrected fact requiring a new vector.");
            await fixture.PrioritizeJobsAsync(source);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new ControlledEmbeddingHandler(async cancellation =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
                return [0, 1, 0];
            });
            var store = fixture.Store(handler);
            var work = store.ProcessNextIndexJobAsync(token);
            try
            {
                await entered.Task.WaitAsync(token);
                await using var replacement = new NpgsqlConnection(InstanceScope.ConnectionString!);
                await replacement.OpenAsync(token);
                var newLease = Guid.NewGuid();
                await using (var transaction = await replacement.BeginTransactionAsync(token))
                {
                    await using (var change = new NpgsqlCommand("""
                        UPDATE memory_index_jobs SET lease_id=@lease,locked_at=clock_timestamp()
                        WHERE source_message_id=@source;
                        """, replacement, transaction))
                    {
                        change.Parameters.AddWithValue("lease", newLease);
                        change.Parameters.AddWithValue("source", source);
                        Assert.Equal(1, await change.ExecuteNonQueryAsync(token));
                    }
                    release.TrySetResult();
                    await using var monitor = new NpgsqlConnection(InstanceScope.ConnectionString!);
                    await monitor.OpenAsync(token);
                    await using var blocked = new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE @blocker=ANY(pg_blocking_pids(pid)));
                        """, monitor);
                    blocked.Parameters.AddWithValue("blocker", replacement.ProcessID);
                    while (await blocked.ExecuteScalarAsync(token) is not true) await Task.Delay(10, token);
                    // Previously the upsert could commit while seeing the old lease,
                    // then block only while deleting the job. The lease fence must
                    // instead block publication itself before any stale output lands.
                    await using (var value = new NpgsqlCommand("SELECT content FROM agent_memories WHERE source_message_id=@source", monitor))
                    {
                        value.Parameters.AddWithValue("source", source);
                        Assert.Equal("Original fact.", await value.ExecuteScalarAsync(token));
                    }
                    await transaction.CommitAsync(token);
                }
                Assert.True(await work);
                Assert.Equal("Original fact.", (await fixture.ReadMemoryMetadataAsync(source)).Content);
                await using var job = new NpgsqlCommand("SELECT lease_id FROM memory_index_jobs WHERE source_message_id=@source", replacement);
                job.Parameters.AddWithValue("source", source);
                Assert.Equal(newLease, await job.ExecuteScalarAsync(token));
            }
            finally
            {
                release.TrySetResult();
                await deadline.CancelAsync();
                try { await work; }
                catch (OperationCanceledException) { }
            }
        }

        [PostgreSqlFact]
        public async Task InvalidProviderDiagnosticDoesNotLeaveTheIndexJobLocked()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "Durable factual input.");
            await fixture.PrioritizeJobsAsync(source);
            var handler = new ControlledEmbeddingHandler(_ => Task.FromException<float[]>(
                new HttpRequestException("provider failed\0" + new string((char)0xd800, 1))));
            Assert.True(await fixture.Store(handler).ProcessNextIndexJobAsync(TestContext.Current.CancellationToken));
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT last_error,locked_at,lease_id,attempts FROM memory_index_jobs WHERE source_message_id=@source;
                """, connection);
            command.Parameters.AddWithValue("source", source);
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.True(TextBounds.IsPersistable(reader.GetString(0)));
            Assert.Equal("Embedding transport is unavailable.", reader.GetString(0));
            Assert.DoesNotContain("provider failed", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.IsDBNull(2));
            Assert.Equal(1, reader.GetInt64(3));
        }

        [PostgreSqlFact]
        public async Task PermanentFailureRetainsHistoricalAttemptsAndScopedRecoveryIsAtomic()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "source one");
            var pending = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "source two");
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!); await connection.OpenAsync();
            await using (var historical = new NpgsqlCommand("UPDATE memory_index_jobs SET attempts=7048 WHERE source_message_id=@source", connection))
            { historical.Parameters.AddWithValue("source", source); await historical.ExecuteNonQueryAsync(); }
            var store = fixture.Store(new ResponseHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            { Content = new StringContent("{\"error\":{\"message\":\"private content\"}}", Encoding.UTF8, "application/json") })));
            await fixture.PrioritizeJobsAsync(source); Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
            var status = Assert.IsType<MemoryStore.IndexStatus>(await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA));
            Assert.Equal(1, status.Quarantined); var failure = Assert.Single(status.Failures);
            Assert.Equal(1, failure.Attempts); Assert.Equal(7049, failure.HistoricalAttempts); Assert.Equal("permanent", failure.FailureKind);
            Assert.Equal("http_400", failure.ErrorCode); Assert.DoesNotContain("private", failure.Error);
            // The source is named for its owner by conversation, author and time, never by its text; nothing is searchable yet.
            Assert.Equal((source, fixture.ConversationA, "user"), (failure.SourceMessageId, failure.ConversationId, failure.Role));
            Assert.False(string.IsNullOrEmpty(failure.ConversationTitle));
            Assert.InRange(failure.MessageCreatedAt, DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(0, status.Indexed);
            Assert.Equal(1, (await new MemoryMaintenanceStore(InstanceScope.ConnectionString!, TimeProvider.System)
                .GetStatusAsync(fixture.OwnerA, fixture.AgentA)).QuarantinedIndexSources);
            Assert.Equal(MemoryStore.IndexRetryResult.NotFound, await store.RetryQuarantinedAsync(fixture.OwnerB, fixture.AgentA, [source]));
            Assert.Equal(MemoryStore.IndexRetryResult.Conflict, await store.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source, pending]));
            Assert.Single((await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA))!.Failures);
            Assert.Equal(MemoryStore.IndexRetryResult.Retried, await store.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source]));
            status = Assert.IsType<MemoryStore.IndexStatus>(await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA));
            Assert.Equal(0, status.Quarantined); Assert.Empty(status.Failures); Assert.Equal(0, status.Retrying);
            Assert.Equal(MemoryStore.IndexRetryResult.Conflict, await store.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source]));
        }

        // A rewound message and a heartbeat's beat are never recalled, so the index worker settles their jobs without
        // embedding them and the pending count reported to a run does not count them.
        [PostgreSqlFact]
        public async Task HiddenMessagesAreNeitherEmbeddedNorCountedPending()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [1, 0, 0]);
            var store = fixture.Store(handler);
            var visible = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "visible pending");
            var hidden = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "rewound pending");
            await fixture.HideMessageAsync(hidden);
            var beats = await fixture.InsertConversationAsync(fixture.OwnerA, fixture.AgentA, AgentHeartbeat.ConversationTitle);
            await fixture.MakeHeartbeatAsync(beats);
            var beat = await fixture.InsertMessageAsync(fixture.AgentA, beats, "user", "beat pending");
            Assert.True(await fixture.JobExistsAsync(hidden) && await fixture.JobExistsAsync(beat));
            Assert.Equal(1, await store.CountPendingIndexMessagesAsync(fixture.OwnerA, fixture.AgentA, Guid.Empty, CancellationToken.None));

            foreach (var unread in new[] { hidden, beat })
            {
                await fixture.PrioritizeJobsAsync(unread);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                Assert.Equal(0, handler.CallCount);
                Assert.False(await fixture.JobExistsAsync(unread));
                Assert.False(await fixture.MemoryExistsAsync(unread));
            }
            Assert.True(await fixture.JobExistsAsync(visible));
        }

        // "Searchable" on the Memory status page: what recall finds now, not what the index stores.
        [PostgreSqlFact]
        public async Task TheIndexStatusCountsOnlyMessagesRecallCanFindNow()
        {
            await using var fixture = await Fixture.CreateAsync();
            var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
            async Task<long> IndexedAsync() => (await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA))!.Indexed;
            var first = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "first indexed");
            var second = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "second indexed");
            foreach (var source in new[] { first, second })
            {
                await fixture.PrioritizeJobsAsync(source);
                Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
            }
            Assert.Equal(2, await IndexedAsync());

            await fixture.HideMessageAsync(first);
            Assert.Equal(1, await IndexedAsync());

            await fixture.UpdateMessageAsync(second, "second changed");
            Assert.True(await fixture.JobExistsAsync(second));
            Assert.Equal(0, await IndexedAsync());
            await fixture.PrioritizeJobsAsync(second);
            Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
            Assert.Equal(1, await IndexedAsync());

            // Another embedding model: every stored vector waits for the rebuild, before a sweep has queued one.
            await fixture.UpdateDefaultEmbeddingProviderAsync("another model", 3);
            Assert.True(await fixture.MemoryExistsAsync(second));
            Assert.Equal(0, await IndexedAsync());
        }

        [PostgreSqlFact]
        public async Task TransientFailuresStopAtEightAndSourceChangesResetQuarantine()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "source");
            var store = fixture.Store(new ResponseHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = new StringContent("private downstream failure") })));
            // Snapshot invalidation must not continually erase this newly classified budget.
            await store.EnqueueBackfillAsync(CancellationToken.None);
            for (var index = 1; index <= MemoryIndexFailurePolicy.MaxAttempts; index++)
            {
                await fixture.PrioritizeJobsAsync(source); Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
                await store.EnqueueBackfillAsync(CancellationToken.None);
                var status = Assert.IsType<MemoryStore.IndexStatus>(await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA));
                if (index < 8) { Assert.Equal(1, status.Retrying); Assert.Empty(status.Failures); }
                else { var failure = Assert.Single(status.Failures); Assert.Equal(8, failure.Attempts); Assert.Equal("transient", failure.FailureKind); }
            }
            await fixture.PrioritizeJobsAsync(source); Assert.False(await store.ProcessNextIndexJobAsync(CancellationToken.None));
            await fixture.UpdateMessageAsync(source, "corrected source");
            var reset = Assert.IsType<MemoryStore.IndexStatus>(await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA));
            Assert.Equal(0, reset.Quarantined); Assert.Equal(0, reset.Retrying); Assert.Empty(reset.Failures);
        }

        [PostgreSqlFact]
        public async Task AdditionalWindowsRecallOnceAndReplacementRemovesOldChildren()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "chunk source");
            var store = fixture.Store(new ResponseHandler(async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/props", StringComparison.Ordinal)) return JsonResponse("{\"default_generation_settings\":{\"n_ctx\":4}}");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal))
                    return JsonResponse(body.RootElement.GetProperty("content").GetString() == "title: none | text: chunk source" ? "{\"tokens\":[101,2,3,4,102]}" : "{\"tokens\":[101]}");
                var input = body.RootElement.GetProperty("input");
                if (input.ValueKind == JsonValueKind.String)
                {
                    if (input.GetString() == "title: none | text: chunk source") return new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"type\":\"exceed_context_size_error\",\"message\":\"request (5 tokens) exceeds the available context size (4 tokens)\"}}") };
                    return JsonResponse("{\"data\":[{\"index\":0,\"embedding\":[1,0,0]}]}");
                }
                return input.GetArrayLength() == 2 ? JsonResponse("{\"data\":[{\"index\":0,\"embedding\":[-1,0,0]},{\"index\":1,\"embedding\":[1,0,0]}]}") :
                    JsonResponse("{\"data\":[{\"index\":0,\"embedding\":[1,0,0]}]}");
            }));
            await fixture.PrioritizeJobsAsync(source); Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
            var found = Assert.Single(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "probe", 10, CancellationToken.None));
            Assert.Equal("chunk source", found.Content); Assert.Equal(1, found.SemanticScore);
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!); await connection.OpenAsync();
            await using (var children = new NpgsqlCommand("SELECT count(*) FROM agent_memory_embedding_chunks WHERE source_message_id=@source", connection))
            { children.Parameters.AddWithValue("source", source); Assert.Equal(1L, await children.ExecuteScalarAsync()); }
            await fixture.UpdateMessageAsync(source, "tiny revised"); await fixture.PrioritizeJobsAsync(source);
            Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
            await using (var children = new NpgsqlCommand("SELECT count(*) FROM agent_memory_embedding_chunks WHERE source_message_id=@source", connection))
            { children.Parameters.AddWithValue("source", source); Assert.Equal(0L, await children.ExecuteScalarAsync()); }
            var configuration = PostgresTestSupport.Configuration(InstanceScope.ConnectionString!, "ignored", "Ignored");
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration).GetDefaultEmbeddingAsync(fixture.OwnerA, CancellationToken.None));
            await using (var identity = new NpgsqlCommand("SELECT harness_embedding_profile_fingerprint(p) FROM providers p WHERE p.id=@id", connection))
            { identity.Parameters.AddWithValue("id", provider.Id); Assert.Equal(EmbeddingIndexProfile.Fingerprint(provider), (byte[])(await identity.ExecuteScalarAsync())!); }
            await using (var shadow = new NpgsqlCommand("""
                SELECT harness_embedding_profile_fingerprint(embedding_provider.*)
                FROM providers embedding_provider CROSS JOIN agent_memories indexed
                WHERE embedding_provider.id=@id AND indexed.source_message_id=@source;
                """, connection))
            {
                shadow.Parameters.AddWithValue("id", provider.Id); shadow.Parameters.AddWithValue("source", source);
                Assert.Equal(EmbeddingIndexProfile.Fingerprint(provider), (byte[])(await shadow.ExecuteScalarAsync())!);
            }
            await using (var config = new NpgsqlCommand("UPDATE providers SET base_url='http://changed.invalid/prefix/' WHERE id=@id", connection))
            { config.Parameters.AddWithValue("id", provider.Id); await config.ExecuteNonQueryAsync(); }
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.True(await fixture.JobExistsAsync(source)); Assert.Empty(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "probe", 10, CancellationToken.None));
        }

        [PostgreSqlFact]
        public async Task LifetimeAccountingBoundaryFailsClosedWithoutInferenceOrRetry()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "counter boundary");
            await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!); await connection.OpenAsync();
            await using (var boundary = new NpgsqlCommand("UPDATE memory_index_jobs SET attempts=@limit WHERE source_message_id=@source", connection))
            { boundary.Parameters.AddWithValue("limit", ProviderTelemetryContract.MaxJsonSafeInteger); boundary.Parameters.AddWithValue("source", source); await boundary.ExecuteNonQueryAsync(); }
            var handler = new EmbeddingHandler(_ => [1, 0, 0]); var store = fixture.Store(handler);
            await fixture.PrioritizeJobsAsync(source); Assert.False(await store.ProcessNextIndexJobAsync(CancellationToken.None)); Assert.Equal(0, handler.CallCount);
            var failure = Assert.Single((await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA))!.Failures);
            Assert.Equal(ProviderTelemetryContract.MaxJsonSafeInteger, failure.HistoricalAttempts); Assert.Equal("attempts_exhausted", failure.ErrorCode);
            Assert.Equal(MemoryStore.IndexRetryResult.Conflict, await store.RetryQuarantinedAsync(fixture.OwnerA, fixture.AgentA, [source]));
            await fixture.UpdateMessageAsync(source, "changed boundary source"); await fixture.PrioritizeJobsAsync(source);
            Assert.False(await store.ProcessNextIndexJobAsync(CancellationToken.None)); Assert.Equal(0, handler.CallCount);
            Assert.Single((await store.GetIndexStatusAsync(fixture.OwnerA, fixture.AgentA))!.Failures);
        }

        [PostgreSqlFact]
        public async Task ProviderChangeDuringEmbeddingPreventsOldSnapshotPublication()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "pending profile source");
            await fixture.PrioritizeJobsAsync(source);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var store = fixture.Store(new ControlledEmbeddingHandler(async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); return [1, 0, 0]; }));
            var work = store.ProcessNextIndexJobAsync(timeout.Token);
            try
            {
                await entered.Task.WaitAsync(timeout.Token);
                await fixture.UpdateDefaultEmbeddingProviderAsync("changed while embedding", 3);
                release.TrySetResult(); Assert.True(await work);
                Assert.False(await fixture.MemoryExistsAsync(source));
                // The job stays: a change taken back before the next pass starts no sweep that would queue it again.
                Assert.True(await fixture.JobExistsAsync(source));
                await store.EnqueueBackfillAsync(timeout.Token); Assert.True(await fixture.JobExistsAsync(source));
                await fixture.PrioritizeJobsAsync(source);
                Assert.True(await fixture.Store(new EmbeddingHandler(_ => [0, 1, 0])).ProcessNextIndexJobAsync(timeout.Token));
                Assert.Equal("changed while embedding", (await fixture.ReadMemoryMetadataAsync(source)).Model);
            }
            finally { release.TrySetResult(); await timeout.CancelAsync(); try { await work; } catch (OperationCanceledException) { } }
        }

        [PostgreSqlFact]
        public async Task AttachmentChangeDuringEmbeddingPreservesNewQueueAndRejectsStaleProjection()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "pending attachment source");
            await fixture.PrioritizeJobsAsync(source);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var store = fixture.Store(new ControlledEmbeddingHandler(async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); return [1, 0, 0]; }));
            var work = store.ProcessNextIndexJobAsync(timeout.Token);
            try
            {
                await entered.Task.WaitAsync(timeout.Token);
                await fixture.InsertAttachedFileAsync(source, "new.txt", "file", "text/plain", Encoding.UTF8.GetBytes("new authoritative attachment"), 0);
                release.TrySetResult(); Assert.True(await work);
                Assert.False(await fixture.MemoryExistsAsync(source)); Assert.True(await fixture.JobExistsAsync(source));
                await fixture.PrioritizeJobsAsync(source);
                Assert.True(await fixture.Store(new EmbeddingHandler(_ => [0, 1, 0])).ProcessNextIndexJobAsync(timeout.Token));
                Assert.Contains("new authoritative attachment", (await fixture.ReadMemoryMetadataAsync(source)).Content);
            }
            finally { release.TrySetResult(); await timeout.CancelAsync(); try { await work; } catch (OperationCanceledException) { } }
        }

        [PostgreSqlFact]
        public async Task CancelledEmbeddingCannotPublishOrConsumeReplacementLease()
        {
            await using var fixture = await Fixture.CreateAsync();
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "original before cancellation");
            await fixture.PrioritizeJobsAsync(source);
            Assert.True(await fixture.Store(new EmbeddingHandler(_ => [1, 0, 0])).ProcessNextIndexJobAsync(CancellationToken.None));
            await fixture.UpdateMessageAsync(source, "replacement requiring embedding"); await fixture.PrioritizeJobsAsync(source);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            cancel.CancelAfter(TimeSpan.FromSeconds(30));
            var store = fixture.Store(new ControlledEmbeddingHandler(async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return [0, 1, 0]; }));
            var work = store.ProcessNextIndexJobAsync(cancel.Token);
            try
            {
                await entered.Task.WaitAsync(cancel.Token);
                var nextLease = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!); await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using (var replace = new NpgsqlCommand("UPDATE memory_index_jobs SET locked_at=clock_timestamp(),lease_id=@lease WHERE source_message_id=@source", connection))
                { replace.Parameters.AddWithValue("lease", nextLease); replace.Parameters.AddWithValue("source", source); Assert.Equal(1, await replace.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)); }
                await cancel.CancelAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
                Assert.Equal("original before cancellation", (await fixture.ReadMemoryMetadataAsync(source)).Content);
                await using var retained = new NpgsqlCommand("SELECT lease_id FROM memory_index_jobs WHERE source_message_id=@source", connection);
                retained.Parameters.AddWithValue("source", source); Assert.Equal(nextLease, await retained.ExecuteScalarAsync(TestContext.Current.CancellationToken));
            }
            finally { await cancel.CancelAsync(); try { await work; } catch (OperationCanceledException) { } }
        }
    }
}
