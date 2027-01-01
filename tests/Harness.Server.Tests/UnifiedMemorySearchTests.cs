using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UnifiedMemorySearchTests
{
    [PostgreSqlFact]
    public Task StrongFreshRememberOutranksWikiEvenWhenWikiAloneFillsLimit() =>
        WithScope(async (connectionString, owner, agent) =>
        {
            var wiki = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            for (var index = 0; index < MemoryTools.MaxLimit; index++)
                await wiki.UpsertAsync(owner, agent, $"page-{index}", "Older reference", $"older alpha only entry {index}");
            var fresh = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "alpha beta gamma");
            var results = await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "ALPHA beta gamma gamma", MemoryTools.MaxLimit, CancellationToken.None);
            Assert.Equal(MemoryTools.MaxLimit, results.Count);
            Assert.Equal(fresh.Id, results[0].Id);
            Assert.Equal("alpha beta gamma", results[0].Content);
            Assert.Equal(fresh.Id, Assert.Single(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "alpha beta gamma", 1, CancellationToken.None)).Id);
            Assert.Empty(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "! a _", 1, CancellationToken.None));
            Assert.Empty(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "nonexistent", 1, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "alpha", 0, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "alpha", MemoryRecallSearch.ListSize + 1, CancellationToken.None));
        });

    [PostgreSqlFact]
    public Task RecallPreservesScopeSuppressionAndExplicitRememberEligibility() =>
        WithScope(async (connectionString, owner, agent) =>
        {
            var wiki = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var page = await wiki.UpsertAsync(owner, agent, "marker-path", "Title", "page body");
            var pending = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "marker pending");
            var failed = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "marker failed");
            var processing = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "marker processing");
            var suppressed = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "marker suppressed");
            var curated = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "marker curated");
            var dreamed = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "marker dreamed");
            await queue.EnqueueAsync(owner, agent, MemoryEditAction.Revise, "marker revise");
            await queue.EnqueueAsync(owner, agent, MemoryEditAction.Forget, "marker forget");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                UPDATE memory_write_candidates SET status = 'failed' WHERE id = @failed;
                UPDATE memory_write_candidates SET status = 'processing', locked_at = clock_timestamp(),
                    lease_id = gen_random_uuid() WHERE id = @processing;
                UPDATE memory_write_candidates SET status = 'curated' WHERE id = @curated;
                UPDATE memory_write_candidates SET origin = 'dream', action = 'nominate', authority = 'direct', evidence_provenance = '[]'::jsonb, evidence_message_ids = ARRAY[gen_random_uuid()]
                    WHERE id = @dreamed;
                INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id)
                VALUES (@owner, @agent, @suppressed, @suppressed);
                """, connection))
            {
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("failed", failed.Id);
                command.Parameters.AddWithValue("processing", processing.Id);
                command.Parameters.AddWithValue("curated", curated.Id);
                command.Parameters.AddWithValue("dreamed", dreamed.Id);
                command.Parameters.AddWithValue("suppressed", suppressed.Id);
                await command.ExecuteNonQueryAsync();
            }
            var results = await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "marker", 12, CancellationToken.None);
            Assert.Equal(new[] { page.Id, pending.Id, failed.Id, processing.Id }.Order(), results.Select(result => result.Id).Order());
            Assert.Empty(await MemoryRecallTestSupport.RecallAsync(connectionString, Guid.NewGuid(), agent, "marker", 12, CancellationToken.None));
            Assert.Empty(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, Guid.NewGuid(), "marker", 12, CancellationToken.None));
            Assert.NotNull((await queue.GetReceiptAsync(owner, agent, pending.Id))!.Content);
            Assert.Null((await queue.GetReceiptAsync(owner, agent, suppressed.Id))!.Content);
            Assert.Null((await queue.GetReceiptAsync(owner, agent, curated.Id))!.Content);
            Assert.Null(await queue.GetReceiptAsync(owner, agent, dreamed.Id));
        });

    [PostgreSqlFact]
    public Task EqualScoreAndTimestampHaveStableGlobalIdOrdering() =>
        WithScope(async (connectionString, owner, agent) =>
        {
            var wiki = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var page = await wiki.UpsertAsync(owner, agent, "reference", "Reference", "tie wiki content");
            var remembered = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "tie remembered content");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                UPDATE agent_memory_wiki_pages
                    SET created_at = '2026-01-01T00:00:00Z', updated_at = '2026-01-01T00:00:00Z' WHERE id = @page;
                UPDATE memory_write_candidates
                    SET created_at = '2026-01-01T00:00:00Z', updated_at = '2026-01-01T00:00:00Z' WHERE id = @remembered;
                """, connection);
            command.Parameters.AddWithValue("page", page.Id);
            command.Parameters.AddWithValue("remembered", remembered.Id);
            await command.ExecuteNonQueryAsync();
            var expected = new[] { page.Id, remembered.Id }.Order().ToArray();
            for (var iteration = 0; iteration < 3; iteration++)
            {
                Assert.Equal(expected, (await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "tie", 2, CancellationToken.None)).Select(result => result.Id));
                Assert.Equal(expected[0], Assert.Single(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "tie", 1, CancellationToken.None)).Id);
            }
        });

    [Fact]
    public void APageIsOneResultWithItsTwoBestPassages()
    {
        Guid page = Guid.NewGuid(), other = Guid.NewGuid(), last = Guid.NewGuid();
        ActiveMemoryCandidate Passage(Guid source, string header, string content) =>
            new(Guid.NewGuid().ToString(), true, source, "Neo", header, content, DateTime.UtcNow, null, true, 1);
        IReadOnlyList<MemoryRecallSearch.PageHit> Results(int limit, params ActiveMemoryCandidate[] ranked) =>
            MemoryRecallSearch.ToolResults(ranked, limit, RecallWords.Parse("Neo's salmon"), new HashSet<string>(StringComparer.Ordinal));

        var results = Results(3,
            Passage(page, "Page: Neo › Health", "Allergic to salmon."), Passage(page, "Page: Neo › Walks", "Walks at eight."),
            Passage(page, "Page: Neo › Toys", "Likes a ball."), Passage(other, "Page: Max", "Eats salmon."), Passage(last, "Page: Vet", "Opens at nine."));
        // The page's other passages take no place from other pages, and each kept one names its section.
        Assert.Equal([page, other, last], results.Select(result => result.Id));
        Assert.Equal("Page: Neo › Health\nAllergic to salmon.\n\nPage: Neo › Walks\nWalks at eight.", results[0].Snippet);
        // Two passages of one section share its header.
        Assert.Equal("Page: Neo › Health\nAllergic to salmon.\n…\nVaccinated in May.", Assert.Single(Results(4,
            Passage(page, "Page: Neo › Health", "Allergic to salmon."), Passage(page, "Page: Neo › Health", "Vaccinated in May."))).Snippet);
        // The limit counts pages, and a full result list ends the search.
        Assert.Equal("Page: Neo › Health\nAllergic to salmon.", Assert.Single(Results(1,
            Passage(page, "Page: Neo › Health", "Allergic to salmon."), Passage(page, "Page: Neo › Walks", "Walks at eight."))).Snippet);
    }

    [PostgreSqlFact]
    public Task CurationReplacesCandidateWithWikiWithoutDuplicateRecall() =>
        WithScope(async (connectionString, owner, agent) =>
        {
            var wiki = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var saved = await queue.EnqueueAsync(owner, agent, MemoryEditAction.Remember, "transition marker");
            Assert.Equal(saved.Id, Assert.Single(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "transition marker", 12, CancellationToken.None)).Id);
            var claims = await queue.ClaimBatchAsync(10);
            Assert.Equal(saved.Id, Assert.Single(claims).Id);
            Assert.Equal(saved.Id, Assert.Single(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "transition marker", 12, CancellationToken.None)).Id);
            Assert.True(await queue.ApplyAndCompleteAsync(claims,
                [new(CuratorPageAction.Upsert, "transition", "Transition", "transition marker curated", null, null)],
                [], [], []));
            var result = Assert.Single(await MemoryRecallTestSupport.RecallAsync(connectionString, owner, agent, "transition marker", 12, CancellationToken.None));
            Assert.Equal((await wiki.GetAsync(owner, agent, "transition"))!.Id, result.Id);
            // A Wiki result is its passage under the page header (memory_search's passage contract).
            Assert.Equal("Page: Transition\ntransition marker curated", result.Content);
            Assert.Null((await queue.GetReceiptAsync(owner, agent, saved.Id))!.Content);
        });

    private static async Task WithScope(Func<string, Guid, Guid, Task> test)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-unified-{Guid.NewGuid():N}", "Unified Memory"));
        var agent = Guid.NewGuid();
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@id, @owner, 'unified-memory', 'prompt');
                    """, connection);
                command.Parameters.AddWithValue("id", agent);
                command.Parameters.AddWithValue("owner", owner.Id);
                await command.ExecuteNonQueryAsync();
            }
            await test(connectionString, owner.Id, agent);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }
}
