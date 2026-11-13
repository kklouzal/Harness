using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Exercise the real coordinator and durable lease/candidate paths. The shared
// partial fixture supplies the same provider transport used by existing Dream tests.
public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    // Evidence cites chunk-local handles; the one-message source is m1.
    private static string DreamRepairDecision(string firstEvidence, string secondEvidence) => JsonSerializer.Serialize(new
    {
        edits = new[]
        {
            new { action = "remember", content = "Dark mode is preferred.", evidenceMessageIds = new[] { firstEvidence } },
            new { action = "remember", content = "UTC is preferred.", evidenceMessageIds = new[] { secondEvidence } }
        }
    });

    private static async Task<(Guid Owner, Guid Conversation, Guid Message)> CreateDreamRepairSourceAsync()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"dream-repair-{Guid.NewGuid():N}", "Dream Repair"));
        try
        {
            using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var response = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                new { content = "I prefer dark mode and UTC." }, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            var message = (await response.Content.ReadFromJsonAsync<MessageResponse>(TestContext.Current.CancellationToken))!;
            await AgeMessageAsync(connectionString, message.Id, MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromHours(1));
            return (owner.Id, conversation.Id, message.Id);
        }
        catch
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            throw;
        }
    }

    private static async Task<(long Candidates, long Receipts, int? Cursor)> DreamRepairProgressAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM memory_write_candidates WHERE owner_user_id=@owner),
                (SELECT count(*) FROM memory_dream_receipts WHERE owner_user_id=@owner),
                (SELECT stage_item_cursor FROM memory_dream_pages WHERE owner_user_id=@owner LIMIT 1);
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return (reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt32(2));
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryDreamRepairCases
    {
        [PostgreSqlFact]
        public async Task DreamRepairCarriesTheWholeRejectedDecisionAndCommitsOnlyTheCorrectedBatch()
        {
            var source = await CreateDreamRepairSourceAsync();
            try
            {
                var rejected = DreamRepairDecision("m1", "m2");
                var corrected = DreamRepairDecision("m1", "m1");
                string? originalSource = null;
                var calls = 0;
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Admission(request);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    var messages = body.RootElement.GetProperty("messages");
                    calls++;
                    if (calls == 1)
                    {
                        Assert.Equal(3, messages.GetArrayLength());
                        originalSource = messages[1].GetProperty("content").GetString();
                        return Completion(JsonSerializer.Deserialize<JsonElement>(rejected));
                    }
                    Assert.Equal(2, calls);
                    // The correction keeps the shared prefix and the stage task, then appends the rejected reply and feedback.
                    Assert.Equal(5, messages.GetArrayLength());
                    Assert.Equal(originalSource, messages[1].GetProperty("content").GetString());
                    Assert.Equal(MemoryMaintenanceCoordinator.DreamStageOneTask, messages[2].GetProperty("content").GetString());
                    Assert.Equal("assistant", messages[3].GetProperty("role").GetString());
                    Assert.Equal(rejected, messages[3].GetProperty("content").GetString());
                    using var feedback = JsonDocument.Parse(messages[4].GetProperty("content").GetString()!);
                    Assert.Equal("harness_dream_validation", feedback.RootElement.GetProperty("origin").GetString());
                    Assert.False(feedback.RootElement.GetProperty("applied").GetBoolean());
                    Assert.Equal("edits[1].evidenceMessageIds[0] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1.",
                        feedback.RootElement.GetProperty("error").GetString());
                    Assert.Equal((0L, 0L, 0), await DreamRepairProgressAsync(source.Owner));
                    Assert.Equal(2, (await DreamRunStateAsync(InstanceScope.ConnectionString!,
                        source.Owner, source.Conversation)).ProviderCalls);
                    return Completion(JsonSerializer.Deserialize<JsonElement>(corrected));
                });

                var result = await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                Assert.True(result.Claimed);
                Assert.True(result.GeneratedCandidates);
                Assert.Equal(2, calls);
                Assert.Equal(("pending", 2, 0, null), await DreamRunStateAsync(
                    InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                Assert.Equal((2L, 1L, 0), await DreamRepairProgressAsync(source.Owner));
                await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var candidates = new NpgsqlCommand("""
                    SELECT content,evidence_message_ids FROM memory_write_candidates
                    WHERE owner_user_id=@owner ORDER BY content;
                    """, connection);
                candidates.Parameters.AddWithValue("owner", source.Owner);
                var contents = new List<string>();
                await using var reader = await candidates.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                while (await reader.ReadAsync(TestContext.Current.CancellationToken))
                {
                    contents.Add(reader.GetString(0));
                    Assert.Equal([source.Message], reader.GetFieldValue<Guid[]>(1));
                }
                Assert.Equal(["Dark mode is preferred.", "UTC is preferred."], contents);
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        // A one-message chunk that stays invalid after its correction cannot narrow further:
        // it is recorded unprocessable and the page moves on, extending the failure streak.
        // The streak's last attempt fails the run instead, so a systematically broken
        // provider cannot skip through a transcript.
        [PostgreSqlTheory]
        [InlineData(0, "pending", 1)]
        [InlineData(4, "failed", 5)]
        public async Task DreamRepairSecondInvalidDecisionRecordsTheMessageUnprocessableUntilTheStreakEnds(
            int priorFailures, string expectedStatus, int expectedFailures)
        {
            var source = await CreateDreamRepairSourceAsync();
            try
            {
                var store = new MemoryMaintenanceStore(InstanceScope.ConnectionString!, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
                await using (var connection = new NpgsqlConnection(InstanceScope.ConnectionString!))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var seed = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs SET attempts=@attempts
                        WHERE owner_user_id=@owner AND kind='dream';
                        """, connection);
                    seed.Parameters.AddWithValue("attempts", priorFailures);
                    seed.Parameters.AddWithValue("owner", source.Owner);
                    Assert.Equal(1, await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                var rejected = DreamRepairDecision("m1", "m2");
                var calls = 0;
                var coordinator = Coordinator(source.Owner, request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Task.FromResult(Admission(request));
                    calls++;
                    return Task.FromResult(Completion(JsonSerializer.Deserialize<JsonElement>(rejected)));
                });

                var result = await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                Assert.True(result.Claimed);
                Assert.False(result.GeneratedCandidates);
                Assert.Equal(2, calls);
                var skipped = expectedStatus == "pending";
                Assert.Equal((expectedStatus, 2, expectedFailures, skipped ? "dream_unprocessable" : "provider_protocol"),
                    await DreamRunStateAsync(InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                Assert.Equal((0L, skipped ? 1L : 0L, 0), await DreamRepairProgressAsync(source.Owner));
                await using var verify = new NpgsqlConnection(InstanceScope.ConnectionString!);
                await verify.OpenAsync(TestContext.Current.CancellationToken);
                await using var state = new NpgsqlCommand("""
                    SELECT (SELECT current_stage FROM memory_dream_pages WHERE owner_user_id=@owner),
                        (SELECT string_agg(outcome || ':' || stage, ',') FROM memory_dream_receipts WHERE owner_user_id=@owner),
                        (SELECT skipped_count FROM memory_maintenance_runs WHERE owner_user_id=@owner AND kind='dream');
                    """, verify);
                state.Parameters.AddWithValue("owner", source.Owner);
                await using var reader = await state.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal(skipped ? 2 : 1, reader.GetInt16(0));
                Assert.Equal(skipped ? "unprocessable:1" : null, reader.IsDBNull(1) ? null : reader.GetString(1));
                Assert.Equal(skipped ? 1 : 0, reader.GetInt32(2));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task DreamSourceCorrectionBeforeRepairPreventsASecondGenerationAndAnyStaleWrite()
        {
            var source = await CreateDreamRepairSourceAsync();
            try
            {
                var calls = 0;
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Admission(request);
                    Assert.Equal(1, ++calls);
                    await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var correction = new NpgsqlCommand(
                        "UPDATE messages SET content='Corrected facts supersede the frozen source.' WHERE id=@message;", connection);
                    correction.Parameters.AddWithValue("message", source.Message);
                    Assert.Equal(1, await correction.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                    return Completion(JsonSerializer.Deserialize<JsonElement>(DreamRepairDecision("m1", "m2")));
                });

                var result = await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                Assert.True(result.Claimed);
                Assert.False(result.GeneratedCandidates);
                Assert.Equal(1, calls);
                Assert.Equal(("pending", 1, 0, null), await DreamRunStateAsync(
                    InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                var progress = await DreamRepairProgressAsync(source.Owner);
                Assert.Equal(0L, progress.Candidates);
                Assert.Equal(0L, progress.Receipts);
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        // The correction is measured with its full history before another generation; one
        // that cannot fit sends nothing and the original invalid decision narrows the
        // chunk, here a single message recorded unprocessable.
        public async Task DreamCorrectionThatCannotFitSendsNoGenerationAndFallsBackToNarrowing()
        {
            var source = await CreateDreamRepairSourceAsync();
            try
            {
                var calls = 0;
                var repairMeasurements = 0;
                var coordinator = Coordinator(source.Owner, request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        Assert.Equal(1, ++calls);
                        return Task.FromResult(Completion(JsonSerializer.Deserialize<JsonElement>(
                            DreamRepairDecision("m1", "m2"))));
                    }
                    if (calls == 1 && path.EndsWith("/tokenize", StringComparison.Ordinal))
                    {
                        repairMeasurements++;
                        return Task.FromResult(Json("{\"count\":60000,\"tokens\":[1]}"));
                    }
                    return Task.FromResult(Admission(request));
                });

                var result = await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                Assert.True(result.Claimed);
                Assert.False(result.GeneratedCandidates);
                Assert.Equal(1, calls);
                Assert.Equal(1, repairMeasurements);
                Assert.Equal(("pending", 1, 1, "dream_unprocessable"), await DreamRunStateAsync(
                    InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                Assert.Equal((0L, 1L, (int?)0), await DreamRepairProgressAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task DreamRepairCancellationReleasesOwnershipWithoutAnotherGenerationOrFailureAttempt()
        {
            var source = await CreateDreamRepairSourceAsync();
            try
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var calls = 0;
                var cancelledDuringRepair = false;
                var coordinator = Coordinator(source.Owner, request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        Assert.Equal(1, ++calls);
                        return Task.FromResult(Completion(JsonSerializer.Deserialize<JsonElement>(
                            DreamRepairDecision("m1", "m2"))));
                    }
                    if (calls == 1 && path.EndsWith("/tokenize", StringComparison.Ordinal))
                    {
                        cancelledDuringRepair = true;
                        cancellation.Cancel();
                    }
                    return Task.FromResult(Admission(request));
                });

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.ProcessOneAsync(cancellation.Token));

                Assert.True(cancelledDuringRepair);
                Assert.Equal(1, calls);
                Assert.Equal(("pending", 1, 0, null), await DreamRunStateAsync(
                    InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                Assert.Equal((0L, 0L, (int?)0), await DreamRepairProgressAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }
    }
}
