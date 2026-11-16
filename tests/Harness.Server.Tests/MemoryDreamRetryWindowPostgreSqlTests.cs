using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private static async Task<(MemoryMaintenanceStore.MaintenanceRun Run, MemoryMaintenanceStore Store,
        MemoryMaintenanceStore.DreamPage Page)> CreateRetryWindowPageAsync(Guid conversation)
    {
        var (run, _, store) = await ClaimConversationDreamAsync(InstanceScope.ConnectionString!, conversation);
        var messages = (await store.LoadDreamMessageBatchAsync(run, MemoryMaintenanceCoordinator.MaxDreamPageMessages,
            cancellationToken: TestContext.Current.CancellationToken)).Messages;
        Assert.NotEmpty(messages);
        Assert.True(await store.CreateDreamPageAsync(run, messages, TestContext.Current.CancellationToken));
        return (run, store, Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run,
            TestContext.Current.CancellationToken)));
    }

    private static async Task SetRetryWindowStateAsync(Guid page, int limit, int stage, int until, int cursor)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE memory_dream_pages SET stage_chunk_tokens=@limit,stage_retry_stage=@stage,
                stage_retry_until_item=@until,stage_item_cursor=@cursor WHERE id=@page;
            """, connection);
        command.Parameters.AddWithValue("page", page);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("stage", (short)stage);
        command.Parameters.AddWithValue("until", until);
        command.Parameters.AddWithValue("cursor", cursor);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<(int Stage, int Cursor, int Offset, int? Limit, int? RetryStage, int? RetryUntil)>
        RetryWindowStateAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT current_stage,stage_item_cursor,stage_character_offset,stage_chunk_tokens,
                stage_retry_stage,stage_retry_until_item FROM memory_dream_pages WHERE owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        var state = ((int)reader.GetInt16(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3),
            reader.IsDBNull(4) ? (int?)null : reader.GetInt16(4),
            reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return state;
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryDreamRetryWindowPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task RejectedSizeWindowDoesNotRegrowUntilEveryMessageInTheRangeWasReviewed()
        {
            var source = await CreateAgedDreamConversationAsync(
                Enumerable.Range(1, 9).Select(index => $"Independent durable fact {index}.").ToArray());
            try
            {
                var sizes = new List<int>();
                var calls = 0;
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return await SizedAdmission(request);
                    calls++;
                    var (supplied, correction) = await DreamRequestAsync(request);
                    if (!correction) sizes.Add(supplied.Length);
                    return supplied.Length > 2
                        ? Completion(new { memories = new[] { new { content = "Unsupported.", evidenceMessageIds = new[] { "m99" } } } })
                        : Completion(new
                        {
                            memories = supplied.Select((content, index) => new
                            {
                                content,
                                evidenceMessageIds = new[] { $"m{index + 1}" }
                            }).ToArray()
                        });
                });
                // Until the run settles (without skill learning a page takes the memory review only).
                for (var unit = 0; unit < 20 && await DreamRunActiveAsync(source.Owner); unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                // Nine is deliberately uneven: half of nine messages' measured size holds four, half of four holds two;
                // both failed ranges are retained while the five valid subchunks cover all nine independent facts.
                Assert.Equal([9, 4, 2, 2, 2, 2, 1], sizes);
                Assert.Equal(9, calls);
                Assert.Equal(source.Messages.Select(id => (id, "processed")),
                    await StageReceiptsAsync(source.Owner, 1, source.Messages));
                Assert.Equal((0, 9, 0), await DreamRunCountersAsync(source.Owner));
                Assert.Equal(Enumerable.Range(1, 9).Select(index => $"Independent durable fact {index}.").Order(StringComparer.Ordinal),
                    (await DreamCandidatesAsync(source.Owner)).Select(candidate => candidate.Content).Order(StringComparer.Ordinal));
                var state = await RetryWindowStateAsync(source.Owner);
                Assert.Equal((1, 0, 0, (int?)null, (int?)null, (int?)null), state);
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task RetiringAnIsolatedPoisonResumesGrowthAcrossTheLongValidRemainder()
        {
            var contents = Enumerable.Range(1, 16).Select(index => index == 2 ? PoisonContent : $"Retained fact {index}.").ToArray();
            var source = await CreateAgedDreamConversationAsync(contents);
            try
            {
                var sizes = new List<int>();
                var coordinator = Coordinator(source.Owner, async request =>
                {
                    if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
                        return await SizedAdmission(request);
                    var (supplied, correction) = await DreamRequestAsync(request);
                    if (!correction) sizes.Add(supplied.Length);
                    return supplied.Contains(PoisonContent)
                        ? Completion(new { memories = new[] { new { content = "Unsupported.", evidenceMessageIds = new[] { "m99" } } } })
                        : Completion(new
                        {
                            memories = supplied.Select((content, index) => new
                            {
                                content,
                                evidenceMessageIds = new[] { $"m{index + 1}" }
                            }).ToArray()
                        });
                });
                // Until the run settles (without skill learning a page takes the memory review only).
                for (var unit = 0; unit < 25 && await DreamRunActiveAsync(source.Owner); unit++)
                    await coordinator.ProcessOneAsync(TestContext.Current.CancellationToken);

                // 16 -> 7 (half the measured size) -> 2 -> 1, the poison retired unprocessable; the restarted budget
                // (DreamSizing.MinSegmentTokens) holds the whole valid remainder.
                Assert.Equal([16, 7, 2, 1, 1, 14], sizes);
                Assert.Equal((1, 15, 0), await DreamRunCountersAsync(source.Owner));
                Assert.Equal(source.Messages.Select((id, index) => (id, index == 1 ? "unprocessable" : "processed")),
                    await StageReceiptsAsync(source.Owner, 1, source.Messages));
                Assert.Equal(contents.Where(content => content != PoisonContent).Order(StringComparer.Ordinal),
                    (await DreamCandidatesAsync(source.Owner)).Select(candidate => candidate.Content).Order(StringComparer.Ordinal));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        // Production 2026-11-15: after the one-time re-dream, every page holding an assistant reply whose run used tools
        // was refused as a projection change (the supplied messages carry their tool outline), and the runs looped.
        [PostgreSqlFact]
        public async Task APageWhoseMessagesCarryToolOutlinesIsCreated()
        {
            var source = await CreateAgedDreamConversationAsync(
                Enumerable.Range(1, 4).Select(index => $"A source message with tool work {index}.").ToArray());
            try
            {
                var (run, _, store) = await ClaimConversationDreamAsync(InstanceScope.ConnectionString!, source.Conversation);
                var messages = (await store.LoadDreamMessageBatchAsync(run, MemoryMaintenanceCoordinator.MaxDreamPageMessages,
                    cancellationToken: TestContext.Current.CancellationToken)).Messages;
                Assert.NotEmpty(messages);
                var outlined = messages.Select(message => message with { Tools = "exec: ls (succeeded)" }).ToArray();
                Assert.True(await store.CreateDreamPageAsync(run, outlined, TestContext.Current.CancellationToken));
                var page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run,
                    TestContext.Current.CancellationToken));
                Assert.Equal(messages.Select(message => message.Id), page.Messages.Select(message => message.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task NestedFailuresRetainTheOriginalWindowAndPartialCharacterProgressCannotClearIt()
        {
            var source = await CreateAgedDreamConversationAsync(
                Enumerable.Range(1, 8).Select(index => $"A complete independently retained source message {index}.").ToArray());
            try
            {
                var (run, store, page) = await CreateRetryWindowPageAsync(source.Conversation);
                Assert.True(await store.NarrowDreamChunkAsync(run, page, 8, 400, "outer", TestContext.Current.CancellationToken));
                page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run));
                Assert.True(await store.NarrowDreamChunkAsync(run, page, 4, 200, "nested", TestContext.Current.CancellationToken));
                Assert.Equal((1, 0, 0, 200, 1, 8), await RetryWindowStateAsync(source.Owner));
                page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run));

                // A context-limited content prefix has not traversed even one item.
                Assert.True(await store.RecordDreamProgressAsync(run, page,
                    [page.Messages[0] with { Content = page.Messages[0].Content[..2] }], [], 0, 2, false,
                    TestContext.Current.CancellationToken));
                Assert.Equal((1, 0, 2, 200, 1, 8), await RetryWindowStateAsync(source.Owner));
                page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run));
                Assert.True(await store.RecordDreamProgressAsync(run, page,
                    [page.Messages[0] with { Content = page.Messages[0].Content[2..] }], [], 1, 0, false,
                    TestContext.Current.CancellationToken));
                Assert.Equal((1, 1, 0, 200, 1, 8), await RetryWindowStateAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlTheory]
        [InlineData(1, 4, 0, 2, 2, 1, 4)]
        [InlineData(1, 4, 2, 4, 4, null, null)]
        [InlineData(2, 8, 0, 2, 4, null, null)]
        [InlineData(1, 1, 2, 4, 4, null, null)]
        public async Task RetryGrowthUsesOnlyAnActiveSameStageWindowAndClearsOlderImageMetadata(
            int retryStage, int untilItem, int oldCursor, int nextCursor,
            int expectedLimit, int? expectedStage, int? expectedUntil)
        {
            var source = await CreateAgedDreamConversationAsync(
                Enumerable.Range(1, 8).Select(index => $"Fact {index}.").ToArray());
            try
            {
                var (run, store, page) = await CreateRetryWindowPageAsync(source.Conversation);
                await SetRetryWindowStateAsync(page.Id, 2, retryStage, untilItem, oldCursor);
                page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run));
                Assert.True(await store.RecordDreamProgressAsync(run, page,
                    page.Messages.Skip(oldCursor).Take(nextCursor - oldCursor).ToArray(), [], nextCursor, 0, false,
                    TestContext.Current.CancellationToken));
                Assert.Equal((1, nextCursor, 0, expectedLimit, expectedStage, expectedUntil),
                    await RetryWindowStateAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task ANewRejectedRangeDoesNotMergeAnIgnoredOlderStageTag()
        {
            var source = await CreateAgedDreamConversationAsync(
                Enumerable.Range(1, 8).Select(index => $"Fact {index}.").ToArray());
            try
            {
                var (run, store, page) = await CreateRetryWindowPageAsync(source.Conversation);
                await SetRetryWindowStateAsync(page.Id, 4, 2, 8, 0);
                page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(await store.LoadDueDreamPageAsync(run));
                Assert.True(await store.NarrowDreamChunkAsync(run, page, 3, 2, "new range", TestContext.Current.CancellationToken));
                Assert.Equal((1, 0, 0, 2, 1, 3), await RetryWindowStateAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlTheory]
        [InlineData(0, 10)]
        [InlineData(3, 10)]
        [InlineData(1, 0)]
        public async Task InvalidFailedCountsCannotCreateOrMoveTheRetryWindow(int failedCount, int budgetTokens)
        {
            var source = await CreateAgedDreamConversationAsync("First fact.", "Second fact.");
            try
            {
                var (run, store, page) = await CreateRetryWindowPageAsync(source.Conversation);
                Assert.False(await store.NarrowDreamChunkAsync(run, page, failedCount, budgetTokens, "invalid", TestContext.Current.CancellationToken));
                Assert.Equal((1, 0, 0, (int?)null, (int?)null, (int?)null), await RetryWindowStateAsync(source.Owner));
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StaleLeaseOrChangedOrHiddenEvidenceCannotPublishRetryWindowMetadata(bool hidden)
        {
            var source = await CreateAgedDreamConversationAsync("First fact.", "Second fact.");
            try
            {
                var (run, store, page) = await CreateRetryWindowPageAsync(source.Conversation);
                Assert.False(await store.NarrowDreamChunkAsync(run with { LeaseId = Guid.NewGuid() }, page,
                    2, 10, "stale", TestContext.Current.CancellationToken));
                Assert.Equal((1, 0, 0, (int?)null, (int?)null, (int?)null), await RetryWindowStateAsync(source.Owner));
                await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString!);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using (var correction = new NpgsqlCommand(hidden
                    ? "UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@id;"
                    : "UPDATE messages SET content='Corrected source.' WHERE id=@id;", connection))
                {
                    correction.Parameters.AddWithValue("id", source.Messages[0]);
                    Assert.Equal(1, await correction.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                await Assert.ThrowsAsync<DreamProjectionChangedException>(() => store.NarrowDreamChunkAsync(run, page,
                    2, 10, "changed evidence", TestContext.Current.CancellationToken));
                if (hidden)
                    Assert.Equal((1, 0, 0, (int?)null, (int?)null, (int?)null), await RetryWindowStateAsync(source.Owner));
                else
                {
                    await using var count = new NpgsqlCommand("SELECT count(*) FROM memory_dream_pages WHERE owner_user_id=@owner;", connection);
                    count.Parameters.AddWithValue("owner", source.Owner);
                    Assert.Equal(0L, await count.ExecuteScalarAsync(TestContext.Current.CancellationToken));
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(InstanceScope.ConnectionString!, source.Owner); }
        }

        [PostgreSqlFact]
        public async Task RetryWindowUpgradeIsIdempotentAndItsBoundsPermitOlderStageWriters()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var schema = $"dream_retry_{Guid.NewGuid():N}";
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection))
                await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            try
            {
                var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = $"{schema},public" }.ConnectionString;
                var config = PostgresTestSupport.Configuration(scoped, $"dream-retry-migration-{Guid.NewGuid():N}", "Retry Migration");
                var owner = await TestDatabase.InitializeAsync(config);
                await using var scopedConnection = new NpgsqlConnection(scoped);
                await scopedConnection.OpenAsync(TestContext.Current.CancellationToken);
                var pageId = Guid.NewGuid();
                await using (var legacy = new NpgsqlCommand("""
                    ALTER TABLE memory_dream_pages DROP COLUMN stage_retry_stage, DROP COLUMN stage_retry_until_item;
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Retry migration','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Retry migration');
                    INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id,stage_item_cursor)
                        VALUES(@page,@owner,@agent,@conversation,2);
                    """, scopedConnection))
                {
                    legacy.Parameters.AddWithValue("owner", owner.Id);
                    legacy.Parameters.AddWithValue("agent", Guid.NewGuid());
                    legacy.Parameters.AddWithValue("conversation", Guid.NewGuid());
                    legacy.Parameters.AddWithValue("page", pageId);
                    await legacy.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                await DatabaseInitializer.MigrateAsync(config);
                await using (var initial = new NpgsqlCommand("SELECT stage_retry_stage IS NULL AND stage_retry_until_item IS NULL FROM memory_dream_pages WHERE id=@page;", scopedConnection))
                {
                    initial.Parameters.AddWithValue("page", pageId);
                    Assert.Equal(true, await initial.ExecuteScalarAsync(TestContext.Current.CancellationToken));
                }
                // An older image may progress/advance the stage while leaving a new
                // image's advisory metadata behind. Its writes must remain legal.
                await using (var rollback = new NpgsqlCommand("UPDATE memory_dream_pages SET stage_retry_stage=2,stage_retry_until_item=1 WHERE id=@page;", scopedConnection))
                {
                    rollback.Parameters.AddWithValue("page", pageId);
                    Assert.Equal(1, await rollback.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                await DatabaseInitializer.MigrateAsync(config);
                await using (var preserved = new NpgsqlCommand("SELECT stage_retry_stage=2 AND stage_retry_until_item=1 FROM memory_dream_pages WHERE id=@page;", scopedConnection))
                {
                    preserved.Parameters.AddWithValue("page", pageId);
                    Assert.Equal(true, await preserved.ExecuteScalarAsync(TestContext.Current.CancellationToken));
                }
                foreach (var invalid in new[] { "stage_retry_stage=NULL", "stage_retry_until_item=0", "stage_retry_stage=3" })
                {
                    await using var reject = new NpgsqlCommand($"UPDATE memory_dream_pages SET {invalid} WHERE id=@page;", scopedConnection);
                    reject.Parameters.AddWithValue("page", pageId);
                    var failure = await Assert.ThrowsAsync<PostgresException>(() => reject.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                    Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                    Assert.Equal("memory_dream_pages_stage_retry_check", failure.ConstraintName);
                }
            }
            finally
            {
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE;", connection);
                await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
        }
    }
}
