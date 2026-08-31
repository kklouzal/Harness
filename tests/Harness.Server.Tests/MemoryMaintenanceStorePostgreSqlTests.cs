using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryMaintenanceStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task CoordinatorDreamsThroughExactProviderContractAndPersistsEvidence()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                                evidenceMessageIds = new[] { message.Id.ToString("D") }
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
                Assert.Equal(MemoryMaintenanceCoordinator.MaxDreamCompletionTokens,
                    prompt.RootElement.GetProperty("max_tokens").GetInt32());
                Assert.False(prompt.RootElement.GetProperty("chat_template_kwargs")
                    .GetProperty("enable_thinking").GetBoolean());
                var responseFormat = prompt.RootElement.GetProperty("response_format");
                Assert.Equal("json_schema", responseFormat.GetProperty("type").GetString());
                Assert.Equal(MemoryCompletionSchemas.Dream.Name,
                    responseFormat.GetProperty("json_schema").GetProperty("name").GetString());
                var requestMessages = prompt.RootElement.GetProperty("messages");
                Assert.Equal(MemoryMaintenanceCoordinator.DreamSystemPrompt,
                    requestMessages[0].GetProperty("content").GetString());
                using var source = JsonDocument.Parse(
                    requestMessages[1].GetProperty("content").GetString()!);
                Assert.Equal(message.Id.ToString("D"), source.RootElement
                    .GetProperty("messages")[0].GetProperty("id").GetString());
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
    public async Task FailedDreamCompletionStillConsumesItsProviderCallBudget()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                SELECT status, provider_calls, attempts, last_error
                FROM memory_maintenance_runs
                WHERE owner_user_id = @owner AND agent_id = @agent AND kind = 'dream';
                """, connection);
            command.Parameters.AddWithValue("owner", owner.Id);
            command.Parameters.AddWithValue("agent", conversation.AgentId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("pending", reader.GetString(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
            Assert.Equal("provider_protocol", reader.GetString(3));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ProviderCallRegistrationIsLeaseGuardedAndTerminatesAtCycleBudget()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"maintenance-budget-{Guid.NewGuid():N}",
            "Maintenance Budget"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent);
            var store = new MemoryMaintenanceStore(connectionString);
            await store.EnsureDueRunsAsync();
            var run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                await store.ClaimAsync());
            for (var expected = 1;
                 expected <= MemoryMaintenanceStore.MaxProviderCallsPerCycle;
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
            Assert.Equal("failed", reader.GetString(0));
            Assert.Equal(MemoryMaintenanceStore.MaxProviderCallsPerCycle, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
            Assert.Equal("provider_protocol", reader.GetString(3));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CoordinatorConsolidationDeletesOnlyVersionMatchedSuppliedPage()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                        groups = new[]
                        {
                            new
                            {
                                keepPageId = keep.Id.ToString("D"),
                                deletePageIds = new[] { remove.Id.ToString("D") }
                            }
                        }
                    });
                }
                return Admission(request);
            });

            Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates); // empty dream cycle
            Assert.False((await coordinator.ProcessOneAsync()).GeneratedCandidates); // consolidation

            using (observedPrompt)
            {
                Assert.NotNull(observedPrompt);
                Assert.Equal(MemoryMaintenanceCoordinator.MaxConsolidationCompletionTokens,
                    observedPrompt.RootElement.GetProperty("max_tokens").GetInt32());
                Assert.False(observedPrompt.RootElement.GetProperty("chat_template_kwargs")
                    .GetProperty("enable_thinking").GetBoolean());
                Assert.Equal(MemoryCompletionSchemas.Consolidation.Name,
                    observedPrompt.RootElement.GetProperty("response_format")
                        .GetProperty("json_schema").GetProperty("name").GetString());
            }
            Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
            Assert.Null(await wiki.GetByIdAsync(owner.Id, agent, remove.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DreamChunkAtomicallyQueuesProvenanceAndReceiptsWithoutPrematureRecall()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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

            await using (var attachmentConnection = new NpgsqlConnection(connectionString))
            {
                await attachmentConnection.OpenAsync();
                await using var attachment = new NpgsqlCommand("""
                    INSERT INTO message_attachments (
                        id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                        original_file_name, kind, media_type, byte_length, sha256, content,
                        workspace_relative_path, attached_at)
                    VALUES (@id, @owner, @agent, @conversation, @message, 0,
                        'profile.txt', 'file', 'text/plain', @length, sha256(@content), @content,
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

            var store = new MemoryMaintenanceStore(connectionString);
            await store.EnsureDueRunsAsync();
            var run = await store.ClaimAsync();
            Assert.NotNull(run);
            Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, run.Kind);
            run = await store.RegisterProviderCallAsync(run);
            Assert.NotNull(run);
            Assert.Equal(1, run.ProviderCalls);
            var messages = await store.LoadDreamMessagesAsync(run, 10);
            Assert.Contains(messages, item => item.Id == sourceMessage.Id);
            var admitted = messages.Where(item => item.Id == sourceMessage.Id).ToArray();
            Assert.Contains("birthday is February 8th", Assert.Single(admitted).Content,
                StringComparison.OrdinalIgnoreCase);
            Assert.True(await store.RecordDreamChunkAsync(run, admitted,
            [
                new MemoryMaintenanceStore.DreamEdit(
                    MemoryEditAction.Remember,
                    "The user prefers Vim as their editor.",
                    [sourceMessage.Id])
            ]));

            var queue = new MemoryEditQueue(connectionString);
            Assert.Empty(await queue.SearchAsync(
                user.Id, conversation.AgentId, "Vim editor", 10));
            var queued = Assert.Single(await queue.ClaimBatchAsync(10));
            Assert.Equal(MemoryEditOrigin.Dream, queued.Origin);
            Assert.Equal(sourceMessage.Id, Assert.Single(queued.EvidenceMessageIds));
            Assert.Equal(sourceMessage.CreatedAt, queued.EffectiveAt);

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
            Assert.Equal(sourceMessage.CreatedAt, reader.GetDateTime(1));
            Assert.Equal([sourceMessage.Id], reader.GetFieldValue<Guid[]>(2));
            Assert.Equal("processed", reader.GetString(3));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
        }
    }

    [PostgreSqlFact]
    public async Task MaintenanceStatusEndpointIsOwnerScopedAndReportsDurableBacklog()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"maintenance-owner-{Guid.NewGuid():N}", "Maintenance Owner"));
        var other = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
    public async Task ConsolidationCursorCarriesAcrossBudgetedCyclesAndResetsAtEndOfWiki()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"maintenance-cursor-{Guid.NewGuid():N}", "Maintenance Cursor"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent);
            var previousId = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO memory_maintenance_runs (
                    id, owner_user_id, agent_id, kind, status, cutoff_at, cursor_path,
                    provider_calls, completed_at)
                VALUES (@id, @owner, @agent, 'consolidate', 'succeeded',
                    clock_timestamp() - interval '2 days', 'preferences/m', 6,
                    clock_timestamp() - interval '2 days');
                """, connection))
            {
                seed.Parameters.AddWithValue("id", previousId);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                Assert.Equal(1, await seed.ExecuteNonQueryAsync());
            }

            var store = new MemoryMaintenanceStore(connectionString);
            await store.EnsureDueRunsAsync();
            Guid currentId;
            DateTime cutoffAt;
            await using (var current = new NpgsqlCommand("""
                SELECT id, cutoff_at, cursor_path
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
                Assert.Equal("preferences/m", reader.GetString(2));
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
                currentId, owner.Id, agent, MemoryMaintenanceStore.MaintenanceKind.Consolidate,
                cutoffAt, "preferences/m", 0, 0, 0, 0, leaseId);
            Assert.True(await store.CompleteAsync(run));

            await using var verify = new NpgsqlCommand(
                "SELECT cursor_path FROM memory_maintenance_runs WHERE id = @id;", connection);
            verify.Parameters.AddWithValue("id", currentId);
            Assert.Equal(DBNull.Value, await verify.ExecuteScalarAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ClaimOrdersDreamBeforeItsOwnConsolidationWithoutStarvingOlderOtherWork()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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

            var store = new MemoryMaintenanceStore(connectionString);
            var first = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
            Assert.Equal(firstAgent, first.AgentId);
            Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Dream, first.Kind);
            Assert.True(await store.CompleteAsync(first));

            var second = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
            Assert.Equal(firstAgent, second.AgentId);
            Assert.Equal(MemoryMaintenanceStore.MaintenanceKind.Consolidate, second.Kind);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static MemoryMaintenanceCoordinator Coordinator(
        Guid ownerId,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> response)
    {
        var provider = new ProviderConfig(
            Guid.NewGuid(), ownerId, "Maintenance", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/"), "maintenance-model",
            TimeSpan.FromSeconds(30), true, 0);
        var factory = new TestHttpClientFactory(new TestHandler(response));
        var context = new OpenAiCompatibleContextService(factory);
        var adapters = new ProviderAdapterCatalog([
            new VllmProviderAdapter(
                context, new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory), new OpenAiEmbeddingTransport(factory))
        ]);
        return new MemoryMaintenanceCoordinator(
            new MemoryMaintenanceStore(PostgreSqlFactAttribute.ConnectionString!),
            new TestProviderRegistry(provider), adapters,
            NullLogger<MemoryMaintenanceCoordinator>.Instance);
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

    private sealed class TestProviderRegistry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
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
}
