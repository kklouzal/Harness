using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Regressions from the 2026-10-10 live Dream failures: a stopped TensorFold
// endpoint was reported as context_unavailable, the failing validation rule was
// never logged, and byte-limited admission ignored the instruction bytes that
// the pre-generation guard counts.
public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private static async Task<(string Status, int ProviderCalls, int Attempts, string? LastError)>
        DreamRunStateAsync(string connectionString, Guid ownerId, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT status, provider_calls, attempts, last_error
            FROM memory_maintenance_runs
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND kind='dream';
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var state = (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
        Assert.False(await reader.ReadAsync());
        return state;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> entries = new();
        internal IReadOnlyList<(LogLevel Level, string Message)> Entries => entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => entries.Enqueue((logLevel, formatter(state, exception)));
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryMaintenanceFailurePostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task UnreachableTensorFoldDreamIsTransportFailureWithAnOwnedDiagnostic()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-unreachable-{Guid.NewGuid():N}", "Maintenance Unreachable"));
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
                    MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromHours(1));
                var logger = new RecordingLogger<MemoryMaintenanceCoordinator>();
                var coordinator = Coordinator(owner.Id, _ => throw new HttpRequestException(
                    HttpRequestError.ConnectionError, "Connection refused (provider.invalid:8888)"),
                    logger: logger, providerType: ProviderTypes.TensorFold);

                Assert.True((await coordinator.ProcessOneAsync()).Claimed);

                var (status, providerCalls, attempts, lastError) = await DreamRunStateAsync(
                    connectionString, owner.Id, conversation.Id);
                Assert.Equal("pending", status);
                Assert.Equal(0, providerCalls);
                Assert.Equal(1, attempts);
                Assert.Equal("provider_transport", lastError);
                var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
                Assert.Contains("failed with category provider_transport: ProviderContextDiagnosticException: "
                    + "TensorFold context metadata or exact prompt counting was unavailable. <- HttpRequestException(ConnectionError)",
                    warning.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("provider.invalid", warning.Message, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DreamValidationFailureLogsTheFailedRuleWithoutModelText()
        {
            const string modelText = "MODEL-AUTHORED-PRIVATE-TEXT";
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-validation-log-{Guid.NewGuid():N}", "Maintenance Validation Log"));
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
                    MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromHours(1));
                var logger = new RecordingLogger<MemoryMaintenanceCoordinator>();
                var coordinator = Coordinator(owner.Id, request => Task.FromResult(
                    request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal)
                        ? Completion(new
                        {
                            edits = new[]
                            {
                                new
                                {
                                    action = "remember",
                                    content = modelText,
                                    evidenceMessageIds = new[] { "m9" }
                                }
                            }
                        })
                        : Admission(request)), logger: logger);

                Assert.True((await coordinator.ProcessOneAsync()).Claimed);

                var (_, providerCalls, attempts, lastError) = await DreamRunStateAsync(
                    connectionString, owner.Id, conversation.Id);
                Assert.Equal(2, providerCalls);
                Assert.Equal(1, attempts);
                Assert.Equal("dream_unprocessable", lastError);
                var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
                Assert.Contains($"recorded message {message.Id} as unprocessable at stage 1: ProviderProtocolException: "
                    + "edits[0].evidenceMessageIds[0] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1.",
                    warning.Message, StringComparison.Ordinal);
                Assert.All(logger.Entries, entry =>
                    Assert.DoesNotContain(modelText, entry.Message, StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ByteLimitedDreamSegmentCountsInstructionsBeforeGeneration()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-byte-segment-{Guid.NewGuid():N}", "Maintenance Byte Segment"));
            try
            {
                using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages",
                    new { content = "placeholder" });
                var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
                // Under 1 MiB stored, but escape-heavy: its serialized Dream source is
                // larger than the transport bound, so Core must segment by characters.
                // Token counting is not limiting here; only the byte bound is.
                var content = string.Concat(Enumerable.Repeat("<note>durable</note>\n", 45_000));
                Assert.True(Encoding.UTF8.GetByteCount(content) < HarnessProviderLimits.MaxAggregateContextContentBytes);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var update = new NpgsqlCommand(
                        "UPDATE messages SET content=@content WHERE id=@message;", connection);
                    update.Parameters.AddWithValue("content", content);
                    update.Parameters.AddWithValue("message", message.Id);
                    Assert.Equal(1, await update.ExecuteNonQueryAsync());
                }
                await AgeMessageAsync(connectionString, message.Id,
                    MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromHours(1));
                var requestContentBytes = new List<int>();
                string? suppliedSegment = null;
                var coordinator = Coordinator(owner.Id, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Admission(request);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                    var messages = body.RootElement.GetProperty("messages");
                    requestContentBytes.Add(messages.EnumerateArray().Sum(item =>
                        Encoding.UTF8.GetByteCount(item.GetProperty("content").GetString()!)));
                    using var source = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
                    suppliedSegment = source.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                    return Completion(new { edits = Array.Empty<object>() });
                });

                Assert.True((await coordinator.ProcessOneAsync()).Claimed);

                var bytes = Assert.Single(requestContentBytes);
                // Both stages admit with the longer stage task, so this memory-review request falls short of the bound by
                // exactly the difference between the two tasks.
                var shortfall = Encoding.UTF8.GetByteCount(MemoryMaintenanceCoordinator.DreamTask(MemoryMaintenanceCoordinator.DreamPageSizingStage))
                    - Encoding.UTF8.GetByteCount(MemoryMaintenanceCoordinator.DreamMemoryTask);
                Assert.InRange(bytes, HarnessProviderLimits.MaxAggregateContextContentBytes - shortfall - 64,
                    HarnessProviderLimits.MaxAggregateContextContentBytes - shortfall);
                Assert.NotNull(suppliedSegment);
                Assert.True(suppliedSegment.Length < content.Length);
                Assert.StartsWith(suppliedSegment, content, StringComparison.Ordinal);
                var (_, providerCalls, attempts, lastError) = await DreamRunStateAsync(
                    connectionString, owner.Id, conversation.Id);
                Assert.Equal(1, providerCalls);
                Assert.Equal(0, attempts);
                Assert.Null(lastError);
                await using var verify = new NpgsqlConnection(connectionString);
                await verify.OpenAsync();
                await using var page = new NpgsqlCommand("""
                    SELECT stage_item_cursor, stage_character_offset FROM memory_dream_pages
                    WHERE owner_user_id=@owner AND conversation_id=@conversation;
                    """, verify);
                page.Parameters.AddWithValue("owner", owner.Id);
                page.Parameters.AddWithValue("conversation", conversation.Id);
                await using var reader = await page.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0, reader.GetInt32(0));
                Assert.Equal(suppliedSegment.Length, reader.GetInt32(1));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
