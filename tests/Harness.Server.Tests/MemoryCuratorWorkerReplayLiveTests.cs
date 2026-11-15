using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in diagnostic: replays a private fixture (Wiki pages, matched memories and queued requests) through the real
// curator worker, its routing and validators on the test database, against a real TensorFold provider. Inputs and
// the captured provider exchange stay in the caller's private directory.
public sealed partial class MemoryWikiStorePostgreSqlTests
{
    public sealed class CuratorWorkerReplay(ITestOutputHelper output)
    {
        [Fact]
        public async Task PrintRoutingQueries()
        {
            var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_INPUT");
            if (string.IsNullOrWhiteSpace(inputPath) || Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_QUERIES") != "1")
                Assert.Skip("Set HARNESS_TEST_CURATOR_REPLAY_INPUT and HARNESS_TEST_CURATOR_REPLAY_QUERIES=1.");
            using var input = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, TestContext.Current.CancellationToken));
            var requests = Requests(input.RootElement, Guid.Empty, Guid.Empty);
            var queries = new
            {
                page = MemoryCuratorWorker.BuildPageQuery(requests),
                perRequest = requests.Select(request => MemoryCuratorWorker.BuildPageQuery([request])).ToArray(),
                reconciliation = MemoryCuratorWorker.BuildReconciliationQuery(requests)
            };
            await File.WriteAllTextAsync(inputPath + ".queries.json", JsonSerializer.Serialize(queries), TestContext.Current.CancellationToken);
            output.WriteLine("Wrote {0}.queries.json", inputPath);
        }

