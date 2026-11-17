using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Poison-chunk narrowing, unprocessable messages, the daily stage cadence and the
// consolidation reopen/keep-unchanged contracts, through the real coordinator and store.
public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private const string PoisonContent = "POISON: this message never draws a valid decision.";

    private static async Task<(Guid Owner, Guid Agent, Guid Conversation, Guid[] Messages)>
        CreateAgedDreamConversationAsync(params string[] contents)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"dream-resilience-{Guid.NewGuid():N}", "Dream Resilience"));
        try
        {
            using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var ids = new List<Guid>();
            foreach (var content in contents)
            {
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/messages", new { content },
                    TestContext.Current.CancellationToken);
                response.EnsureSuccessStatusCode();
                ids.Add((await response.Content.ReadFromJsonAsync<MessageResponse>(
                    TestContext.Current.CancellationToken))!.Id);
            }
            // Distinct ages keep transcript order.
            for (var index = 0; index < ids.Count; index++)
                await AgeMessageAsync(connectionString, ids[index],
                    MemoryMaintenanceStore.DreamIdlePeriod + TimeSpan.FromMinutes(ids.Count - index));
            return (owner.Id, conversation.AgentId, conversation.Id, ids.ToArray());
        }
        catch
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            throw;
        }
    }

    private static async Task<(string[] Contents, bool Correction)> DreamRequestAsync(HttpRequestMessage request)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
        var messages = body.RootElement.GetProperty("messages");
        using var source = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
        return (source.RootElement.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("content").GetString()!).ToArray(),
            messages.GetArrayLength() > 3);
    }

    private static async Task<(int Stage, int Cursor, int? ChunkTokens)> DreamPageStateAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT current_stage, stage_item_cursor, stage_chunk_tokens
            FROM memory_dream_pages WHERE owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        var state = (reader.GetInt16(0), reader.GetInt32(1), reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return state;
    }

    // Whether the conversation's Dream run has not settled yet.
    private static async Task<bool> DreamRunActiveAsync(Guid owner) =>
        await DreamRunStatusAsync(owner) is not ("succeeded" or "failed");

    private static async Task<IReadOnlyList<(Guid Message, string Outcome)>> StageReceiptsAsync(
        Guid owner, int stage, IReadOnlyList<Guid> order)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT source_message_id, outcome FROM memory_dream_receipts
            WHERE owner_user_id=@owner AND stage=@stage;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("stage", (short)stage);
        var receipts = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            receipts.Add((reader.GetGuid(0), reader.GetString(1)));
        return receipts.OrderBy(receipt => order.ToList().IndexOf(receipt.Item1)).ToArray();
    }

    private static async Task<long> ReceiptCountAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM memory_dream_receipts WHERE owner_user_id=@owner;", connection);
        command.Parameters.AddWithValue("owner", owner);
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private static async Task<string?> DreamRunStatusAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT status FROM memory_maintenance_runs
            WHERE owner_user_id=@owner AND kind='dream' ORDER BY created_at DESC LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) as string;
    }

    private static async Task<(int Skipped, int Processed, int Attempts)> DreamRunCountersAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT skipped_count, processed_count, attempts FROM memory_maintenance_runs
            WHERE owner_user_id=@owner AND kind='dream' ORDER BY created_at DESC LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static async Task<IReadOnlyList<(string Content, Guid[] Evidence)>> DreamCandidatesAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT content, evidence_message_ids FROM memory_write_candidates
            WHERE owner_user_id=@owner AND origin='dream';
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        var candidates = new List<(string, Guid[])>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            candidates.Add((reader.GetString(0), reader.GetFieldValue<Guid[]>(1)));
        return candidates;
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryDreamResiliencePostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task InvalidChunkDecisionsNarrowToTheFailingMessageWhichIsRecordedUnprocessable()
        {
            var source = await CreateAgedDreamConversationAsync(
                "First durable fact.", PoisonContent, "Third durable fact.", "Fourth durable fact.");
            try
            {
                var firstCallSizes = new List<int>();
                var calls = 0;
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return await SizedAdmission(request);
                    calls++;
                    var (supplied, correction) = await DreamRequestAsync(request);
                    if (!correction) firstCallSizes.Add(supplied.Length);
                    return supplied.Contains(PoisonContent)
                        ? Completion(new { memories = new[] { new { content = "Unsupported.", evidenceMessageIds = new[] { "m99" } } } })
                        : Completion(new { memories = new[] { new { content = $"Durable: {supplied[0]}", evidenceMessageIds = new[] { "m1" } } } });
                });

                Assert.True((await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken)).Claimed);
                Assert.Equal([4], firstCallSizes);
                Assert.Equal(("pending", 2, 0, "dream_chunk_narrowed"), await DreamRunStateAsync(
                    InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                var narrowed = await DreamPageStateAsync(source.Owner);
                // Half the rejected chunk's measured source (19 + 50 + 19 + 20 characters, one token each).
                Assert.Equal((1, 0, 54), (narrowed.Stage, narrowed.Cursor, narrowed.ChunkTokens));
                Assert.Equal(0L, await ReceiptCountAsync(source.Owner));

                // Until the run settles (without skill learning a page takes the memory review only).
                for (var unit = 0; unit < 30 && await DreamRunActiveAsync(source.Owner); unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                // The first message fits the budget alone; the poison is next, alone, and is retired unprocessable
                // (no larger than DreamSizing.MinSegmentTokens). That clears the range, so the rest is read together.
                Assert.Equal([4, 1, 1, 2], firstCallSizes);
                Assert.Equal(6, calls);
                var completed = await DreamPageStateAsync(source.Owner);
                Assert.Equal((1, 0, (int?)null), (completed.Stage, completed.Cursor, completed.ChunkTokens));
                Assert.Equal(
                    [(source.Messages[0], "processed"), (source.Messages[1], "unprocessable"),
                     (source.Messages[2], "processed"), (source.Messages[3], "processed")],
                    await StageReceiptsAsync(source.Owner, 1, source.Messages));
                var (skipped, processed, attempts) = await DreamRunCountersAsync(source.Owner);
                Assert.Equal((1, 3, 0), (skipped, processed, attempts));
                var candidates = await DreamCandidatesAsync(source.Owner);
                Assert.Equal(["Durable: First durable fact.", "Durable: Third durable fact."],
                    candidates.Select(candidate => candidate.Content).Order(StringComparer.Ordinal));
                Assert.DoesNotContain(candidates, candidate => candidate.Evidence.Contains(source.Messages[1]));
                var status = await new MemoryMaintenanceStore(InstanceScope.ConnectionString!, MaintenanceTestClock.Shared)
                    .GetStatusAsync(source.Owner, source.Agent, TestContext.Current.CancellationToken);
                Assert.Equal(1L, status.UnprocessableDreamMessages);
                // A skill-review skip leaves the message memory-reviewed: it is not counted as unreviewed.
                await using (var connection = new NpgsqlConnection(InstanceScope.ConnectionString!))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var skillSkip = new NpgsqlCommand("""
                        INSERT INTO memory_dream_receipts(source_message_id,owner_user_id,agent_id,maintenance_run_id,outcome,content_hash,stage,page_id)
                        SELECT source_message_id,owner_user_id,agent_id,maintenance_run_id,'unprocessable',content_hash,2,page_id
                        FROM memory_dream_receipts WHERE source_message_id=@message AND stage=1
                        """, connection);
                    skillSkip.Parameters.AddWithValue("message", source.Messages[0]);
                    Assert.Equal(1, await skillSkip.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                Assert.Equal(1L, (await new MemoryMaintenanceStore(InstanceScope.ConnectionString!, MaintenanceTestClock.Shared)
                    .GetStatusAsync(source.Owner, source.Agent, TestContext.Current.CancellationToken)).UnprocessableDreamMessages);
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        // Production 2026-11-16: halving a rejected range by message count re-sent the same two attachment-heavy messages
        // as 177-187k-token prompts five times. Narrowing by measured size reads the messages before the dominant one on
        // their own, then the dominant message in segments of half the rejected size, never whole again.
        [PostgreSqlFact]
        public async Task ARejectedRangeDominatedByOneMessageReadsItInSegmentsOfHalfTheMeasuredSize()
        {
            var large = string.Concat(Enumerable.Range(0, 900).Select(index => $"Fact {index % 10:D4}."));
            var source = await CreateAgedDreamConversationAsync(new string('a', 100), large, new string('c', 100));
            try
            {
                Assert.Equal(9_000, large.Length);
                var sizes = new List<int>();
                var calls = 0;
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return await SizedAdmission(request);
                    calls++;
                    var (supplied, correction) = await DreamRequestAsync(request);
                    var size = supplied.Sum(content => content.Length);
                    if (!correction) sizes.Add(size);
                    // The model fails on any source over 4,000 tokens (one per character here).
                    return size > 4_000
                        ? Completion(new { memories = new[] { new { content = "Unsupported.", evidenceMessageIds = new[] { "m99" } } } })
                        : Completion(new { memories = new[] { new { content = $"Read {size} characters.", evidenceMessageIds = new[] { "m1" } } } });
                });
                for (var unit = 0; unit < 30 && await DreamRunActiveAsync(source.Owner); unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                // 9,200 rejected -> budget 4,600: the first message alone, then a 4,600-character segment, rejected ->
                // budget 2,300 for the rest of the large message, whose last 2,100 characters share a chunk with the
                // last message. The large message is never sent whole again.
                Assert.Equal([9_200, 100, 4_600, 2_300, 2_300, 2_300, 2_200], sizes);
                Assert.Equal(9, calls);
                // Every attempt is recorded (DreamSelfTuning): its limit, measured size, outcome and generations.
                Assert.Equal(
                    [(DreamSelfTuning.ProviderLimit, 9_200, DreamSelfTuning.Narrowed, DreamSelfTuning.InvalidDecision, 2),
                     (DreamSelfTuning.NarrowedLimit, 100, DreamSelfTuning.Accepted, null, 1),
                     (DreamSelfTuning.NarrowedLimit, 4_600, DreamSelfTuning.Narrowed, DreamSelfTuning.InvalidDecision, 2),
                     (DreamSelfTuning.NarrowedLimit, 2_300, DreamSelfTuning.Accepted, null, 1),
                     (DreamSelfTuning.NarrowedLimit, 2_300, DreamSelfTuning.Accepted, null, 1),
                     (DreamSelfTuning.NarrowedLimit, 2_300, DreamSelfTuning.Accepted, null, 1),
                     (DreamSelfTuning.NarrowedLimit, 2_200, DreamSelfTuning.Accepted, (string?)null, 1)],
                    await DreamAttemptsAsync(source.Owner));
                Assert.Equal(source.Messages.Select(id => (id, "processed")), await StageReceiptsAsync(source.Owner, 1, source.Messages));
                Assert.Equal((0, 3, 0), await DreamRunCountersAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task ConsecutiveUnprocessableMessagesEndTheRunAtTheAttemptLimit()
        {
            var source = await CreateAgedDreamConversationAsync(
                Enumerable.Range(1, 6).Select(index => $"Message {index}.").ToArray());
            try
            {
                var calls = 0;
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return await SizedAdmission(request);
                    calls++;
                    return Completion(new
                    {
                        memories = new[] { new { content = "Unsupported.", evidenceMessageIds = new[] { "m99" } } }
                    });
                });

                for (var unit = 0; unit < 30 && await DreamRunStatusAsync(source.Owner) != "failed"; unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                // Each rejected chunk halves by measured size (10 tokens a message): 6 -> 3 -> 1 unprocessable, then
                // from the restarted budget 5 -> 2 -> 1, 4 -> 2 -> 1, 3 -> 1, and 2 -> 1, whose fifth consecutive failure
                // fails the run instead of skipping again, leaving it unreviewed. Each chunk takes its correction too.
                Assert.Equal(2 * 13, calls);
                Assert.Equal(("failed", 26, MemoryMaintenanceStore.MaxAttempts, "provider_protocol"),
                    await DreamRunStateAsync(InstanceScope.ConnectionString!, source.Owner, source.Conversation));
                var page = await DreamPageStateAsync(source.Owner);
                Assert.Equal((1, 4, 10), (page.Stage, page.Cursor, page.ChunkTokens));
                Assert.Equal(
                    source.Messages.Take(4).Select(id => (id, "unprocessable")),
                    await StageReceiptsAsync(source.Owner, 1, source.Messages));
                Assert.Equal(4, (await DreamRunCountersAsync(source.Owner)).Skipped);
                Assert.Empty(await DreamCandidatesAsync(source.Owner));

                var store = new MemoryMaintenanceStore(InstanceScope.ConnectionString!, MaintenanceTestClock.Shared);
                Assert.Equal(4L, (await store.GetStatusAsync(source.Owner, source.Agent,
                    TestContext.Current.CancellationToken)).UnprocessableDreamMessages);
                await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
                Assert.Equal(1L, await DreamRunCountAsync(InstanceScope.ConnectionString!, source.Conversation));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task APageTakesItsThreeStagesInOneRunAndLeavesNothingDueForTheNextDailyRun()
        {
            var source = await CreateAgedDreamConversationAsync("A durable preference for UTC.");
            var connectionString = InstanceScope.ConnectionString!;
            try
            {
                var coordinator = Coordinator(source.Owner, request => Task.FromResult(
                    request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal)
                        ? Completion(new { memories = new[] { new { content = "UTC is preferred.", evidenceMessageIds = new[] { "m1" } } } })
                        : Admission(request)));
                for (var unit = 0; unit < 10 && await DreamRunStatusAsync(source.Owner) != "succeeded"; unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);
                Assert.Equal("succeeded", await DreamRunStatusAsync(source.Owner));

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using (var cadence = new NpgsqlCommand("""
                    SELECT page.current_stage, page.completed_at IS NOT NULL,
                           page.available_at = run.cutoff_at AND run.cutoff_at = @day_start
                    FROM memory_dream_pages page
                    JOIN memory_maintenance_runs run
                      ON run.conversation_id=page.conversation_id AND run.kind='dream'
                    WHERE page.owner_user_id=@owner;
                    """, connection))
                {
                    cadence.Parameters.AddWithValue("owner", source.Owner);
                    cadence.Parameters.AddWithValue("day_start", MaintenanceTestClock.Shared.DayStart);
                    await using var reader = await cadence.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                    Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                    // The run's cutoff is its local day's start; the memory review ran in it and the page is closed,
                    // its available_at still that cutoff (a completed stage does not move it to the next night).
                    Assert.Equal(1, reader.GetInt16(0));
                    Assert.True(reader.GetBoolean(1));
                    Assert.True(reader.GetBoolean(2));
                    Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
                }
                Assert.Equal([(source.Messages[0], "processed")], await StageReceiptsAsync(source.Owner, 1, source.Messages));

                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
                Assert.Equal(1L, await DreamRunCountAsync(connectionString, source.Conversation));

                // One day later the assessment gate reopens, but no page or message is left due: no run.
                await using (var day = new NpgsqlCommand("""
                    UPDATE memory_maintenance_runs
                    SET cutoff_at=cutoff_at - interval '24 hours 1 minute',
                        created_at=created_at - interval '24 hours 1 minute',
                        completed_at=completed_at - interval '24 hours 1 minute'
                    WHERE owner_user_id=@owner AND kind='dream';
                    """, connection))
                {
                    day.Parameters.AddWithValue("owner", source.Owner);
                    Assert.Equal(1, await day.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
                Assert.Equal(1L, await DreamRunCountAsync(connectionString, source.Conversation));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task IncompleteConsolidationWindowDoesNotReopenForARevisionBeyondItsFrozenTarget()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-reopen-{Guid.NewGuid():N}", "Maintenance Reopen"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var page = await new MemoryWikiStore(connectionString).UpsertAsync(
                    owner.Id, agent, "facts/identity", "Identity", "Revised by Dreaming after the window froze.");
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                // A window that just closed on its call budget before finishing its frozen target.
                await using (var closed = new NpgsqlCommand("""
                    INSERT INTO agent_memory_wiki_state (owner_user_id, agent_id)
                    VALUES (@owner, @agent) ON CONFLICT DO NOTHING;
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, kind, status, cutoff_at, completed_at,
                        target_revision, target_page_count, provider_call_limit, provider_calls,
                        consolidation_complete)
                    VALUES (gen_random_uuid(), @owner, @agent, 'consolidate', 'succeeded',
                        clock_timestamp(), clock_timestamp(), @target, 1, 6, 6, FALSE);
                    """, connection))
                {
                    closed.Parameters.AddWithValue("owner", owner.Id);
                    closed.Parameters.AddWithValue("agent", agent);
                    closed.Parameters.AddWithValue("target", page.Revision - 1);
                    await closed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                async Task<long> PendingConsolidationsAsync()
                {
                    await using var count = new NpgsqlCommand("""
                        SELECT count(*) FROM memory_maintenance_runs
                        WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate'
                          AND status IN ('pending','processing');
                        """, connection);
                    count.Parameters.AddWithValue("owner", owner.Id);
                    count.Parameters.AddWithValue("agent", agent);
                    return (long)(await count.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
                }

                // The newer revision cannot be indexed inside the frozen target; counting it
                // reopened a window every few minutes. It waits for the daily window.
                for (var scan = 0; scan < 3; scan++)
                {
                    await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
                    Assert.Equal(0L, await PendingConsolidationsAsync());
                }

                // A stale vector inside the frozen target still reopens the window at once.
                await using (var inScope = new NpgsqlCommand("""
                    UPDATE memory_maintenance_runs SET target_revision=@revision
                    WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate';
                    """, connection))
                {
                    inScope.Parameters.AddWithValue("owner", owner.Id);
                    inScope.Parameters.AddWithValue("agent", agent);
                    inScope.Parameters.AddWithValue("revision", page.Revision);
                    Assert.Equal(1, await inScope.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                await store.EnsureDueRunsAsync(TestContext.Current.CancellationToken);
                Assert.Equal(1L, await PendingConsolidationsAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task InvalidCorrectedConsolidationPlanKeepsTheTargetAndTheWindowProceeds()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-keep-{Guid.NewGuid():N}", "Maintenance Keep"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "preferences/editor", "Editor", "The user prefers Vim.");
                var other = await wiki.UpsertAsync(owner.Id, agent, "preferences/vim", "Vim", "The preferred editor is Vim.");
                var calls = 0;
                var coordinator = Coordinator(owner.Id, request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return Task.FromResult(Admission(request));
                    calls++;
                    return Task.FromResult(Completion(new
                    {
                        updates = Array.Empty<object>(),
                        groups = new[] { new { keepPageId = "p9", deletePageIds = new[] { "p1" } } }
                    }));
                });

                for (var unit = 0; unit < 20 && calls < 2; unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, calls);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var verify = new NpgsqlCommand("""
                    SELECT run.status, run.attempts, run.ambiguous_count, run.provider_calls,
                        (SELECT count(*) FROM memory_consolidation_page_state state
                         JOIN agent_memory_wiki_pages page ON page.id=state.page_id
                         WHERE page.agent_id=@agent AND state.last_reviewed_revision=page.revision)
                    FROM memory_maintenance_runs run
                    WHERE run.owner_user_id=@owner AND run.agent_id=@agent AND run.kind='consolidate'
                    ORDER BY run.created_at DESC LIMIT 1;
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using (var reader = await verify.ExecuteReaderAsync(TestContext.Current.CancellationToken))
                {
                    Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                    Assert.NotEqual("failed", reader.GetString(0));
                    Assert.Equal(0, reader.GetInt32(1));
                    Assert.Equal(1, reader.GetInt32(2));
                    Assert.Equal(2, reader.GetInt32(3));
                    Assert.True(reader.GetInt64(4) >= 1);
                }
                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, other.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task ConsolidationCorrectionThatCannotFitKeepsTheTargetWithoutAnotherGeneration()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-keep-fit-{Guid.NewGuid():N}", "Maintenance Keep Fit"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                var keep = await wiki.UpsertAsync(owner.Id, agent, "preferences/editor", "Editor", "The user prefers Vim.");
                var other = await wiki.UpsertAsync(owner.Id, agent, "preferences/vim", "Vim", "The preferred editor is Vim.");
                var calls = 0;
                var correctionMeasured = false;
                var coordinator = Coordinator(owner.Id, request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                    {
                        calls++;
                        return Task.FromResult(Completion(new
                        {
                            updates = Array.Empty<object>(),
                            groups = new[] { new { keepPageId = "p9", deletePageIds = new[] { "p1" } } }
                        }));
                    }
                    // The first measurement after the invalid plan is its correction history.
                    if (calls == 1 && !correctionMeasured && path.EndsWith("/tokenize", StringComparison.Ordinal))
                    {
                        correctionMeasured = true;
                        return Task.FromResult(Json("{\"count\":60000,\"tokens\":[1]}"));
                    }
                    return Task.FromResult(Admission(request));
                });

                for (var unit = 0; unit < 20 && !correctionMeasured; unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);
                Assert.True(correctionMeasured);
                Assert.Equal(1, calls);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var verify = new NpgsqlCommand("""
                    SELECT status, attempts, ambiguous_count, provider_calls
                    FROM memory_maintenance_runs
                    WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate'
                    ORDER BY created_at DESC LIMIT 1;
                    """, connection);
                verify.Parameters.AddWithValue("owner", owner.Id);
                verify.Parameters.AddWithValue("agent", agent);
                await using (var reader = await verify.ExecuteReaderAsync(TestContext.Current.CancellationToken))
                {
                    Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                    Assert.NotEqual("failed", reader.GetString(0));
                    Assert.Equal(0, reader.GetInt32(1));
                    Assert.Equal(1, reader.GetInt32(2));
                    Assert.Equal(1, reader.GetInt32(3));
                }
                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, keep.Id));
                Assert.NotNull(await wiki.GetByIdAsync(owner.Id, agent, other.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
