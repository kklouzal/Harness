using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private static async Task<long> DreamRunCountAsync(string connectionString, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM memory_maintenance_runs
            WHERE conversation_id=@conversation AND kind='dream';
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static MemoryMaintenanceCoordinator Coordinator(
        Guid ownerId,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> response,
        bool useEmbeddingProvider = false, ProviderConfig? embeddingSnapshot = null,
        ILogger<MemoryMaintenanceCoordinator>? logger = null, string providerType = ProviderTypes.Vllm,
        BackgroundProviderLoadGate? loadGate = null, SkillLearningStore? skillLearning = null)
    {
        var provider = new ProviderConfig(
            Guid.NewGuid(), ownerId, "Maintenance", providerType,
            new Uri("http://provider.invalid/"), "maintenance-model",
            TimeSpan.FromSeconds(30), true, 0,
            EmbeddingDimensions: useEmbeddingProvider ? 2 : null, ConfigurationJson: providerType == ProviderTypes.Vllm
                ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);
        var factory = new TestHttpClientFactory(new TestHandler(response));
        var context = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var adapters = new ProviderAdapterCatalog([
            new VllmProviderAdapter(
                context, new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory)),
            new TensorFoldProviderAdapter(
                new TensorFoldContextService(context, ThinkingTestConfiguration.UnavailableMetadata()), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()))
        ]);
        return new MemoryMaintenanceCoordinator(
            new MemoryMaintenanceStore(InstanceScope.ConnectionString!, MaintenanceTestClock.Shared),
            new TestProviderRegistry(provider, useEmbeddingProvider, embeddingSnapshot), adapters,
            logger ?? NullLogger<MemoryMaintenanceCoordinator>.Instance, loadGate: loadGate, skillLearning: skillLearning);
    }

    // Consolidation sources cite batch-local page handles; resolve one by its path.
    private static async Task<string> SuppliedPageHandleAsync(HttpRequestMessage request, string path)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
        using var source = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1]
            .GetProperty("content").GetString()!);
        return source.RootElement.GetProperty("pages").EnumerateArray()
            .Single(page => page.GetProperty("path").GetString() == path)
            .GetProperty("id").GetString()!;
    }

    private static HttpResponseMessage Admission(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/props", StringComparison.Ordinal))
            return Json("{\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
        if (path.EndsWith("/v1/models", StringComparison.Ordinal))
            return Json("{\"data\":[{\"id\":\"maintenance-model\",\"n_ctx\":32768,\"max_model_len\":32768}],\"models\":[{\"name\":\"maintenance-model\",\"capabilities\":[\"completion\"]}]}");
        if (path.EndsWith("/apply-template", StringComparison.Ordinal))
            return Json("{\"prompt\":\"rendered\"}");
        if (path.EndsWith("/tokenize", StringComparison.Ordinal))
            return Json("{\"count\":100,\"tokens\":[1]}");
        throw new InvalidOperationException($"Unexpected provider path {path}.");
    }

    private static HttpResponseMessage Completion(object decision) => Json(JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                index = 0,
                finish_reason = "stop",
                message = new { role = "assistant", content = JsonSerializer.Serialize(decision) }
            }
        }
    }));

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
        }
    };

    private static async Task InsertAgent(string connectionString, Guid ownerId, Guid agentId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@id, @owner, 'Maintenance Agent', 'prompt');
            """, connection);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("owner", ownerId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    // Ages a message as Dreaming sees it: relative to the shared test clock's local day start,
    // the instant every run of that day judges evidence at. The target is one fixed instant, so two
    // messages of a conversation aged alike would tie and fall back to their random ids for transcript
    // order (created_at, id): callers give each message a distinct age, and a tie fails here.
    private static async Task AgeMessageAsync(
        string connectionString,
        Guid messageId,
        TimeSpan age)
    {
        await SetMessageCreatedAtAsync(
            connectionString, messageId, MaintenanceTestClock.Shared.DayStart - age);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var ties = new NpgsqlCommand("""
            SELECT count(*) FROM messages other JOIN messages aged ON aged.id=@message
            WHERE other.conversation_id=aged.conversation_id AND other.id<>aged.id
              AND other.created_at=aged.created_at;
            """, connection);
        ties.Parameters.AddWithValue("message", messageId);
        Assert.Equal(0L, await ties.ExecuteScalarAsync());
    }

    private static async Task SetMessageCreatedAtAsync(
        string connectionString,
        Guid messageId,
        DateTime createdAt)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // Eligibility follows turn completion: a run-backed message ages with its
        // run, so move the run's timestamps no later than the message.
        await using var command = new NpgsqlCommand("""
            UPDATE messages SET created_at=@created_at
            WHERE id=@message;
            UPDATE runs run
            SET created_at=LEAST(run.created_at, @created_at),
                started_at=LEAST(run.started_at, @created_at),
                completed_at=LEAST(run.completed_at, @created_at)
            FROM messages message
            WHERE message.id=@message AND run.id=message.run_id;
            """, connection);
        command.Parameters.AddWithValue("message", messageId);
        command.Parameters.AddWithValue("created_at", createdAt);
        Assert.InRange(await command.ExecuteNonQueryAsync(), 1, 2);
    }

    private static async Task MakeNextDreamStageDueAsync(
        string connectionString,
        Guid ownerId,
        Guid agentId,
        int expectedStage)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET cutoff_at=clock_timestamp() - interval '25 hours',
                completed_at=CASE WHEN status IN ('succeeded','failed')
                    THEN clock_timestamp() - interval '25 hours' ELSE completed_at END
            WHERE owner_user_id=@owner AND agent_id=@agent AND kind='dream';
            UPDATE memory_maintenance_runs
            SET status='succeeded', completed_at=clock_timestamp(),
                cutoff_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND agent_id=@agent
              AND kind='consolidate' AND status='pending';
            UPDATE memory_dream_pages
            SET available_at=@day_start - interval '1 second',
                stage_one_completed_at=CASE WHEN @stage >= 2
                    THEN clock_timestamp() - interval '25 hours'
                    ELSE stage_one_completed_at END,
                stage_two_completed_at=CASE WHEN @stage >= 3
                    THEN clock_timestamp() - interval '25 hours'
                    ELSE stage_two_completed_at END,
                updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND agent_id=@agent
              AND current_stage=@stage AND stage_three_completed_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("stage", expectedStage);
        command.Parameters.AddWithValue("day_start", MaintenanceTestClock.Shared.DayStart);
        await command.ExecuteNonQueryAsync();
        // This fixture advances persisted time without waiting for the coordinator's
        // one-minute scheduling cadence; explicitly perform that next schedule scan.
        await new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared).EnsureDueRunsAsync();
    }

    private sealed class TestProviderRegistry(
        ProviderConfig provider,
        bool useEmbeddingProvider = false, ProviderConfig? embeddingSnapshot = null) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultEmbeddingAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(useEmbeddingProvider ? embeddingSnapshot ?? provider : null);
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class TestHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => response(request);
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryMaintenanceStorePostgreSqlCases1
    {
        // While the curator's TensorFold reports load, a claimed quantum returns its run
        // to pending for a later recheck without an attempt or any provider request.
        [PostgreSqlFact]
        public async Task TensorFoldLoadDefersAMaintenanceRunWithoutAnAttempt()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-load-{Guid.NewGuid():N}", "Maintenance Load"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "I always use dark mode." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));
                var clock = new TensorFoldServerStatsTests.ManualClock();
                var stats = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(
                    """{"schema_version":1,"load":{"requests_running":0,"requests_waiting":0,"held_for_memory":true}}"""));
                var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(stats,
                    NullLogger<TensorFoldServerStatsReader>.Instance, clock), NullLogger<BackgroundProviderLoadGate>.Instance, clock);
                var coordinator = Coordinator(owner.Id, request =>
                    throw new InvalidOperationException($"No provider request is expected: {request.RequestUri}"),
                    providerType: ProviderTypes.TensorFold, loadGate: gate);

                var result = await coordinator.ProcessOneAsync();

                Assert.False(result.Claimed);
                Assert.False(result.GeneratedCandidates);
                Assert.Equal(["/v1/stats"], stats.Paths);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status, attempts, lease_id IS NULL AND locked_at IS NULL,
                        available_at > clock_timestamp() + interval '20 seconds', provider_calls
                    FROM memory_maintenance_runs WHERE owner_user_id=@owner AND kind='dream';
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("pending", reader.GetString(0));
                Assert.Equal(0, reader.GetInt32(1));
                Assert.True(reader.GetBoolean(2));
                Assert.True(reader.GetBoolean(3));
                Assert.Equal(0, reader.GetInt32(4));
                Assert.False(await reader.ReadAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task CoordinatorDreamsThroughExactProviderContractAndPersistsEvidence()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-dream-{Guid.NewGuid():N}", "Maintenance Dream"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "I always use dark mode." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));
                var observedPrompts = new List<JsonDocument>();
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        observedPrompts.Add(JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync()));
                        return Completion(new
                        {
                            edits = new[]
                            {
                                new
                                {
                                    action = "remember",
                                    content = "The user prefers dark mode.",
                                    evidenceMessageIds = new[] { "m1" }
                                }
                            }
                        });
                    }
                    return Admission(request);
                });

                var result = await coordinator.ProcessOneAsync();

                Assert.True(result.Claimed);
                Assert.True(result.GeneratedCandidates);
                var prompt = Assert.Single(observedPrompts);
                using (prompt)
                {
                    // Dream reasons, then answers within its own completion allowance. Its schema
                    // decodes the reply after reasoning, and Core validates the reply.
                    Assert.Equal(MemoryMaintenanceCoordinator.MaxDreamCompletionTokens
                            + ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 32768),
                        prompt.RootElement.GetProperty("max_tokens").GetInt32());
                    Assert.True(prompt.RootElement.GetProperty("chat_template_kwargs")
                        .GetProperty("enable_thinking").GetBoolean());
                    Assert.Equal(MemoryCompletionSchemas.Dream.Name, prompt.RootElement.GetProperty("response_format")
                        .GetProperty("json_schema").GetProperty("name").GetString());
                    var requestMessages = prompt.RootElement.GetProperty("messages");
                    Assert.Equal(MemoryMaintenanceCoordinator.DreamSystemPrompt,
                        requestMessages[0].GetProperty("content").GetString());
                    using var source = JsonDocument.Parse(
                        requestMessages[1].GetProperty("content").GetString()!);
                    Assert.Equal(1, source.RootElement.GetProperty("reviewStage").GetInt32());
                    var supplied = source.RootElement.GetProperty("messages")[0];
                    Assert.Equal("m1", supplied.GetProperty("id").GetString());
                    Assert.False(supplied.TryGetProperty("conversationId", out _));
                }
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT candidate.origin, candidate.content, receipt.outcome
                    FROM memory_write_candidates candidate
                    JOIN memory_dream_receipts receipt
                      ON receipt.source_message_id = candidate.evidence_message_ids[1]
                    WHERE candidate.owner_user_id = @owner AND candidate.agent_id = @agent;
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", conversation.AgentId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("dream", reader.GetString(0));
                Assert.Equal("The user prefers dark mode.", reader.GetString(1));
                Assert.Equal("processed", reader.GetString(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ValidCompletionInvalidatedInFlightResetsTheFailureStreak()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-inflight-race-{Guid.NewGuid():N}",
                "Maintenance Inflight Race"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "Evidence before an in-flight correction." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));
                var completionCalls = 0;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith(
                            "/v1/chat/completions", StringComparison.Ordinal))
                        return Admission(request);
                    completionCalls++;
                    if (completionCalls > 1)
                        return Json("""
                            {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"not json"}}]}
                            """);

                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var invalidate = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs
                        SET attempts=4, last_error='earlier provider failures'
                        WHERE owner_user_id=@owner AND conversation_id=@conversation
                          AND kind='dream' AND status='processing';
                        UPDATE messages
                        SET content='Evidence corrected while the provider call was in flight.'
                        WHERE id=@message;
                        """, connection);
                    invalidate.Parameters.AddWithValue("owner", owner.Id);
                    invalidate.Parameters.AddWithValue("conversation", conversation.Id);
                    invalidate.Parameters.AddWithValue("message", message.Id);
                    Assert.Equal(2, await invalidate.ExecuteNonQueryAsync());
                    return Completion(new { edits = Array.Empty<object>() });
                });

                var result = await coordinator.ProcessOneAsync();

                Assert.True(result.Claimed);
                Assert.False(result.GeneratedCandidates);
                Assert.Equal(1, completionCalls); // a benign race yields, not an internal drain
                Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                Assert.Equal(3, completionCalls);
                await using var verify = new NpgsqlConnection(connectionString);
                await verify.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status, provider_calls, attempts, last_error
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND conversation_id=@conversation
                      AND kind='dream';
                    """, verify);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("pending", reader.GetString(0));
                Assert.Equal(3, reader.GetInt32(1));
                // Reset by the benign race: the later invalid single message is only the
                // streak's first failure, so it is recorded unprocessable, not a failed run.
                Assert.Equal(1, reader.GetInt32(2));
                Assert.Equal("dream_unprocessable", reader.GetString(3));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task FailedDreamCompletionStillConsumesItsProviderCallBudget()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-failure-{Guid.NewGuid():N}",
                "Maintenance Failure"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "This message exercises failed dreaming." });
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));
                var coordinator = Coordinator(owner.Id, request => Task.FromResult(
                    request.RequestUri!.AbsolutePath.EndsWith(
                        "/v1/chat/completions", StringComparison.Ordinal)
                        ? Json("""
                            {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"not json"}}]}
                            """)
                        : Admission(request)));

                var result = await coordinator.ProcessOneAsync();

                Assert.True(result.Claimed);
                Assert.False(result.GeneratedCandidates);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status, provider_calls, attempts, last_error,
                      (SELECT stage_item_cursor FROM memory_dream_pages page
                       WHERE page.conversation_id=@conversation LIMIT 1),
                      (SELECT count(*) FROM memory_dream_receipts receipt
                       JOIN messages message ON message.id=receipt.source_message_id
                       WHERE message.conversation_id=@conversation)
                    FROM memory_maintenance_runs
                    WHERE owner_user_id = @owner AND agent_id = @agent AND kind = 'dream';
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", conversation.AgentId);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("pending", reader.GetString(0));
                Assert.Equal(2, reader.GetInt32(1));
                Assert.Equal(1, reader.GetInt32(2));
                Assert.Equal("dream_unprocessable", reader.GetString(3));
                Assert.Equal(0, reader.GetInt32(4));
                // Only the unprocessable receipt; nothing certifies the message as processed.
                Assert.Equal(1L, reader.GetInt64(5));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ProviderCallRegistrationClosesAnExhaustedConsolidationWindowSafely()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-budget-{Guid.NewGuid():N}",
                "Maintenance Budget"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                for (var expected = 1;
                     expected <= MemoryMaintenanceStore.BaselineConsolidationProviderCalls;
                     expected++)
                {
                    run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                        await store.RegisterProviderCallAsync(run));
                    Assert.Equal(expected, run.ProviderCalls);
                }
                Assert.Null(await store.RegisterProviderCallAsync(run));
                Assert.True(await store.FailOrRetryAsync(run, "provider_protocol"));

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status, provider_calls, attempts, last_error
                    FROM memory_maintenance_runs WHERE id = @id;
                    """, connection);
                command.Parameters.AddWithValue("id", run.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.Equal(MemoryMaintenanceStore.BaselineConsolidationProviderCalls,
                    reader.GetInt32(1));
                Assert.Equal(1, reader.GetInt32(2));
                Assert.Equal("provider_protocol", reader.GetString(3));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DreamProviderCallRegistrationHasNoSuccessfulDrainCeiling()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-unbounded-{Guid.NewGuid():N}",
                "Maintenance Unbounded"));
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Dream Agent', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Long transcript');
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, conversation_id, kind, cutoff_at)
                    VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'dream',
                        clock_timestamp());
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    seed.Parameters.AddWithValue("conversation", conversation);
                    Assert.Equal(3, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                for (var expected = 1; expected <= 9; expected++)
                {
                    run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                        await store.RegisterProviderCallAsync(run));
                    Assert.Equal(expected, run.ProviderCalls);
                }
                Assert.True(await store.CompleteAsync(run));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DatabaseInitializationPreservesConcurrentConversationScopedDreamRuns()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"maintenance-restart-{Guid.NewGuid():N}",
                "Maintenance Restart");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var agent = Guid.NewGuid();
            try
            {
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO agents (id, owner_user_id, name, system_prompt)
                        VALUES (@agent, @owner, 'Restart Agent', '');
                        INSERT INTO conversations (id, owner_user_id, agent_id, title)
                        VALUES (@first, @owner, @agent, 'First'),
                               (@second, @owner, @agent, 'Second');
                        INSERT INTO memory_maintenance_runs (
                            id, owner_user_id, agent_id, conversation_id, kind, cutoff_at)
                        VALUES (gen_random_uuid(), @owner, @agent, @first, 'dream', clock_timestamp()),
                               (gen_random_uuid(), @owner, @agent, @second, 'dream', clock_timestamp());
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    seed.Parameters.AddWithValue("first", Guid.NewGuid());
                    seed.Parameters.AddWithValue("second", Guid.NewGuid());
                    Assert.Equal(5, await seed.ExecuteNonQueryAsync());
                }

                var restartedOwner = await TestDatabase.InitializeAsync(configuration);
                Assert.Equal(owner.Id, restartedOwner.Id);
                await using var verifyConnection = new NpgsqlConnection(connectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT count(*) FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='dream' AND status='pending' AND conversation_id IS NOT NULL;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                Assert.Equal(2L, await verify.ExecuteScalarAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task MessageEligibilityUsesAnExactTurnAgeBoundary()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-age-{Guid.NewGuid():N}", "Maintenance Age"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "A transcript message nearly a day old." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge - TimeSpan.FromHours(1));

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                Assert.Equal(0L, await DreamRunCountAsync(connectionString, conversation.Id));

                await SetMessageCreatedAtAsync(connectionString, message.Id,
                    MaintenanceTestClock.Shared.DayStart - MemoryMaintenanceStore.DreamMessageAge);
                await store.EnsureDueRunsAsync();
                Assert.Equal(1L, await DreamRunCountAsync(connectionString, conversation.Id));
                var boundaryRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, boundaryRun.Kind);
                Assert.Equal(conversation.Id, boundaryRun.ConversationId);
                var batch = await store.LoadDreamMessageBatchAsync(boundaryRun, 10);
                Assert.Equal([message.Id], batch.Messages.Select(item => item.Id));
                Assert.True(await store.CompleteAsync(boundaryRun));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task OlderMessagesStayEligibleWhileTheConversationKeepsReceivingMessages()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-active-{Guid.NewGuid():N}",
                "Maintenance Active"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var originalResponse = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "A day-old message in a busy conversation." });
                var original = (await originalResponse.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, original.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));

                // The conversation never goes idle: recent messages and an active turn.
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var recent = new NpgsqlCommand("""
                    INSERT INTO messages (
                        id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'user',
                            'A message from three hours ago.', clock_timestamp() - interval '3 hours'),
                           (gen_random_uuid(), @owner, @conversation, 'user',
                            'A message from a minute ago.', clock_timestamp() - interval '1 minute');
                    INSERT INTO runs (
                        id, owner_user_id, conversation_id, status, created_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'queued', clock_timestamp());
                    """, connection))
                {
                    recent.Parameters.AddWithValue("owner", owner.Id);
                    recent.Parameters.AddWithValue("conversation", conversation.Id);
                    Assert.Equal(3, await recent.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, run.Kind);
                Assert.Equal(conversation.Id, run.ConversationId);
                var batch = await store.LoadDreamMessageBatchAsync(run, 10);
                Assert.Equal([original.Id], batch.Messages.Select(message => message.Id));
                Assert.False(batch.HasMore);
                Assert.True(await store.CompleteAsync(run));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task PageCreationRejectsAProjectionChangedAfterSizing()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-page-race-{Guid.NewGuid():N}",
                "Maintenance Page Race"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "Projection before page sizing." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id, MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                var stale = Assert.Single((await store.LoadDreamMessageBatchAsync(run, 10)).Messages);

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var update = new NpgsqlCommand("""
                        UPDATE messages SET content='Projection after page sizing.'
                        WHERE id=@message;
                        """, connection);
                    update.Parameters.AddWithValue("message", message.Id);
                    Assert.Equal(1, await update.ExecuteNonQueryAsync());
                }

                await Assert.ThrowsAsync<DreamProjectionChangedException>(() =>
                    store.CreateDreamPageAsync(run, [stale], 1, null));
                var current = Assert.Single(
                    (await store.LoadDreamMessageBatchAsync(run, 10)).Messages);
                Assert.Equal("Projection after page sizing.", current.Content);
                Assert.True(await store.CreateDreamPageAsync(run, [current], 1, null));
                var page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(
                    await store.LoadDueDreamPageAsync(run));
                Assert.Equal("Projection after page sizing.", Assert.Single(page.Messages).Content);
                Assert.True(await store.IsDreamPageCurrentAsync(run, page));

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var update = new NpgsqlCommand("""
                        UPDATE messages SET content='Projection changed during the provider call.'
                        WHERE id=@message;
                        """, connection);
                    update.Parameters.AddWithValue("message", message.Id);
                    Assert.Equal(1, await update.ExecuteNonQueryAsync());
                }
                Assert.False(await store.IsDreamPageCurrentAsync(run, page));
                await Assert.ThrowsAsync<DreamProjectionChangedException>(() =>
                    store.RecordDreamProgressAsync(
                        run, page, page.Messages, [], page.Messages.Count, 0,
                        stageComplete: true));
                Assert.True(await store.CompleteAsync(run));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // A rewind that hides a member of an unfinished page must keep it from the dreaming model:
        // the frozen page fails its currency checks, then is retracted whole with its uncurated
        // candidates, and only the still-visible message becomes eligible again.
        [PostgreSqlFact]
        public async Task ARewindHidingAMemberOfAnUnfinishedDreamPageRetractsItBeforeTheModelSeesIt()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-page-rewind-{Guid.NewGuid():N}",
                "Maintenance Page Rewind"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var posted = new List<MessageResponse>();
                foreach (var content in new[] { "I prefer tabs over spaces.", "Rewound: I prefer spaces." })
                {
                    using var response = await client.PostAsJsonAsync(
                        $"/api/conversations/{conversation.Id}/messages", new { content });
                    posted.Add((await response.Content.ReadFromJsonAsync<MessageResponse>())!);
                }
                // Distinct ages keep transcript order.
                for (var index = 0; index < posted.Count; index++)
                    await AgeMessageAsync(connectionString, posted[index].Id,
                        MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromMinutes(posted.Count - index));

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                // The shared test database may hold other scopes' due runs; settle them first.
                MemoryMaintenanceStore.MaintenanceRun run;
                while ((run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                           await store.ClaimAsync())).ConversationId != conversation.Id)
                    Assert.True(await store.CompleteAsync(run));
                var batch = (await store.LoadDreamMessageBatchAsync(run, 10)).Messages;
                Assert.Equal(posted.Select(message => message.Id), batch.Select(message => message.Id));
                Assert.True(await store.CreateDreamPageAsync(run, batch, 1, null));
                var page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(
                    await store.LoadDueDreamPageAsync(run));
                Assert.True(await store.RecordDreamProgressAsync(run, page, [page.Messages[0]],
                [
                    new MemoryMaintenanceStore.DreamEdit(
                        MemoryEditAction.Remember, "The user prefers tabs.", [posted[0].Id])
                ], 1, 0, stageComplete: false));
                page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(
                    await store.LoadDueDreamPageAsync(run));
                Assert.Equal(1, page.StageItemCursor);
                Assert.True(await store.IsDreamPageCurrentAsync(run, page));

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var hide = new NpgsqlCommand(
                    "UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@message;",
                    connection))
                {
                    hide.Parameters.AddWithValue("message", posted[1].Id);
                    Assert.Equal(1, await hide.ExecuteNonQueryAsync());
                }

                Assert.False(await store.IsDreamPageCurrentAsync(run, page));
                await Assert.ThrowsAsync<DreamProjectionChangedException>(() =>
                    store.RecordDreamProgressAsync(run, page, [page.Messages[1]], [], 2, 0,
                        stageComplete: true));
                await Assert.ThrowsAsync<DreamProjectionChangedException>(() =>
                    store.LoadDueDreamPageAsync(run));
                await using (var remaining = new NpgsqlCommand("""
                    SELECT (SELECT count(*) FROM memory_dream_pages WHERE conversation_id=@conversation),
                           (SELECT count(*) FROM memory_write_candidates
                            WHERE owner_user_id=@owner AND origin='dream');
                    """, connection))
                {
                    remaining.Parameters.AddWithValue("conversation", conversation.Id);
                    remaining.Parameters.AddWithValue("owner", owner.Id);
                    await using var reader = await remaining.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(0, reader.GetInt64(0));
                    Assert.Equal(0, reader.GetInt64(1));
                }
                Assert.Null(await store.LoadDueDreamPageAsync(run));
                Assert.Equal(posted[0].Id, Assert.Single(
                    (await store.LoadDreamMessageBatchAsync(run, 10)).Messages).Id);
                Assert.True(await store.CompleteAsync(run));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // A legacy stage-one receipt (no page) schedules Dream only while its message is visible:
        // the loader never returns a rewound message, so scheduling it would create an empty,
        // non-substantive run on every scan.
        [PostgreSqlFact]
        public async Task ALegacyStageOneReceiptOfARewoundMessageSchedulesNoDream()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-legacy-rewind-{Guid.NewGuid():N}",
                "Maintenance Legacy Rewind"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var posted = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages", new { content = "Legacy stage one." });
                var message = (await posted.Content.ReadFromJsonAsync<MessageResponse>())!;

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    WITH previous AS (
                        INSERT INTO memory_maintenance_runs (
                            id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at,
                            completed_at, created_at, updated_at)
                        SELECT gen_random_uuid(), @owner, c.agent_id, c.id, 'dream', 'succeeded',
                               clock_timestamp() - interval '30 days', clock_timestamp() - interval '30 days',
                               clock_timestamp() - interval '30 days', clock_timestamp() - interval '30 days'
                        FROM conversations c WHERE c.id=@conversation
                        RETURNING id, agent_id)
                    INSERT INTO memory_dream_receipts (
                        source_message_id, owner_user_id, agent_id, maintenance_run_id, outcome,
                        content_hash, created_at, stage, page_id)
                    SELECT m.id, @owner, previous.agent_id, previous.id, 'processed',
                           sha256(convert_to(m.content, 'UTF8')), clock_timestamp() - interval '2 days', 1, NULL
                    FROM messages m, previous WHERE m.id=@message;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    seed.Parameters.AddWithValue("message", message.Id);
                    Assert.Equal(1, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                Assert.Equal(1L, await PendingDreamsAsync());
                await using (var reset = new NpgsqlCommand("""
                    DELETE FROM memory_maintenance_runs
                    WHERE conversation_id=@conversation AND kind='dream' AND status='pending';
                    UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@message;
                    """, connection))
                {
                    reset.Parameters.AddWithValue("conversation", conversation.Id);
                    reset.Parameters.AddWithValue("message", message.Id);
                    await reset.ExecuteNonQueryAsync();
                }
                await store.EnsureDueRunsAsync();
                Assert.Equal(0L, await PendingDreamsAsync());

                async Task<long> PendingDreamsAsync()
                {
                    await using var count = new NpgsqlCommand("""
                        SELECT count(*) FROM memory_maintenance_runs
                        WHERE conversation_id=@conversation AND kind='dream' AND status='pending';
                        """, connection);
                    count.Parameters.AddWithValue("conversation", conversation.Id);
                    return (long)(await count.ExecuteScalarAsync())!;
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task PersistedEmptyPageIsAnExplicitFailureRatherThanAnInvalidationRetry()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-empty-page-{Guid.NewGuid():N}",
                "Maintenance Empty Page"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "Evidence whose malformed page has no membership." });
                response.EnsureSuccessStatusCode();
                await AgeMessageAsync(connectionString,
                    (await response.Content.ReadFromJsonAsync<MessageResponse>())!.Id, MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO memory_dream_pages (
                            id, owner_user_id, agent_id, conversation_id,
                            current_stage, available_at)
                        VALUES (gen_random_uuid(), @owner, @agent, @conversation, 1, @cutoff);
                        """, connection);
                    insert.Parameters.AddWithValue("owner", owner.Id);
                    insert.Parameters.AddWithValue("agent", conversation.AgentId);
                    insert.Parameters.AddWithValue("conversation", conversation.Id);
                    insert.Parameters.AddWithValue("cutoff", run.CutoffAt);
                    Assert.Equal(1, await insert.ExecuteNonQueryAsync());
                }

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.LoadDueDreamPageAsync(run));
                Assert.Contains("no transcript membership", exception.Message);
                Assert.True(await store.FailOrRetryAsync(run, "internal_error"));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task TranscriptProjectionChangesDoNotDeferAgedMessages()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-projection-activity-{Guid.NewGuid():N}",
                "Maintenance Projection Activity"));
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var message = Guid.NewGuid();
            var deletedMessage = Guid.NewGuid();
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Projection Activity Agent', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Projection activity');
                    INSERT INTO messages (
                        id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES
                      (@message, @owner, @conversation, 'user', 'Old tail evidence.',
                       clock_timestamp() - interval '169 hours'),
                      (@deleted_message, @owner, @conversation, 'user',
                       'Old evidence that will be deleted.',
                       clock_timestamp() - interval '169 hours');
                    UPDATE messages SET content='Old tail evidence, recently corrected.'
                    WHERE id=@message;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    seed.Parameters.AddWithValue("conversation", conversation);
                    seed.Parameters.AddWithValue("message", message);
                    seed.Parameters.AddWithValue("deleted_message", deletedMessage);
                    Assert.Equal(5, await seed.ExecuteNonQueryAsync());
                }

                // Projection activity is no longer recorded: no cursor table or trigger remains.
                await using (var removed = new NpgsqlCommand("""
                    SELECT to_regclass('memory_dream_transcript_cursors') IS NULL
                       AND to_regproc('harness_note_dream_projection_change') IS NULL;
                    """, connection))
                    Assert.True((bool)(await removed.ExecuteScalarAsync())!);

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                async Task AgeAssessmentAsync(Guid runId)
                {
                    await using var age = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs
                        SET cutoff_at=clock_timestamp() - interval '25 hours',
                            completed_at=clock_timestamp() - interval '25 hours',
                            updated_at=clock_timestamp()
                        WHERE id=@run;
                        """, connection);
                    age.Parameters.AddWithValue("run", runId);
                    Assert.Equal(1, await age.ExecuteNonQueryAsync());
                }

                await store.EnsureDueRunsAsync();
                var freshChangeRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(conversation, freshChangeRun.ConversationId);
                Assert.True(await store.CompleteAsync(freshChangeRun));
                var consolidation = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Consolidate, consolidation.Kind);
                Assert.True(await store.CompleteAsync(consolidation));

                await AgeAssessmentAsync(freshChangeRun.Id);
                await using (var attach = new NpgsqlCommand("""
                    INSERT INTO message_attachments (
                        id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                        original_file_name, kind, media_type, byte_length, sha256, content,
                        workspace_relative_path, attached_at)
                    VALUES (gen_random_uuid(), @owner, @agent, @conversation, @message, 0,
                        'tail.txt', 'file', 'text/plain', 4,
                        sha256(convert_to('tail', 'UTF8')), convert_to('tail', 'UTF8'),
                        'inbox/projection-activity/tail.txt', clock_timestamp());
                    """, connection))
                {
                    attach.Parameters.AddWithValue("owner", owner.Id);
                    attach.Parameters.AddWithValue("agent", agent);
                    attach.Parameters.AddWithValue("conversation", conversation);
                    attach.Parameters.AddWithValue("message", message);
                    Assert.Equal(1, await attach.ExecuteNonQueryAsync());
                }
                await store.EnsureDueRunsAsync();
                var attachmentChangeRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(conversation, attachmentChangeRun.ConversationId);
                Assert.True(await store.CompleteAsync(attachmentChangeRun));

                await AgeAssessmentAsync(attachmentChangeRun.Id);
                await using (var delete = new NpgsqlCommand(
                    "DELETE FROM messages WHERE id=@message;", connection))
                {
                    delete.Parameters.AddWithValue("message", deletedMessage);
                    Assert.Equal(1, await delete.ExecuteNonQueryAsync());
                }
                await store.EnsureDueRunsAsync();
                var deletionRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(conversation, deletionRun.ConversationId);
                Assert.True(await store.CompleteAsync(deletionRun));

                await AgeAssessmentAsync(deletionRun.Id);
                await store.EnsureDueRunsAsync();
                var agedChangeRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(conversation, agedChangeRun.ConversationId);
                Assert.True(await store.CompleteAsync(agedChangeRun));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task TerminalDreamFailureObservesADailyCooldownWithoutProviderCalls()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-failure-cooldown-{Guid.NewGuid():N}",
                "Maintenance Failure Cooldown"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "An idle tail waiting behind a provider failure." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));

                var failedRun = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, conversation_id, kind, status,
                        cutoff_at, provider_calls, attempts, completed_at, created_at, updated_at)
                    VALUES (@run, @owner, @agent, @conversation, 'dream', 'failed',
                        clock_timestamp() - interval '25 hours', 0, 5, clock_timestamp(),
                        clock_timestamp() - interval '25 hours', clock_timestamp());
                    """, connection))
                {
                    seed.Parameters.AddWithValue("run", failedRun);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", conversation.AgentId);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    Assert.Equal(1, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                await using (var blocked = new NpgsqlCommand("""
                    SELECT count(*) FROM memory_maintenance_runs
                    WHERE conversation_id=@conversation AND kind='dream' AND status='pending';
                    """, connection))
                {
                    blocked.Parameters.AddWithValue("conversation", conversation.Id);
                    Assert.Equal(0L, await blocked.ExecuteScalarAsync());
                }

                await using (var ageFailure = new NpgsqlCommand("""
                    UPDATE memory_maintenance_runs
                    SET completed_at=clock_timestamp() - interval '24 hours',
                        updated_at=clock_timestamp()
                    WHERE id=@run;
                    """, connection))
                {
                    ageFailure.Parameters.AddWithValue("run", failedRun);
                    Assert.Equal(1, await ageFailure.ExecuteNonQueryAsync());
                }
                await store.EnsureDueRunsAsync();
                await using var eligible = new NpgsqlCommand("""
                    SELECT count(*) FROM memory_maintenance_runs
                    WHERE conversation_id=@conversation AND kind='dream' AND status='pending';
                    """, connection);
                eligible.Parameters.AddWithValue("conversation", conversation.Id);
                Assert.Equal(1L, await eligible.ExecuteScalarAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task LaterReviewStageBecomesClaimableAtTheExact24HourBoundary()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-boundary-{Guid.NewGuid():N}",
                "Maintenance Boundary"));
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var message = Guid.NewGuid();
            var page = Guid.NewGuid();
            var boundary = DateTime.UtcNow;
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Boundary Agent', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Boundary');
                    INSERT INTO messages (
                        id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (@message, @owner, @conversation, 'user', 'Boundary evidence.',
                        @boundary - interval '2 days');
                    INSERT INTO memory_dream_pages (
                        id, owner_user_id, agent_id, conversation_id, current_stage,
                        stage_one_completed_at, available_at)
                    VALUES (@page, @owner, @agent, @conversation, 2,
                        @boundary - interval '24 hours', @boundary);
                    INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id)
                    VALUES (@page, 0, @message);
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, conversation_id, kind, cutoff_at)
                    VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'dream',
                        @boundary - interval '1 second');
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    seed.Parameters.AddWithValue("conversation", conversation);
                    seed.Parameters.AddWithValue("message", message);
                    seed.Parameters.AddWithValue("page", page);
                    seed.Parameters.AddWithValue("boundary", boundary);
                    Assert.Equal(6, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                var earlyRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Null(await store.LoadDueDreamPageAsync(earlyRun));
                Assert.True(await store.CompleteAsync(earlyRun));

                await using (var nextRun = new NpgsqlCommand("""
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, conversation_id, kind, cutoff_at)
                    VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'dream', @boundary);
                    """, connection))
                {
                    nextRun.Parameters.AddWithValue("owner", owner.Id);
                    nextRun.Parameters.AddWithValue("agent", agent);
                    nextRun.Parameters.AddWithValue("conversation", conversation);
                    nextRun.Parameters.AddWithValue("boundary", boundary);
                    Assert.Equal(1, await nextRun.ExecuteNonQueryAsync());
                }
                var boundaryRun = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(page, Assert.IsType<MemoryMaintenanceStore.DreamPage>(
                    await store.LoadDueDreamPageAsync(boundaryRun)).Id);
                Assert.True(await store.CompleteAsync(boundaryRun));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DreamPagesAdvanceThroughThreeDurableAgeGatedReviewStages()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-stages-{Guid.NewGuid():N}",
                "Maintenance Stages"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "I prefer reliable, simple systems." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));

                var prompts = new List<string>();
                var reviewStages = new List<int>();
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith(
                            "/v1/chat/completions", StringComparison.Ordinal))
                    {
                        using var requestBody = JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync());
                        prompts.Add(requestBody.RootElement.GetProperty("messages")[0]
                            .GetProperty("content").GetString()!);
                        using var source = JsonDocument.Parse(requestBody.RootElement
                            .GetProperty("messages")[1].GetProperty("content").GetString()!);
                        reviewStages.Add(source.RootElement.GetProperty("reviewStage").GetInt32());
                        return Completion(new { edits = Array.Empty<object>() });
                    }
                    return Admission(request);
                });

                Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                Assert.Single(prompts);
                // Finish the previous frozen run in its next bounded quantum before
                // advancing persisted age and scheduling the next review stage.
                Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                Assert.Single(prompts);
                await MakeNextDreamStageDueAsync(connectionString, owner.Id,
                    conversation.AgentId, expectedStage: 2);
                Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                Assert.Equal(2, prompts.Count);
                // Finish the previous frozen run in its next bounded quantum before
                // advancing persisted age and scheduling the next review stage.
                Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                Assert.Equal(2, prompts.Count);
                await MakeNextDreamStageDueAsync(connectionString, owner.Id,
                    conversation.AgentId, expectedStage: 3);
                Assert.True((await coordinator.ProcessOneAsync()).Claimed);

                Assert.Equal([
                    MemoryMaintenanceCoordinator.DreamSystemPrompt,
                    MemoryMaintenanceCoordinator.DreamStageTwoSystemPrompt,
                    MemoryMaintenanceCoordinator.DreamStageThreeSystemPrompt
                ], prompts);
                Assert.Equal([1, 2, 3], reviewStages);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT page.current_stage, page.stage_three_completed_at IS NOT NULL,
                           array_agg(receipt.stage ORDER BY receipt.stage)
                    FROM memory_dream_pages page
                    JOIN memory_dream_page_messages item ON item.page_id=page.id
                    JOIN memory_dream_receipts receipt
                      ON receipt.page_id=page.id AND receipt.source_message_id=item.source_message_id
                    WHERE page.conversation_id=@conversation
                    GROUP BY page.id;
                    """, connection);
                verify.Parameters.AddWithValue("conversation", conversation.Id);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(3, reader.GetInt16(0));
                Assert.True(reader.GetBoolean(1));
                Assert.Equal<short[]>([1, 2, 3], reader.GetFieldValue<short[]>(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // Round 14: while the owner learns skills, stage 2 (only) uses the skill variant, and a skill signal queues again the
        // skipped learning window holding the cited message, flagged dreaming:<kind>.
        [PostgreSqlFact]
        public async Task StageTwoSkillSignalsFlagTheSkippedLearningWindowOfTheirMessages()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(connectionString, $"maintenance-skills-{Guid.NewGuid():N}", "Maintenance Skills");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "The deploy failed until I exported DATABASE_URL; do that first next time." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));
                var catalog = new SkillStore(connectionString);
                await catalog.SetModeAsync(owner.Id, SkillMode.Active);
                var window = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var gated = new NpgsqlCommand("""
                        INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state)
                        SELECT @job,s.id,s.evidence_epoch,'active','done',jsonb_build_object('Sources',jsonb_build_array(jsonb_build_object(
                            'Kind','message','Id',@message::text,'At',now(),'Hash','x','Length',1,'RelatedContext',false)),
                            'Routines','[]'::jsonb,'RoutineIndex',0,'Candidate',NULL,'CandidateEvidence','[]'::jsonb,'Unresolved','[]'::jsonb,
                            'Flag','gated:no_tool_execution')
                        FROM messages m JOIN execution_scopes s ON s.id=m.execution_scope_id WHERE m.id=@message;
                        """, connection);
                    gated.Parameters.AddWithValue("job", window); gated.Parameters.AddWithValue("message", message.Id);
                    Assert.Equal(1, await gated.ExecuteNonQueryAsync());
                }
                var prompts = new List<string>();
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        using var requestBody = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                        var prompt = requestBody.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
                        prompts.Add(prompt);
                        return prompt == MemoryMaintenanceCoordinator.DreamStageTwoSkillSystemPrompt
                            ? Completion(new
                            {
                                edits = Array.Empty<object>(),
                                skillSignals = new[] { new { kind = "error_fix", evidenceMessageIds = new[] { "m1" }, note = "A deploy fixed by exporting a variable." } }
                            })
                            : Completion(new { edits = Array.Empty<object>() });
                    }
                    return Admission(request);
                }, skillLearning: new SkillLearningStore(configuration, catalog));
                for (var stage = 1; stage <= 3; stage++)
                {
                    if (stage > 1) await MakeNextDreamStageDueAsync(connectionString, owner.Id, conversation.AgentId, expectedStage: stage);
                    Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                    // The next quantum finishes the frozen run before the next stage is made due.
                    if (stage < 3) Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                }
                Assert.Equal([
                    MemoryMaintenanceCoordinator.DreamSystemPrompt,
                    MemoryMaintenanceCoordinator.DreamStageTwoSkillSystemPrompt,
                    MemoryMaintenanceCoordinator.DreamStageThreeSystemPrompt
                ], prompts);
                await using var verify = new NpgsqlConnection(connectionString);
                await verify.OpenAsync();
                await using var job = new NpgsqlCommand("SELECT stage || ':' || (state->>'Flag') FROM skill_learning_jobs WHERE id=@job", verify);
                job.Parameters.AddWithValue("job", window);
                Assert.Equal("discovery:dreaming:error_fix", await job.ExecuteScalarAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task LegacyReceiptsBecomeStageOneEvidenceAtTheirOriginalCompletionTime()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-legacy-{Guid.NewGuid():N}",
                "Maintenance Legacy"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "A fact processed by legacy Dreaming." });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                var legacyRun = Guid.NewGuid();
                var legacyCompletedAt = DateTime.UtcNow.AddHours(-30);
                // Legacy Dreaming processed it, so it was written before that receipt.
                await SetMessageCreatedAtAsync(connectionString, message.Id, legacyCompletedAt.AddHours(-1));
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO memory_maintenance_runs (
                            id, owner_user_id, agent_id, kind, status, cutoff_at,
                            completed_at, created_at, updated_at)
                        VALUES (@run, @owner, @agent, 'dream', 'succeeded', @completed,
                            @completed, @completed, @completed);
                        INSERT INTO memory_dream_receipts (
                            source_message_id, owner_user_id, agent_id, maintenance_run_id,
                            outcome, content_hash, projection_version, stage, created_at)
                        SELECT id, @owner, @agent, @run, 'processed',
                            sha256(convert_to(content, 'UTF8')), @projection, 1, @completed
                        FROM messages WHERE id=@message;
                        """, connection);
                    seed.Parameters.AddWithValue("run", legacyRun);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", conversation.AgentId);
                    seed.Parameters.AddWithValue("message", message.Id);
                    seed.Parameters.AddWithValue("completed", legacyCompletedAt);
                    seed.Parameters.AddWithValue("projection", AttachmentIndexProjection.Version);
                    Assert.Equal(2, await seed.ExecuteNonQueryAsync());
                }

                string? prompt = null;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith(
                            "/v1/chat/completions", StringComparison.Ordinal))
                    {
                        using var requestBody = JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync());
                        prompt = requestBody.RootElement.GetProperty("messages")[0]
                            .GetProperty("content").GetString();
                        return Completion(new { edits = Array.Empty<object>() });
                    }
                    return Admission(request);
                });

                Assert.True((await coordinator.ProcessOneAsync()).Claimed);
                Assert.Equal(MemoryMaintenanceCoordinator.DreamStageTwoSystemPrompt, prompt);

                await using var verifyConnection = new NpgsqlConnection(connectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT page.stage_one_completed_at, page.current_stage,
                           (SELECT count(*) FROM memory_dream_receipts receipt
                            WHERE receipt.source_message_id=@message AND receipt.stage=1),
                           (SELECT count(*) FROM memory_dream_receipts receipt
                            WHERE receipt.source_message_id=@message AND receipt.stage=2)
                    FROM memory_dream_pages page
                    JOIN memory_dream_page_messages item ON item.page_id=page.id
                    WHERE item.source_message_id=@message;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("message", message.Id);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(legacyCompletedAt, reader.GetDateTime(0), TimeSpan.FromMilliseconds(1));
                Assert.Equal(3, reader.GetInt16(1));
                Assert.Equal(1L, reader.GetInt64(2));
                Assert.Equal(1L, reader.GetInt64(3));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryMaintenanceStorePostgreSqlCases2
    {
        [PostgreSqlFact]
        public async Task DreamRunFreezesItsTranscriptCutoffAndExcludesNonterminalAssistantOutput()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-cutoff-{Guid.NewGuid():N}",
                "Maintenance Cutoff"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var originalResponse = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "Original stable message." });
                var original = (await originalResponse.Content.ReadFromJsonAsync<MessageResponse>())!;
                await AgeMessageAsync(connectionString, original.Id,
                    MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(1));

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(conversation.Id, run.ConversationId);

                using var laterResponse = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "Arrived after the frozen cutoff." });
                var later = (await laterResponse.Content.ReadFromJsonAsync<MessageResponse>())!;
                var lateTerminalRun = Guid.NewGuid();
                var lateTerminalUser = Guid.NewGuid();
                var lateTerminalAssistant = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var system = new NpgsqlCommand("""
                        INSERT INTO runs (
                            id, owner_user_id, conversation_id, status, created_at, started_at)
                        VALUES (@run, @owner, @conversation, 'running',
                            @created_at, @created_at);
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, role, content, created_at,
                            run_id, run_sequence)
                        VALUES (gen_random_uuid(), @owner, @conversation, 'assistant',
                            'Incomplete output must not be dreamed.', @created_at, @run, 1);
                        INSERT INTO runs (
                            id, owner_user_id, conversation_id, status, created_at,
                            started_at, completed_at)
                        VALUES (@late_terminal_run, @owner, @conversation, 'succeeded',
                            @created_at, @created_at, @completed_after_cutoff);
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, role, content, created_at,
                            run_id, run_sequence)
                        VALUES
                          (@late_terminal_user, @owner, @conversation, 'user',
                           'Turn was not terminal at the frozen cutoff.', @created_at,
                           @late_terminal_run, 0),
                          (@late_terminal_assistant, @owner, @conversation, 'assistant',
                           'This response belongs to the later terminal turn.', @created_at,
                           @late_terminal_run, 1);
                        """, connection);
                    system.Parameters.AddWithValue("run", Guid.NewGuid());
                    system.Parameters.AddWithValue("late_terminal_run", lateTerminalRun);
                    system.Parameters.AddWithValue("late_terminal_user", lateTerminalUser);
                    system.Parameters.AddWithValue("late_terminal_assistant", lateTerminalAssistant);
                    system.Parameters.AddWithValue("owner", owner.Id);
                    system.Parameters.AddWithValue("conversation", conversation.Id);
                    system.Parameters.AddWithValue("created_at", run.CutoffAt - TimeSpan.FromHours(1));
                    system.Parameters.AddWithValue(
                        "completed_after_cutoff", run.CutoffAt + TimeSpan.FromMinutes(1));
                    Assert.Equal(5, await system.ExecuteNonQueryAsync());
                }

                var batch = await store.LoadDreamMessageBatchAsync(run, 10);
                Assert.Equal([original.Id], batch.Messages.Select(message => message.Id));
                Assert.DoesNotContain(batch.Messages, message => message.Id == later.Id);
                Assert.DoesNotContain(batch.Messages, message => message.Id == lateTerminalUser);
                Assert.DoesNotContain(batch.Messages, message => message.Id == lateTerminalAssistant);
                Assert.True(await store.CompleteAsync(run));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DreamRunSegmentsActiveFullMessagesAndDrainsEveryFrozenPage()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-pages-{Guid.NewGuid():N}", "Maintenance Pages"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var ids = new List<Guid>();
                foreach (var content in new[] { new string('a', 15_000), new string('b', 6_000) })
                {
                    using var response = await client.PostAsJsonAsync(
                        $"/api/conversations/{conversation.Id}/messages", new { content });
                    var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                    ids.Add(message.Id);
                }
                // Distinct ages keep transcript order; the conversation is not idle-gated.
                for (var index = 0; index < ids.Count; index++)
                    await AgeMessageAsync(connectionString, ids[index],
                        MemoryMaintenanceStore.DreamMessageAge + TimeSpan.FromHours(ids.Count - index));

                var completionCalls = 0;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/props", StringComparison.Ordinal))
                        return Json("{\"default_generation_settings\":{\"n_ctx\":40960},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
                    if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                        return Json("{\"data\":[{\"id\":\"maintenance-model\",\"n_ctx\":40960,\"max_model_len\":40960}],\"models\":[{\"name\":\"maintenance-model\",\"capabilities\":[\"completion\"]}]}");
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        completionCalls++;
                        using var requestBody = JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync());
                        using var source = JsonDocument.Parse(requestBody.RootElement
                            .GetProperty("messages")[1].GetProperty("content").GetString()!);
                        var evidenceId = source.RootElement.GetProperty("messages")[0]
                            .GetProperty("id").GetString()!;
                        return Completion(new
                        {
                            edits = new[]
                            {
                                new
                                {
                                    action = "remember",
                                    content = "Shared durable candidate.",
                                    evidenceMessageIds = new[] { evidenceId }
                                }
                            }
                        });
                    }
                    if (path.EndsWith("/apply-template", StringComparison.Ordinal))
                    {
                        var body = await request.Content!.ReadAsStringAsync();
                        return Json(JsonSerializer.Serialize(new
                        {
                            prompt = new string('p', body.Length)
                        }));
                    }
                    if (path.EndsWith("/tokenize", StringComparison.Ordinal))
                    {
                        var body = await request.Content!.ReadAsStringAsync();
                        return Json(JsonSerializer.Serialize(new
                        {
                            count = body.Length * 2,
                            tokens = new[] { 1 }
                        }));
                    }
                    return Admission(request);
                });

                var result = await coordinator.ProcessOneAsync();

                Assert.True(result.Claimed);
                Assert.True(result.GeneratedCandidates);
                Assert.Equal(1, completionCalls); // one provider operation then yield, not a hidden multi-chunk drain
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                var statusAfterFirst = await store.GetStatusAsync(owner.Id, conversation.AgentId);
                Assert.Equal("pending", Assert.Single(statusAfterFirst.Runs, run => run.Kind == "dream").Status);
                for (var quantum = 0; quantum < 32; quantum++)
                {
                    var previousCalls = completionCalls;
                    if (!(await coordinator.ProcessOneAsync()).Claimed) break;
                    Assert.InRange(completionCalls - previousCalls, 0, 1);
                }
                Assert.True(completionCalls >= 3);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT
                      (SELECT count(*) FROM memory_dream_pages
                       WHERE conversation_id=@conversation),
                      (SELECT count(*) FROM memory_dream_receipts
                       WHERE source_message_id=ANY(@messages) AND stage=1),
                      (SELECT provider_calls FROM memory_maintenance_runs
                       WHERE conversation_id=@conversation AND kind='dream'
                       ORDER BY created_at DESC LIMIT 1),
                      (SELECT processed_count FROM memory_maintenance_runs
                       WHERE conversation_id=@conversation AND kind='dream'
                       ORDER BY created_at DESC LIMIT 1),
                      (SELECT count(*) FROM memory_write_candidates
                       WHERE content='Shared durable candidate.'),
                      (SELECT count(DISTINCT dream_page_id) FROM memory_write_candidates
                       WHERE content='Shared durable candidate.');
                    """, connection);
                verify.Parameters.AddWithValue("conversation", conversation.Id);
                verify.Parameters.AddWithValue("messages", ids.ToArray());
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(2L, reader.GetInt64(0));
                Assert.Equal(2L, reader.GetInt64(1));
                Assert.Equal(completionCalls, reader.GetInt32(2));
                Assert.Equal(2, reader.GetInt32(3));
                Assert.Equal(2L, reader.GetInt64(4));
                Assert.Equal(2L, reader.GetInt64(5));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task CoordinatorConsolidationDeletesOnlyVersionMatchedSuppliedPage()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-consolidate-{Guid.NewGuid():N}", "Maintenance Consolidate"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "preferences/editor", "Editor", "The user prefers Vim.");
                var remove = await wiki.UpsertAsync(owner.Id, agent, "preferences/vim", "Vim", "The preferred editor is Vim.");
                JsonDocument? observedPrompt = null;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith(
                            "/v1/chat/completions", StringComparison.Ordinal))
                    {
                        observedPrompt = JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync());
                        return Completion(new
                        {
                            updates = Array.Empty<object>(),
                            groups = new[]
                            {
                                new
                                {
                                    keepPageId = await SuppliedPageHandleAsync(request, keep.Path),
                                    deletePageIds = new[] { await SuppliedPageHandleAsync(request, remove.Path) }
                                }
                            }
                        });
                    }
                    return Admission(request);
                });

                Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates); // schedule/index unit
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var priorFailures = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs
                        SET attempts=4, last_error='earlier provider failures'
                        WHERE owner_user_id=@owner AND agent_id=@agent
                          AND kind='consolidate' AND status='pending';
                        """, connection);
                    priorFailures.Parameters.AddWithValue("owner", owner.Id);
                    priorFailures.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(1, await priorFailures.ExecuteNonQueryAsync());
                }
                for (var unit = 0; unit < 8 && observedPrompt is null; unit++)
                    Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates);

                using (observedPrompt)
                {
                    Assert.NotNull(observedPrompt);
                    Assert.Equal(MemoryMaintenanceCoordinator.ConsolidationCompletionTokens,
                        observedPrompt.RootElement.GetProperty("max_tokens").GetInt32());
                    Assert.False(observedPrompt.RootElement.GetProperty("chat_template_kwargs")
                        .GetProperty("enable_thinking").GetBoolean());
                    Assert.Equal(MemoryCompletionSchemas.Consolidation.Name,
                        observedPrompt.RootElement.GetProperty("response_format")
                            .GetProperty("json_schema").GetProperty("name").GetString());
                }
                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                Assert.Null(await wiki.GetByIdAsync(owner.Id, agent, remove.Id));
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var attempts = new NpgsqlCommand("""
                        SELECT attempts, last_error FROM memory_maintenance_runs
                        WHERE owner_user_id=@owner AND agent_id=@agent
                          AND kind='consolidate'
                        ORDER BY created_at DESC, id DESC LIMIT 1;
                        """, connection);
                    attempts.Parameters.AddWithValue("owner", owner.Id);
                    attempts.Parameters.AddWithValue("agent", agent);
                    await using var reader = await attempts.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(0, reader.GetInt32(0));
                    Assert.True(reader.IsDBNull(1));
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // Production 2026-11-11: run ca823b61 failed (and was retried from scratch) because its invalid plan arrived on
        // the run's last provider call, where no correction fits; that is the same "no valid plan" outcome as a failed
        // correction, which keeps the target unchanged and lets the run go on.
        [PostgreSqlFact]
        public async Task AnInvalidConsolidationPlanOnTheRunsLastCallKeepsTheTargetInsteadOfFailingTheRun()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-consolidate-{Guid.NewGuid():N}", "Maintenance Consolidate"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "preferences/editor", "Editor", "The user prefers Vim.");
                var remove = await wiki.UpsertAsync(owner.Id, agent, "preferences/vim", "Vim", "The preferred editor is Vim.");
                var completions = 0;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        completions++;
                        var keeper = await SuppliedPageHandleAsync(request, keep.Path);
                        // Updates the keeper of its own deletion group: a valid plan never does.
                        return Completion(new
                        {
                            updates = new[] { new { pageId = keeper, title = "Editor", markdown = "The user prefers Vim; reorganized." } },
                            groups = new[] { new { keepPageId = keeper, deletePageIds = new[] { await SuppliedPageHandleAsync(request, remove.Path) } } }
                        });
                    }
                    return Admission(request);
                });

                Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates); // schedule/index unit
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var lastCall = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs SET provider_calls=provider_call_limit-1
                        WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate' AND status='pending';
                        """, connection);
                    lastCall.Parameters.AddWithValue("owner", owner.Id);
                    lastCall.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(1, await lastCall.ExecuteNonQueryAsync());
                }
                for (var unit = 0; unit < 8 && completions == 0; unit++)
                    Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates);

                Assert.Equal(1, completions);
                Assert.Equal(keep, await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                Assert.Equal(remove, await wiki.GetByIdAsync(owner.Id, agent, remove.Id));
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var run = new NpgsqlCommand("""
                        SELECT attempts, last_error, ambiguous_count, provider_calls=provider_call_limit FROM memory_maintenance_runs
                        WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate'
                        ORDER BY created_at DESC, id DESC LIMIT 1;
                        """, connection);
                    run.Parameters.AddWithValue("owner", owner.Id);
                    run.Parameters.AddWithValue("agent", agent);
                    await using var reader = await run.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(0, reader.GetInt32(0));
                    Assert.True(reader.IsDBNull(1));
                    Assert.Equal(1, reader.GetInt32(2));
                    Assert.True(reader.GetBoolean(3));
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // Production 2026-11-07..12 (one agent's window failed every day) and a live replay: the plan ran past its output
        // reserve, a ProviderProtocolException outside the plan's validation, so it failed the run's attempt instead of
        // keeping the target like any other plan that brought nothing usable back.
        [PostgreSqlFact]
        public async Task AConsolidationPlanCutOffAtItsOutputLimitKeepsTheTargetInsteadOfFailingTheRun()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-consolidate-{Guid.NewGuid():N}", "Maintenance Consolidate"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "preferences/editor", "Editor", "The user prefers Vim.");
                var other = await wiki.UpsertAsync(owner.Id, agent, "preferences/vim", "Vim", "The preferred editor is Vim.");
                var completions = 0;
                var coordinator = Coordinator(owner.Id, request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Task.FromResult(Admission(request));
                    completions++;
                    return Task.FromResult(Json(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { index = 0, finish_reason = "length", message = new { role = "assistant", content = "{\"groups\":[],\"updates\":[{\"pageId\":\"p1\"" } } }
                    })));
                });

                for (var unit = 0; unit < 8 && completions == 0; unit++)
                    Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates);

                Assert.Equal(1, completions);
                Assert.Equal(keep, await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                Assert.Equal(other, await wiki.GetByIdAsync(owner.Id, agent, other.Id));
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var run = new NpgsqlCommand("""
                    SELECT attempts, last_error, ambiguous_count, provider_calls FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate'
                    ORDER BY created_at DESC, id DESC LIMIT 1;
                    """, connection);
                run.Parameters.AddWithValue("owner", owner.Id);
                run.Parameters.AddWithValue("agent", agent);
                await using var reader = await run.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0, reader.GetInt32(0));
                Assert.True(reader.IsDBNull(1));
                Assert.Equal(1, reader.GetInt32(2));
                Assert.Equal(1, reader.GetInt32(3));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // Production 2026-11-01..11-04: consolidation windows failed after five attempts while the GB10 curator was
        // unreachable, and each held the agent's next window until the following midnight. A Dreaming quantum already
        // waited for the provider; a consolidation quantum now does too: the run returns to pending without an attempt,
        // and the shared tracker holds it until the provider answers again.
        [PostgreSqlFact]
        public async Task AnUnreachableCuratorDefersAConsolidationRunWithoutSpendingAnAttempt()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-outage-{Guid.NewGuid():N}", "Maintenance Outage"));
            var agent = Guid.NewGuid();
            var probe = new ProviderOutageTests.ScriptedProbe();
            var outages = new ProviderOutageTests.RecordingOutageStore();
            await using var tracker = new ProviderOutageTracker(probe, outages,
                NullLogger<ProviderOutageTracker>.Instance, new ManualTimeProvider(DateTimeOffset.UtcNow));
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                await wiki.UpsertAsync(owner.Id, agent, "preferences/editor", "Editor", "The user prefers Vim.");
                await wiki.UpsertAsync(owner.Id, agent, "preferences/vim", "Vim", "The preferred editor is Vim.");
                var clock = new TensorFoldServerStatsTests.ManualClock();
                var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(
                    new TensorFoldServerStatsTests.Handler(_ => throw new InvalidOperationException("No stats read is expected.")),
                    NullLogger<TensorFoldServerStatsReader>.Instance, clock),
                    NullLogger<BackgroundProviderLoadGate>.Instance, clock, tracker);
                var completions = 0;
                var coordinator = Coordinator(owner.Id, request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Task.FromResult(Admission(request));
                    completions++;
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
                }, loadGate: gate);

                for (var unit = 0; unit < 8 && completions == 0; unit++)
                    Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates);

                Assert.True(completions >= 1);
                var reported = Assert.Single(outages.Saved);
                Assert.True(tracker.IsDown(reported.ProviderId));
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var run = new NpgsqlCommand("""
                    SELECT status, attempts, last_error, available_at > clock_timestamp() + interval '20 seconds'
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate';
                    """, connection);
                run.Parameters.AddWithValue("owner", owner.Id);
                run.Parameters.AddWithValue("agent", agent);
                await using var reader = await run.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("pending", reader.GetString(0));
                Assert.Equal(0, reader.GetInt32(1));
                Assert.True(reader.IsDBNull(2));
                Assert.True(reader.GetBoolean(3));
                Assert.False(await reader.ReadAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DreamChunkAtomicallyQueuesProvenanceAndReceiptsWithoutPrematureRecall()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-{Guid.NewGuid():N}", "Maintenance"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var messageResponse = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "My durable editor preference is Vim." });
                Assert.Equal(HttpStatusCode.Created, messageResponse.StatusCode);
                var sourceMessage = (await messageResponse.Content
                    .ReadFromJsonAsync<MessageResponse>())!;
                // PostgreSQL keeps microseconds; age to an exactly representable instant.
                var sourceAgedAt = MaintenanceTestClock.Shared.DayStart - MemoryMaintenanceStore.DreamMessageAge - TimeSpan.FromHours(1);
                var sourceCreatedAt = new DateTime(sourceAgedAt.Ticks - sourceAgedAt.Ticks % 10, DateTimeKind.Utc);
                await SetMessageCreatedAtAsync(connectionString, sourceMessage.Id, sourceCreatedAt);

                await using (var attachmentConnection = new NpgsqlConnection(connectionString))
                {
                    await attachmentConnection.OpenAsync();
                    await using var attachment = new NpgsqlCommand("""
                        INSERT INTO message_attachments (
                            id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                            original_file_name, kind, media_type, byte_length, sha256, content,
                            workspace_relative_path, attached_at)
                        VALUES (@id, @owner, @agent, @conversation, @message, 0,
                            'profile.txt', 'file', ' Text/Plain ; charset=utf-8', @length,
                            sha256(@content), @content,
                            @path, clock_timestamp());
                        """, attachmentConnection);
                    var attachmentId = Guid.NewGuid();
                    var content = Encoding.UTF8.GetBytes("The user's birthday is February 8th.");
                    attachment.Parameters.AddWithValue("id", attachmentId);
                    attachment.Parameters.AddWithValue("owner", user.Id);
                    attachment.Parameters.AddWithValue("agent", conversation.AgentId);
                    attachment.Parameters.AddWithValue("conversation", conversation.Id);
                    attachment.Parameters.AddWithValue("message", sourceMessage.Id);
                    attachment.Parameters.AddWithValue("length", content.LongLength);
                    attachment.Parameters.AddWithValue("content", content);
                    attachment.Parameters.AddWithValue("path", $"inbox/{attachmentId:D}/profile.txt");
                    Assert.Equal(1, await attachment.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = await store.ClaimAsync();
                Assert.NotNull(run);
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, run.Kind);
                run = await store.RegisterProviderCallAsync(run);
                Assert.NotNull(run);
                Assert.Equal(1, run.ProviderCalls);
                var messages = (await store.LoadDreamMessageBatchAsync(run, 10)).Messages;
                Assert.Contains(messages, item => item.Id == sourceMessage.Id);
                var admitted = messages.Where(item => item.Id == sourceMessage.Id).ToArray();
                Assert.Contains("birthday is February 8th", Assert.Single(admitted).Content,
                    StringComparison.OrdinalIgnoreCase);
                Assert.True(await store.CreateDreamPageAsync(run, admitted, 1, null));
                var page = await store.LoadDueDreamPageAsync(run);
                Assert.NotNull(page);
                Assert.True(await store.RecordDreamProgressAsync(run, page, admitted,
                [
                    new MemoryMaintenanceStore.DreamEdit(
                        MemoryEditAction.Remember,
                        "The user prefers Vim as their editor.",
                        [sourceMessage.Id])
                ], page.Messages.Count, 0, stageComplete: true));

                var queue = new MemoryEditQueue(connectionString);
                Assert.Empty(await queue.SearchAsync(
                    user.Id, conversation.AgentId, "Vim editor", 10));
                var queued = Assert.Single(await queue.ClaimBatchAsync(10));
                Assert.Equal(MemoryEditOrigin.Dream, queued.Origin);
                Assert.Equal(sourceMessage.Id, Assert.Single(queued.EvidenceMessageIds));
                Assert.Equal(sourceCreatedAt, queued.EffectiveAt);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT candidate.origin, candidate.effective_at,
                           candidate.evidence_message_ids, receipt.outcome
                    FROM memory_write_candidates candidate
                    JOIN memory_dream_receipts receipt
                      ON receipt.source_message_id = candidate.evidence_message_ids[1]
                    WHERE candidate.id = @id;
                    """, connection);
                command.Parameters.AddWithValue("id", queued.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("dream", reader.GetString(0));
                Assert.Equal(sourceCreatedAt, reader.GetDateTime(1));
                Assert.Equal([sourceMessage.Id], reader.GetFieldValue<Guid[]>(2));
                Assert.Equal("processed", reader.GetString(3));
                await reader.DisposeAsync();

                await using (var edit = new NpgsqlCommand("""
                    UPDATE messages SET content='My durable editor preference is Emacs.'
                    WHERE id=@message;
                    """, connection))
                {
                    edit.Parameters.AddWithValue("message", sourceMessage.Id);
                    Assert.Equal(1, await edit.ExecuteNonQueryAsync());
                }
                await using var invalidated = new NpgsqlCommand("""
                    SELECT
                      (SELECT count(*) FROM memory_dream_pages page
                       JOIN memory_dream_page_messages item ON item.page_id=page.id
                       WHERE item.source_message_id=@message),
                      (SELECT count(*) FROM memory_dream_receipts
                       WHERE source_message_id=@message),
                      (SELECT count(*) FROM memory_write_candidates
                       WHERE id=@candidate);
                    """, connection);
                invalidated.Parameters.AddWithValue("message", sourceMessage.Id);
                invalidated.Parameters.AddWithValue("candidate", queued.Id);
                await using var invalidationReader = await invalidated.ExecuteReaderAsync();
                Assert.True(await invalidationReader.ReadAsync());
                Assert.Equal(0L, invalidationReader.GetInt64(0));
                Assert.Equal(0L, invalidationReader.GetInt64(1));
                Assert.Equal(0L, invalidationReader.GetInt64(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task MaintenanceStatusEndpointIsOwnerScopedAndReportsDurableBacklog()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-owner-{Guid.NewGuid():N}", "Maintenance Owner"));
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-other-{Guid.NewGuid():N}", "Maintenance Other"));
            try
            {
                using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
                using var ownerClient = ownerFactory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(ownerClient);
                using var message = await ownerClient.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "A durable fact waiting for dreaming." });
                Assert.Equal(HttpStatusCode.Created, message.StatusCode);

                using var response = await ownerClient.GetAsync(
                    $"/api/agents/{conversation.AgentId}/memory-wiki/maintenance");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(0, payload.RootElement.GetProperty("pageCount").GetInt64());
                Assert.Equal(1, payload.RootElement.GetProperty("dreamBacklog").GetInt64());
                Assert.Equal(24, payload.RootElement.GetProperty("messageAgeHours").GetInt32());
                Assert.Equal(0, payload.RootElement.GetProperty("unprocessableDreamMessages").GetInt64());
                Assert.Equal(ServerTimeZoneName.Describe(TimeZoneInfo.Local, DateTime.UtcNow), payload.RootElement.GetProperty("maintenanceTimeZone").GetString());
                Assert.Equal(30, payload.RootElement
                    .GetProperty("consolidationAssuranceDays").GetInt32());
                Assert.Equal(7, payload.RootElement
                    .GetProperty("consolidationTargetCatchUpDays").GetInt32());
                Assert.Equal(24, payload.RootElement
                    .GetProperty("consolidationHardCallLimit").GetInt32());
                var consolidationProgress = payload.RootElement
                    .GetProperty("consolidationProgress");
                Assert.Equal(0, consolidationProgress
                    .GetProperty("currentRevision").GetInt64());
                Assert.Equal(0, consolidationProgress
                    .GetProperty("pendingReviewPages").GetInt64());
                Assert.False(consolidationProgress
                    .GetProperty("throughputWarning").GetBoolean());
                var transcript = Assert.Single(payload.RootElement
                    .GetProperty("transcripts").EnumerateArray());
                Assert.Equal(conversation.Id.ToString("D"),
                    transcript.GetProperty("conversationId").GetString());
                Assert.Equal(1, transcript.GetProperty("backlogMessages").GetInt64());
                // The Dream forecast: a message written just now is too young, and is dreamed at a later midnight.
                Assert.Equal(1, transcript.GetProperty("newMessages").GetInt64());
                Assert.Equal("message_age", transcript.GetProperty("nextRunState").GetString());
                var nextRunAt = transcript.GetProperty("nextRunAt").GetDateTime();
                Assert.True(nextRunAt > DateTime.UtcNow.AddHours(23) && nextRunAt < DateTime.UtcNow.AddHours(50));
                Assert.True(transcript.GetProperty("newMessagesEligibleAt").GetDateTime() > DateTime.UtcNow.AddHours(23));
                Assert.Equal(JsonValueKind.Null, transcript.GetProperty("lastRunStatus").ValueKind);
                var nextCycleAt = payload.RootElement.GetProperty("nextCycleAt").GetDateTime();
                Assert.True(nextCycleAt > DateTime.UtcNow && nextCycleAt <= DateTime.UtcNow.AddHours(25));
                Assert.False(payload.RootElement.GetProperty("dreamHeldForCuration").GetBoolean());
                Assert.Equal(100, payload.RootElement.GetProperty("dreamCandidateHoldLimit").GetInt32());
                Assert.False(payload.RootElement.GetProperty("transcriptsTruncated").GetBoolean());
                Assert.Equal(0, payload.RootElement.GetProperty("quarantinedIndexSources").GetInt64());

                using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
                using var otherClient = otherFactory.CreateClient();
                using var hidden = await otherClient.GetAsync(
                    $"/api/agents/{conversation.AgentId}/memory-wiki/maintenance");
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationSnapshotCarriesAcrossBudgetedCyclesAndCompletesExplicitly()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-cursor-{Guid.NewGuid():N}", "Maintenance Cursor"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var previousId = Guid.NewGuid();
                var scanCutoff = DateTime.UtcNow - TimeSpan.FromDays(2);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, kind, status, cutoff_at,
                        target_revision, target_page_count, provider_calls,
                        provider_call_limit, consolidation_complete, completed_at, created_at)
                    VALUES (@id, @owner, @agent, 'consolidate', 'succeeded',
                        @cutoff, 0, 12, 6, 6, FALSE, @cutoff, @cutoff);
                    """, connection))
                {
                    seed.Parameters.AddWithValue("id", previousId);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    seed.Parameters.AddWithValue("cutoff", scanCutoff);
                    Assert.Equal(1, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                Guid currentId;
                DateTime cutoffAt;
                await using (var current = new NpgsqlCommand("""
                    SELECT id, cutoff_at, target_revision, target_page_count,
                           provider_call_limit, consolidation_complete
                    FROM memory_maintenance_runs
                    WHERE owner_user_id = @owner AND agent_id = @agent
                      AND kind = 'consolidate' AND status = 'pending';
                    """, connection))
                {
                    current.Parameters.AddWithValue("owner", owner.Id);
                    current.Parameters.AddWithValue("agent", agent);
                    await using var reader = await current.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    currentId = reader.GetGuid(0);
                    cutoffAt = reader.GetDateTime(1);
                    Assert.Equal(scanCutoff, cutoffAt, TimeSpan.FromMilliseconds(1));
                    Assert.Equal(0L, reader.GetInt64(2));
                    Assert.Equal(12, reader.GetInt32(3));
                    Assert.Equal(6, reader.GetInt32(4));
                    Assert.False(reader.GetBoolean(5));
                }

                var leaseId = Guid.NewGuid();
                await using (var lease = new NpgsqlCommand("""
                    UPDATE memory_maintenance_runs
                    SET status = 'processing', locked_at = clock_timestamp(), lease_id = @lease
                    WHERE id = @id;
                    """, connection))
                {
                    lease.Parameters.AddWithValue("lease", leaseId);
                    lease.Parameters.AddWithValue("id", currentId);
                    Assert.Equal(1, await lease.ExecuteNonQueryAsync());
                }
                var run = new MemoryMaintenanceStore.MaintenanceRun(
                    currentId, owner.Id, agent, null,
                    MemoryMaintenanceStore.MaintenanceKind.Consolidate,
                    cutoffAt, 0, 0, 0, 0, leaseId,
                    TargetRevision: 0, TargetPageCount: 12);
                Assert.True(await store.CompleteAsync(run));

                await using var verify = new NpgsqlCommand(
                    "SELECT consolidation_complete FROM memory_maintenance_runs WHERE id = @id;",
                    connection);
                verify.Parameters.AddWithValue("id", currentId);
                await using var verifyReader = await verify.ExecuteReaderAsync();
                Assert.True(await verifyReader.ReadAsync());
                Assert.True(verifyReader.GetBoolean(0));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ClaimPrioritizesSixHourOverdueConsolidationThenDreamWork()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-fair-{Guid.NewGuid():N}", "Maintenance Fair"));
            var firstAgent = Guid.NewGuid();
            var secondAgent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, firstAgent);
                await InsertAgent(connectionString, owner.Id, secondAgent);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, kind, cutoff_at, created_at, updated_at)
                    VALUES
                        (gen_random_uuid(), @owner, @first_agent, 'consolidate',
                            clock_timestamp(), '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
                        (gen_random_uuid(), @owner, @first_agent, 'dream',
                            clock_timestamp(), '2026-01-01T00:00:01Z', '2026-01-01T00:00:01Z'),
                        (gen_random_uuid(), @owner, @second_agent, 'dream',
                            clock_timestamp(), '2026-01-01T00:00:02Z', '2026-01-01T00:00:02Z');
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("first_agent", firstAgent);
                    seed.Parameters.AddWithValue("second_agent", secondAgent);
                    Assert.Equal(3, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                var first = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                Assert.Equal(firstAgent, first.AgentId);
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Consolidate, first.Kind);
                Assert.True(await store.CompleteAsync(first));

                var second = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                Assert.Equal(firstAgent, second.AgentId);
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, second.Kind);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task WikiRevisionsAndAdaptiveDailyConsolidationSnapshotAreMonotonic()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-revisions-{Guid.NewGuid():N}",
                "Maintenance Revisions"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agent_memory_wiki_pages (
                        id, owner_user_id, agent_id, path, title, markdown)
                    SELECT gen_random_uuid(), @owner, @agent,
                           'facts/page-' || lpad(value::text, 3, '0'),
                           'Page ' || value, 'Durable fact ' || value
                    FROM generate_series(1, 100) value;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(100, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                await using (var snapshot = new NpgsqlCommand("""
                    SELECT state.current_revision, count(DISTINCT page.revision),
                           run.target_revision, run.target_page_count,
                           run.provider_call_limit
                    FROM agent_memory_wiki_state state
                    JOIN agent_memory_wiki_pages page
                      ON page.owner_user_id=state.owner_user_id
                     AND page.agent_id=state.agent_id
                    JOIN memory_maintenance_runs run
                      ON run.owner_user_id=state.owner_user_id
                     AND run.agent_id=state.agent_id
                     AND run.kind='consolidate' AND run.status='pending'
                    WHERE state.owner_user_id=@owner AND state.agent_id=@agent
                    GROUP BY state.current_revision, run.target_revision,
                             run.target_page_count, run.provider_call_limit;
                    """, connection))
                {
                    snapshot.Parameters.AddWithValue("owner", owner.Id);
                    snapshot.Parameters.AddWithValue("agent", agent);
                    await using var reader = await snapshot.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(100L, reader.GetInt64(0));
                    Assert.Equal(100L, reader.GetInt64(1));
                    Assert.Equal(100L, reader.GetInt64(2));
                    Assert.Equal(100, reader.GetInt32(3));
                    Assert.Equal(15, reader.GetInt32(4));
                }

                await using (var mutate = new NpgsqlCommand("""
                    UPDATE agent_memory_wiki_pages
                    SET markdown=markdown || ' corrected', updated_at=clock_timestamp()
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND path='facts/page-001';
                    DELETE FROM agent_memory_wiki_pages
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND path='facts/page-002';
                    """, connection))
                {
                    mutate.Parameters.AddWithValue("owner", owner.Id);
                    mutate.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(2, await mutate.ExecuteNonQueryAsync());
                }
                await using var verify = new NpgsqlCommand("""
                    SELECT state.current_revision,
                           (SELECT revision FROM agent_memory_wiki_pages
                            WHERE owner_user_id=@owner AND agent_id=@agent
                              AND path='facts/page-001'),
                           run.target_revision
                    FROM agent_memory_wiki_state state
                    JOIN memory_maintenance_runs run
                      ON run.owner_user_id=state.owner_user_id AND run.agent_id=state.agent_id
                     AND run.kind='consolidate' AND run.status='pending'
                    WHERE state.owner_user_id=@owner AND state.agent_id=@agent;
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using var verifyReader = await verify.ExecuteReaderAsync();
                Assert.True(await verifyReader.ReadAsync());
                Assert.Equal(102L, verifyReader.GetInt64(0));
                Assert.Equal(101L, verifyReader.GetInt64(1));
                Assert.Equal(100L, verifyReader.GetInt64(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationWaitsForPendingWikiCurationForTheSameAgent()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-curation-order-{Guid.NewGuid():N}",
                "Maintenance Curation Order"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                await new MemoryEditQueue(connectionString).EnqueueAsync(
                    owner.Id, agent, MemoryEditAction.Remember, "durable pending fact");

                Assert.Null(await store.ClaimAsync());

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var curate = new NpgsqlCommand("""
                        UPDATE memory_write_candidates
                        SET status='curated', updated_at=clock_timestamp()
                        WHERE owner_user_id=@owner AND agent_id=@agent
                          AND status='pending';
                        """, connection);
                    curate.Parameters.AddWithValue("owner", owner.Id);
                    curate.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(1, await curate.ExecuteNonQueryAsync());
                }

                var claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(agent, claimed.AgentId);
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Consolidate, claimed.Kind);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationIndexWaitsForLockedFrozenPageInsteadOfSkippingIt()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-index-lock-{Guid.NewGuid():N}",
                "Maintenance Index Lock"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                await new MemoryWikiStore(connectionString).UpsertAsync(
                    owner.Id, agent, "facts/locked", "Locked", "Durable locked fact");
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());

                await using var lockConnection = new NpgsqlConnection(connectionString);
                await lockConnection.OpenAsync();
                await using var transaction = await lockConnection.BeginTransactionAsync();
                await using (var takeLock = new NpgsqlCommand("""
                    SELECT id FROM agent_memory_wiki_pages
                    WHERE owner_user_id=@owner AND agent_id=@agent
                    FOR UPDATE;
                    """, lockConnection, transaction))
                {
                    takeLock.Parameters.AddWithValue("owner", owner.Id);
                    takeLock.Parameters.AddWithValue("agent", agent);
                    Assert.NotNull(await takeLock.ExecuteScalarAsync());
                }

                var refresh = store.RefreshConsolidationIndexAsync(run);
                await Task.Delay(150);
                Assert.False(refresh.IsCompleted);
                await transaction.RollbackAsync();
                Assert.Equal(1, await refresh);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationIndexesEmbeddingsInBatchesAndFindsFarExactNeighbors()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-neighbors-{Guid.NewGuid():N}",
                "Maintenance Neighbors"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var first = await wiki.UpsertAsync(
                    owner.Id, agent, "a/canonical", "Editor Preference", "The user prefers Vim.");
                for (var index = 0; index < 20; index++)
                    await wiki.UpsertAsync(owner.Id, agent, $"middle/page-{index:D2}",
                        $"Unrelated {index}", $"Independent durable fact {index}.");
                var duplicate = await wiki.UpsertAsync(
                    owner.Id, agent, "z/duplicate", "editor preference", "The user prefers Vim.\r\n");

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                MemoryMaintenanceStore.MaintenanceRun run;
                while (true)
                {
                    run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                        await store.ClaimAsync());
                    if (run.AgentId == agent) break;
                    Assert.True(await store.CompleteAsync(run));
                }
                Assert.Equal(22, await store.RefreshConsolidationIndexAsync(run));

                run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                Assert.Equal(agent, run.AgentId);
                await using (var configure = new NpgsqlConnection(connectionString))
                {
                    await configure.OpenAsync();
                    await using var update = new NpgsqlCommand("""
                        UPDATE providers p SET model='embedding-model',embedding_dimensions=2
                        FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id;
                        """, configure);
                    update.Parameters.AddWithValue("owner", owner.Id); await update.ExecuteNonQueryAsync();
                }
                var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(
                    PostgresTestSupport.Configuration(connectionString, "ignored", "Ignored")).GetDefaultEmbeddingAsync(owner.Id, CancellationToken.None));
                var providerIdentity = provider.Id.ToString("D");
                var providerFingerprint = EmbeddingIndexProfile.Fingerprint(provider);
                var batch = await store.LoadConsolidationEmbeddingBatchAsync(
                    run, providerIdentity, "embedding-model", 2, providerFingerprint);
                Assert.Equal(22, batch.Count);
                var registered = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.RegisterProviderCallAsync(run));
                Assert.True(await store.ApplyConsolidationEmbeddingsAsync(
                    registered, batch,
                    batch.Select(_ => (IReadOnlyList<float[]>)new[] { new[] { 0.25f, 0.75f }, new[] { 0.75f, 0.25f } }).ToArray(),
                    providerIdentity, "embedding-model", 2, providerFingerprint));

                run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                var neighborhood = Assert.IsType<MemoryMaintenanceStore.ConsolidationNeighborhood>(
                    await store.LoadConsolidationNeighborhoodAsync(run));
                Assert.Equal(first.Id, neighborhood.Target.Page.Id);
                Assert.Contains(neighborhood.Candidates,
                    candidate => candidate.Page.Id == duplicate.Id);
                // A legacy unusable child must not turn NaN into a high-ranked
                // neighbor or unsupported curation evidence through native max().
                await using (var invalid = new NpgsqlConnection(connectionString))
                {
                    await invalid.OpenAsync();
                    await using var corrupt = new NpgsqlCommand(
                        "UPDATE memory_consolidation_embedding_chunks SET embedding='[0,0]'::public.vector WHERE page_id=@page", invalid);
                    corrupt.Parameters.AddWithValue("page", duplicate.Id);
                    Assert.Equal(1, await corrupt.ExecuteNonQueryAsync());
                }
                var corruption = await Assert.ThrowsAsync<WikiEmbeddingCorruptionException>(() => store.LoadConsolidationNeighborhoodAsync(run));
                Assert.True(await store.RepairMalformedConsolidationCacheAsync(run, corruption.Proofs));
                run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                var rebuild = await store.LoadConsolidationEmbeddingBatchAsync(run, providerIdentity, "embedding-model", 2, providerFingerprint);
                Assert.Equal(duplicate.Id, Assert.Single(rebuild).PageId);
                // The innocent target's set and every authoritative page remain intact.
                Assert.Equal(first.Revision, (await wiki.GetByIdAsync(owner.Id, agent, first.Id))!.Revision);
                Assert.Equal(duplicate.Markdown, (await wiki.GetByIdAsync(owner.Id, agent, duplicate.Id))!.Markdown);
                registered = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.RegisterProviderCallAsync(run));
                Assert.True(await store.ApplyConsolidationEmbeddingsAsync(registered, rebuild,
                    rebuild.Select(_ => (IReadOnlyList<float[]>)new[] { new[] { 0.25f, 0.75f }, new[] { 0.75f, 0.25f } }).ToArray(),
                    providerIdentity, "embedding-model", 2, providerFingerprint));
                run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                Assert.Contains((await store.LoadConsolidationNeighborhoodAsync(run))!.Candidates, candidate => candidate.Page.Id == duplicate.Id);
                Assert.True(await store.ReleaseAsync(run));

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var chunks = new NpgsqlCommand("SELECT count(*) FROM memory_consolidation_embedding_chunks WHERE owner_user_id=@owner AND agent_id=@agent", connection))
                {
                    chunks.Parameters.AddWithValue("owner", owner.Id); chunks.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(22L, await chunks.ExecuteScalarAsync());
                }
                await using var verify = new NpgsqlCommand("""
                    SELECT count(*), min(embedding_dimensions), max(embedding_dimensions)
                    FROM memory_consolidation_page_state
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND embedding_revision=indexed_revision;
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(22L, reader.GetInt64(0));
                Assert.Equal(2, reader.GetInt32(1));
                Assert.Equal(2, reader.GetInt32(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task EmbeddingProfileChangeImmediatelySchedulesWikiVectorRebuild()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-embedding-profile-{Guid.NewGuid():N}",
                "Maintenance Embedding Profile"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var page = await new MemoryWikiStore(connectionString).UpsertAsync(
                    owner.Id, agent, "facts/profile", "Profile", "Durable embedding profile fact.");
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(agent, run.AgentId);
                Assert.True(await store.RefreshConsolidationIndexAsync(run) > 0);
                run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        UPDATE memory_consolidation_page_state state
                        SET embedding='[1,0,0]'::public.vector,
                            embedding_provider=provider.id::text,
                            embedding_model=provider.model,
                            embedding_dimensions=provider.embedding_dimensions,
                            embedding_revision=@revision,
                            last_reviewed_revision=@revision,
                            last_reviewed_at=clock_timestamp()
                        FROM provider_defaults defaults
                        JOIN providers provider
                          ON provider.id=defaults.default_embedding_provider_id
                        WHERE state.page_id=@page_id
                          AND defaults.owner_user_id IS NULL;
                        UPDATE providers provider
                        SET embedding_dimensions=4,
                            configuration=provider.configuration || jsonb_build_object('embeddingDimensions', 4)
                        FROM provider_defaults defaults
                        WHERE provider.id=defaults.default_embedding_provider_id
                          AND defaults.owner_user_id IS NULL;
                        """, connection);
                    seed.Parameters.AddWithValue("page_id", page.Id);
                    seed.Parameters.AddWithValue("revision", page.Revision);
                    Assert.Equal(2, await seed.ExecuteNonQueryAsync());
                }
                Assert.True(await store.CompleteAsync(run));

                // The preceding completed window is fresh, so this can only be
                // scheduled by the changed embedding profile rather than the daily cadence.
                await store.EnsureDueRunsAsync();
                var rebuild = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Consolidate, rebuild.Kind);
                Assert.Equal(agent, rebuild.AgentId);
                var pending = await store.LoadConsolidationEmbeddingBatchAsync(
                    rebuild, "ignored", "ignored", 4, new byte[32]);
                Assert.Single(pending);
                Assert.Equal(page.Id, pending[0].PageId);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationSchedulesExactlyOneBoundedDailyWindowPerAgent()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-per-agent-{Guid.NewGuid():N}",
                "Maintenance Per Agent"));
            var smallAgent = Guid.NewGuid();
            var largeAgent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, smallAgent);
                await InsertAgent(connectionString, owner.Id, largeAgent);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agent_memory_wiki_pages (
                        id, owner_user_id, agent_id, path, title, markdown)
                    VALUES (gen_random_uuid(), @owner, @small, 'facts/one', 'One', 'One fact');
                    INSERT INTO agent_memory_wiki_pages (
                        id, owner_user_id, agent_id, path, title, markdown)
                    SELECT gen_random_uuid(), @owner, @large,
                           'facts/page-' || lpad(value::text, 3, '0'),
                           'Page ' || value, 'Durable fact ' || value
                    FROM generate_series(1, 200) value;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("small", smallAgent);
                    seed.Parameters.AddWithValue("large", largeAgent);
                    Assert.Equal(201, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                await store.EnsureDueRunsAsync();

                await using var verify = new NpgsqlCommand("""
                    SELECT agent_id, count(*), min(provider_call_limit),
                           max(provider_call_limit), min(target_page_count)
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=ANY(@agents)
                      AND kind='consolidate' AND status IN ('pending','processing')
                    GROUP BY agent_id ORDER BY agent_id;
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agents", new[] { smallAgent, largeAgent });
                var observations = new Dictionary<Guid, (long Count, int Min, int Max, int Pages)>();
                await using var reader = await verify.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    observations.Add(reader.GetGuid(0), (
                        reader.GetInt64(1), reader.GetInt32(2),
                        reader.GetInt32(3), reader.GetInt32(4)));
                Assert.Equal((1L, 6, 6, 1), observations[smallAgent]);
                Assert.Equal((1L, 24, 24, 200), observations[largeAgent]);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationDatabaseWorkStopsAtItsDailyBoundAndResumesTheSnapshot()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-database-bound-{Guid.NewGuid():N}",
                "Maintenance Database Bound"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agent_memory_wiki_pages (
                        id, owner_user_id, agent_id, path, title, markdown)
                    SELECT gen_random_uuid(), @owner, @agent,
                           'facts/page-' || lpad(value::text, 4, '0'),
                           'Page ' || value,
                           CASE WHEN value=1 THEN repeat('😀', 260000)
                                ELSE 'Durable fact ' || value END
                    FROM generate_series(1, 2050) value;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(2050, await seed.ExecuteNonQueryAsync());
                }

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                DateTime frozenCutoff = default;
                long frozenRevision = 0;
                for (var unit = 0; unit < 20; unit++)
                {
                    var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                        await store.ClaimAsync());
                    if (run.AgentId != agent)
                    {
                        Assert.True(await store.CompleteAsync(run));
                        continue;
                    }
                    frozenCutoff = run.CutoffAt;
                    frozenRevision = run.TargetRevision!.Value;
                    var refreshed = await store.RefreshConsolidationIndexAsync(run);
                    Assert.InRange(refreshed, 1,
                        MemoryMaintenanceStore.ConsolidationIndexBatchSize);
                    if (run.DatabasePages + refreshed
                        >= MemoryMaintenanceStore.MaxConsolidationDatabasePagesPerDay) break;
                }

                await using (var bounded = new NpgsqlCommand("""
                    SELECT status, database_pages, consolidation_complete,
                           (SELECT count(*) FROM agent_memory_wiki_pages page
                            LEFT JOIN memory_consolidation_page_state state
                              ON state.page_id=page.id
                            WHERE page.owner_user_id=@owner AND page.agent_id=@agent
                              AND (state.page_id IS NULL
                                OR state.indexed_revision<>page.revision)),
                           (SELECT max(octet_length(state.routing_text))
                            FROM memory_consolidation_page_state state
                            WHERE state.owner_user_id=@owner AND state.agent_id=@agent)
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='consolidate'
                    ORDER BY created_at DESC, id DESC LIMIT 1;
                    """, connection))
                {
                    bounded.Parameters.AddWithValue("owner", owner.Id);
                    bounded.Parameters.AddWithValue("agent", agent);
                    await using var reader = await bounded.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("succeeded", reader.GetString(0));
                    Assert.Equal(MemoryMaintenanceStore.MaxConsolidationDatabasePagesPerDay,
                        reader.GetInt32(1));
                    Assert.False(reader.GetBoolean(2));
                    Assert.Equal(2L, reader.GetInt64(3));
                    Assert.InRange(reader.GetInt32(4), 1, 65_536);
                }

                await using (var age = new NpgsqlCommand("""
                    UPDATE memory_maintenance_runs
                    SET completed_at=clock_timestamp() - interval '25 hours',
                        updated_at=clock_timestamp()
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='consolidate';
                    """, connection))
                {
                    age.Parameters.AddWithValue("owner", owner.Id);
                    age.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(1, await age.ExecuteNonQueryAsync());
                }
                await store.EnsureDueRunsAsync();
                await using var continuation = new NpgsqlCommand("""
                    SELECT cutoff_at, target_revision, target_page_count,
                           provider_call_limit, database_pages, consolidation_complete
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='consolidate' AND status='pending';
                    """, connection);
                continuation.Parameters.AddWithValue("owner", owner.Id);
                continuation.Parameters.AddWithValue("agent", agent);
                await using var continuationReader = await continuation.ExecuteReaderAsync();
                Assert.True(await continuationReader.ReadAsync());
                Assert.Equal(frozenCutoff, continuationReader.GetDateTime(0),
                    TimeSpan.FromMilliseconds(1));
                Assert.Equal(frozenRevision, continuationReader.GetInt64(1));
                Assert.Equal(2050, continuationReader.GetInt32(2));
                Assert.Equal(24, continuationReader.GetInt32(3));
                Assert.Equal(0, continuationReader.GetInt32(4));
                Assert.False(continuationReader.GetBoolean(5));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DeterministicConsolidationReviewCannotOvershootDatabaseDailyBound()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-review-bound-{Guid.NewGuid():N}",
                "Maintenance Review Bound"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var first = await wiki.UpsertAsync(
                    owner.Id, agent, "facts/first", "Duplicate", "Same durable fact");
                var second = await wiki.UpsertAsync(
                    owner.Id, agent, "facts/second", "Duplicate", "Same durable fact");
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                var indexing = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.Equal(2, await store.RefreshConsolidationIndexAsync(indexing));

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var nearLimit = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs
                        SET database_pages=@database_pages
                        WHERE id=@run;
                        """, connection);
                    nearLimit.Parameters.AddWithValue("database_pages",
                        MemoryMaintenanceStore.MaxConsolidationDatabasePagesPerDay - 1);
                    nearLimit.Parameters.AddWithValue("run", indexing.Id);
                    Assert.Equal(1, await nearLimit.ExecuteNonQueryAsync());
                }

                var review = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                    await store.ClaimAsync());
                Assert.False(await store.ApplyConsolidationReviewAsync(
                    review, [first, second], [second.Id], [first.Id, second.Id],
                    0, providerCallRegistered: false));
                Assert.True(await store.ApplyConsolidationReviewAsync(
                    review, [first], [], [first.Id], 0, providerCallRegistered: false));

                await using var verifyConnection = new NpgsqlConnection(connectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT status, database_pages FROM memory_maintenance_runs
                    WHERE id=@run;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("run", review.Id);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.Equal(MemoryMaintenanceStore.MaxConsolidationDatabasePagesPerDay,
                    reader.GetInt32(1));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ConsolidationMutationDuringInferenceRetainsTheChangedPage()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-consolidation-race-{Guid.NewGuid():N}",
                "Maintenance Consolidation Race"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "facts/editor",
                    "Editor", "The user prefers Vim.");
                var changed = await wiki.UpsertAsync(owner.Id, agent, "facts/vim",
                    "Vim", "The preferred editor is Vim.");
                var inferenceCalls = 0;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith(
                            "/v1/chat/completions", StringComparison.Ordinal))
                        return Admission(request);
                    inferenceCalls++;
                    if (inferenceCalls == 1)
                        await wiki.UpsertAsync(owner.Id, agent, changed.Path, changed.Title,
                            "The user now prefers Helix; preserve this correction.");
                    return Completion(new
                    {
                        updates = Array.Empty<object>(),
                        groups = new[]
                        {
                            new
                            {
                                keepPageId = await SuppliedPageHandleAsync(request, keep.Path),
                                deletePageIds = new[] { await SuppliedPageHandleAsync(request, changed.Path) }
                            }
                        }
                    });
                });

                for (var unit = 0; unit < 12; unit++)
                    if (!(await coordinator.ProcessOneAsync()).Claimed) break;

                var retained = Assert.IsType<MemoryWikiStore.WikiPage>(
                    await wiki.GetByIdAsync(owner.Id, agent, changed.Id));
                Assert.Contains("Helix", retained.Markdown, StringComparison.Ordinal);
                Assert.True(retained.Revision > changed.Revision);
                Assert.True(inferenceCalls >= 1);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT max(attempts), count(*) FILTER (WHERE last_error IS NOT NULL)
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='consolidate';
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0, reader.GetInt32(0));
                Assert.Equal(0L, reader.GetInt64(1));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OptionalEmbeddingFailureFallsBackToLexicalConsolidationForTheWindow(bool protocolFailure)
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-embedding-fallback-{Guid.NewGuid():N}",
                "Maintenance Embedding Fallback"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "facts/editor",
                    "Editor", "The user prefers Vim.");
                var remove = await wiki.UpsertAsync(owner.Id, agent, "facts/vim",
                    "Vim", "The preferred editor is Vim.");
                var embeddingCalls = 0;
                var completionCalls = 0;
                var configuration = PostgresTestSupport.Configuration(connectionString,
                    "embedding-registry-unused", "Unused identity");
                var embeddingSnapshot = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                    .GetDefaultEmbeddingAsync(owner.Id, CancellationToken.None));
                await using (var embeddingConfigurationConnection = new NpgsqlConnection(connectionString))
                {
                    await embeddingConfigurationConnection.OpenAsync();
                    await using var configure = new NpgsqlCommand("""
                        UPDATE providers SET type='vllm',base_url='http://provider.invalid/',model='maintenance-model',
                            embedding_dimensions=2,configuration=@configuration::jsonb WHERE id=@provider;
                        """, embeddingConfigurationConnection);
                    configure.Parameters.AddWithValue("provider", embeddingSnapshot.Id);
                    configure.Parameters.AddWithValue("configuration", ThinkingTestConfiguration.Boolean);
                    await configure.ExecuteNonQueryAsync();
                }
                embeddingSnapshot = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                    .GetDefaultEmbeddingAsync(owner.Id, CancellationToken.None));
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/v1/embeddings", StringComparison.Ordinal))
                    {
                        embeddingCalls++;
                        using var body = JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync());
                        Assert.Equal("maintenance-model",
                            body.RootElement.GetProperty("model").GetString());
                        Assert.Equal(2, body.RootElement.GetProperty("input").GetArrayLength());
                        return protocolFailure ? Json("{\"data\":[]}")
                            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        completionCalls++;
                        return Completion(new
                        {
                            updates = Array.Empty<object>(),
                            groups = new[]
                            {
                                new
                                {
                                    keepPageId = await SuppliedPageHandleAsync(request, keep.Path),
                                    deletePageIds = new[] { await SuppliedPageHandleAsync(request, remove.Path) }
                                }
                            }
                        });
                    }
                    return Admission(request);
                }, useEmbeddingProvider: true, embeddingSnapshot: embeddingSnapshot);

                for (var unit = 0; unit < 12
                    && await wiki.GetByIdAsync(owner.Id, agent, remove.Id) is not null; unit++)
                    await coordinator.ProcessOneAsync();

                Assert.Equal(1, embeddingCalls);
                Assert.Equal(1, completionCalls);
                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                Assert.Null(await wiki.GetByIdAsync(owner.Id, agent, remove.Id));
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT embedding_unavailable, provider_calls, attempts, last_error
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='consolidate'
                    ORDER BY created_at DESC, id DESC LIMIT 1;
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.Equal(2, reader.GetInt32(1));
                Assert.Equal(0, reader.GetInt32(2));
                Assert.True(reader.IsDBNull(3));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task OversizedConsolidationUsesDurableChunksBeforeDeletingTarget()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-chunks-{Guid.NewGuid():N}",
                "Maintenance Chunks"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "a/editor",
                    "Editor", "The user prefers Vim for all editing.");
                var remove = await wiki.UpsertAsync(owner.Id, agent, "z/editor-history",
                    "Editor History", string.Concat(Enumerable.Repeat(
                        "The user prefers Vim for all editing. ", 700)));
                var chunkCalls = 0;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/props", StringComparison.Ordinal))
                        return Json("{\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
                    if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                        return Json("{\"data\":[{\"id\":\"maintenance-model\",\"n_ctx\":32768,\"max_model_len\":32768}],\"models\":[{\"name\":\"maintenance-model\",\"capabilities\":[\"completion\"]}]}");
                    if (path.EndsWith("/apply-template", StringComparison.Ordinal))
                    {
                        var body = await request.Content!.ReadAsStringAsync();
                        return Json(JsonSerializer.Serialize(new { prompt = body }));
                    }
                    if (path.EndsWith("/tokenize", StringComparison.Ordinal))
                    {
                        var body = await request.Content!.ReadAsStringAsync();
                        return Json(JsonSerializer.Serialize(new
                        {
                            count = body.Length,
                            tokens = new[] { 1 }
                        }));
                    }
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        using var body = JsonDocument.Parse(
                            await request.Content!.ReadAsByteArrayAsync());
                        var schema = body.RootElement.GetProperty("response_format")
                            .GetProperty("json_schema").GetProperty("name").GetString();
                        if (schema == MemoryCompletionSchemas.ConsolidationChunk.Name)
                        {
                            chunkCalls++;
                            return Completion(new { covered = true });
                        }
                        return Completion(new { groups = Array.Empty<object>(), updates = Array.Empty<object>() });
                    }
                    throw new InvalidOperationException($"Unexpected provider path {path}.");
                });

                for (var unit = 0; unit < 20
                    && await wiki.GetByIdAsync(owner.Id, agent, remove.Id) is not null; unit++)
                    await coordinator.ProcessOneAsync();

                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                if (await wiki.GetByIdAsync(owner.Id, agent, remove.Id) is not null)
                {
                    await using var diagnosticsConnection = new NpgsqlConnection(connectionString);
                    await diagnosticsConnection.OpenAsync();
                    await using var diagnostics = new NpgsqlCommand("""
                        SELECT run.status, run.provider_calls, run.provider_call_limit,
                               run.chunk_count, run.attempts, run.last_error,
                               state.chunk_offset, state.last_reviewed_revision
                        FROM memory_maintenance_runs run
                        LEFT JOIN memory_consolidation_page_state state
                          ON state.page_id=@page
                        WHERE run.owner_user_id=@owner AND run.agent_id=@agent
                          AND run.kind='consolidate'
                        ORDER BY run.created_at DESC LIMIT 1;
                        """, diagnosticsConnection);
                    diagnostics.Parameters.AddWithValue("owner", owner.Id);
                    diagnostics.Parameters.AddWithValue("agent", agent);
                    diagnostics.Parameters.AddWithValue("page", remove.Id);
                    await using var diagnosticsReader = await diagnostics.ExecuteReaderAsync();
                    Assert.True(await diagnosticsReader.ReadAsync());
                    Assert.Fail($"status={diagnosticsReader.GetString(0)} calls={diagnosticsReader.GetInt32(1)}/{diagnosticsReader.GetInt32(2)} chunks={diagnosticsReader.GetInt32(3)} attempts={diagnosticsReader.GetInt32(4)} error={(diagnosticsReader.IsDBNull(5) ? "null" : diagnosticsReader.GetString(5))} offset={(diagnosticsReader.IsDBNull(6) ? -1 : diagnosticsReader.GetInt32(6))} reviewed={(diagnosticsReader.IsDBNull(7) ? -1 : diagnosticsReader.GetInt64(7))} observedChunkCalls={chunkCalls}");
                }
                Assert.True(chunkCalls >= 2);
                for (var unit = 0; unit < 5; unit++)
                    if (!(await coordinator.ProcessOneAsync()).Claimed) break;

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT max(chunk_count), bool_or(consolidation_complete),
                           max(skipped_count)
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent
                      AND kind='consolidate';
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetInt32(0) >= 2);
                Assert.True(reader.GetBoolean(1));
                Assert.Equal(0, reader.GetInt32(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