        [PostgreSqlFact]
        public async Task ReplayThroughTheRealWorker()
        {
            var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_INPUT");
            var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_OUTPUT");
            var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
            var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
            if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath)
                || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
                Assert.Skip("Set HARNESS_TEST_CURATOR_REPLAY_INPUT/OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
            var token = TestContext.Current.CancellationToken;
            var directory = Path.Combine(outputPath, DateTime.UtcNow.ToString("yyyyMMddTHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(directory);
            using var input = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, token));
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"curator-replay-{Guid.NewGuid():N}", "Curator Replay"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent, "replay-agent");
                var wiki = new MemoryWikiStore(connectionString);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync(token);
                    foreach (var page in input.RootElement.GetProperty("pages").EnumerateArray())
                    {
                        var stored = await wiki.UpsertAsync(owner.Id, agent, page.GetProperty("path").GetString()!,
                            page.GetProperty("title").GetString()!, page.GetProperty("markdown").GetString()!);
                        await using var stamp = new NpgsqlCommand(
                            "UPDATE agent_memory_wiki_pages SET created_at=@at, updated_at=@at WHERE id=@id;", connection);
                        stamp.Parameters.AddWithValue("at", page.GetProperty("updatedAt").GetDateTime());
                        stamp.Parameters.AddWithValue("id", stored.Id);
                        await stamp.ExecuteNonQueryAsync(token);
                    }
                    if (input.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0)
                    {
                        var conversation = Guid.NewGuid();
                        await using (var create = new NpgsqlCommand("""
                            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, 'replay');
                            """, connection))
                        {
                            create.Parameters.AddWithValue("id", conversation);
                            create.Parameters.AddWithValue("owner", owner.Id);
                            create.Parameters.AddWithValue("agent", agent);
                            await create.ExecuteNonQueryAsync(token);
                        }
                        foreach (var message in messages.EnumerateArray())
                        {
                            await using var insert = new NpgsqlCommand("""
                                INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                                VALUES (gen_random_uuid(), @owner, @conversation, @role, @content, @at);
                                """, connection);
                            insert.Parameters.AddWithValue("owner", owner.Id);
                            insert.Parameters.AddWithValue("conversation", conversation);
                            insert.Parameters.AddWithValue("role", message.GetProperty("role").GetString()!);
                            insert.Parameters.AddWithValue("content", message.GetProperty("content").GetString()!);
                            insert.Parameters.AddWithValue("at", message.GetProperty("createdAt").GetDateTime());
                            await insert.ExecuteNonQueryAsync(token);
                        }
                    }
                }
                var queue = new MemoryEditQueue(connectionString);
                foreach (var (request, fixture) in Requests(input.RootElement, owner.Id, agent)
                             .Zip(input.RootElement.GetProperty("requests").EnumerateArray()))
                {
                    var queued = await queue.EnqueueAsync(owner.Id, agent, request.Action, request.Content, token);
                    // A Dream candidate takes the Dream path (its semantic review included); its evidence ids are opaque.
                    if (!fixture.TryGetProperty("origin", out var origin) || origin.GetString() != "dream") continue;
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(token);
                    await using var dream = new NpgsqlCommand("""
                        UPDATE memory_write_candidates SET origin='dream', action='nominate', authority='direct', evidence_provenance='[]'::jsonb, effective_at=@at, evidence_message_ids=@evidence WHERE id=@id;
                        """, connection);
                    dream.Parameters.AddWithValue("at", fixture.GetProperty("effectiveAt").GetDateTime());
                    dream.Parameters.AddWithValue("evidence", fixture.GetProperty("evidenceMessageIds").EnumerateArray()
                        .Select(id => id.GetGuid()).ToArray());
                    dream.Parameters.AddWithValue("id", queued.Id);
                    await dream.ExecuteNonQueryAsync(token);
                }

                Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
                var provider = new ProviderConfig(Guid.NewGuid(), owner.Id, "Curator replay", ProviderTypes.TensorFold,
                    baseUrl!, model!, TimeSpan.FromMinutes(15), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
                using var handler = new CaptureHandler(directory);
                var factory = new HttpClientFactory(handler);
                var adapters = new ProviderAdapterCatalog([TensorFoldProviderAdapterTests.CreateAdapter(factory)]);
                var registry = new StaticProviderRegistryReader(provider);
                var maintenance = new MemoryMaintenanceCoordinator(
                    new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared), registry, adapters,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<MemoryMaintenanceCoordinator>.Instance);
                var logger = new CapturingLogger();
                var worker = new MemoryCuratorWorker(queue, wiki,
                    new MemoryStore(connectionString, registry, adapters), registry, adapters,
                    new DatabaseInitializationReadiness(), maintenance, logger);
                var attempts = int.TryParse(Environment.GetEnvironmentVariable("HARNESS_TEST_CURATOR_REPLAY_ATTEMPTS"), out var value)
                    ? Math.Clamp(value, 1, 5) : 1;
                for (var attempt = 0; attempt < attempts; attempt++)
                {
                    await worker.ProcessAvailableAsync(token);
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(token);
                    await using var release = new NpgsqlCommand(
                        "UPDATE memory_write_candidates SET available_at=clock_timestamp() WHERE owner_user_id=@owner AND status='pending';", connection);
                    release.Parameters.AddWithValue("owner", owner.Id);
                    await release.ExecuteNonQueryAsync(token);
                }
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync(token);
                    await using var read = new NpgsqlCommand("""
                        SELECT action, status, attempts, last_error, curation_outcome::text FROM memory_write_candidates
                        WHERE owner_user_id=@owner ORDER BY created_at;
                        """, connection);
                    read.Parameters.AddWithValue("owner", owner.Id);
                    await using var reader = await read.ExecuteReaderAsync(token);
                    var rows = new List<object>();
                    while (await reader.ReadAsync(token))
                        rows.Add(new
                        {
                            action = reader.GetString(0),
                            status = reader.GetString(1),
                            attempts = reader.GetInt32(2),
                            error = reader.IsDBNull(3) ? null : reader.GetString(3),
                            outcome = reader.IsDBNull(4) ? null : reader.GetString(4)
                        });
                    await File.WriteAllTextAsync(Path.Combine(directory, "result.json"),
                        JsonSerializer.Serialize(new { rows, logs = logger.Lines }), token);
                }
                output.WriteLine("Artifacts: {0}", directory);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        private static MemoryEditQueue.MemoryEditRequest[] Requests(JsonElement root, Guid owner, Guid agent) =>
            root.GetProperty("requests").EnumerateArray().Select(request => new MemoryEditQueue.MemoryEditRequest(
                Guid.NewGuid(), owner, agent,
                request.GetProperty("action").GetString() switch
                {
                    "remember" => MemoryEditAction.Remember,
                    "revise" => MemoryEditAction.Revise,
                    "forget" => MemoryEditAction.Forget,
                    _ => throw new InvalidDataException("Unknown replay edit action.")
                }, request.GetProperty("content").GetString()!, 0, DateTime.UtcNow, DateTime.UtcNow, Guid.Empty,
                MemoryEditOrigin.Explicit, DateTime.UtcNow, [])).ToArray();

        private sealed class CaptureHandler(string directory) : DelegatingHandler(new HttpClientHandler())
        {
            private int sequence;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var prefix = Path.Combine(directory, $"{Interlocked.Increment(ref sequence):D3}");
                if (request.Content is not null && request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                    await File.WriteAllBytesAsync(prefix + "-request.json", await request.Content.ReadAsByteArrayAsync(token), token);
                var response = await base.SendAsync(request, token);
                if (request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    await response.Content.LoadIntoBufferAsync(HarnessProviderLimits.MaxProviderResponseBytes, token);
                    await File.WriteAllBytesAsync(prefix + "-response.json", await response.Content.ReadAsByteArrayAsync(token), token);
                }
                return response;
            }
        }

        private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<MemoryCuratorWorker>
        {
            internal List<string> Lines { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (Lines) Lines.Add($"{logLevel}: {formatter(state, exception)}");
            }
        }
    }
}
