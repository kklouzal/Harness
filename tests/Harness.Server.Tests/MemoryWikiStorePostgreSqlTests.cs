using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryWikiStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task ExplicitWriteReceiptsSurviveNoOpCurationWithoutRecallingOriginalText()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-receipt-{Guid.NewGuid():N}", "Memory Receipt"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "receipt-agent");
            var queue = new MemoryEditQueue(connectionString);
            foreach (var action in new[] { MemoryEditAction.Remember, MemoryEditAction.Revise, MemoryEditAction.Forget })
            {
                var saved = await queue.EnqueueAsync(owner.Id, agent, action, "receipt-only-content");
                var pending = await queue.GetReceiptAsync(owner.Id, agent, saved.Id);
                Assert.NotNull(pending);
                Assert.Equal(action.ToContractValue(), pending.Action);
                Assert.Equal("pending", pending.CurationStatus);
                Assert.Equal("receipt-only-content", pending.Content);
                Assert.False(pending.RecallSuppressed);
                Assert.Null(await queue.GetReceiptAsync(Guid.NewGuid(), agent, saved.Id));
                Assert.Null(await queue.GetReceiptAsync(owner.Id, Guid.NewGuid(), saved.Id));
                Assert.Null(await queue.GetReceiptAsync(owner.Id, agent, Guid.NewGuid()));

                var claimed = await queue.ClaimBatchAsync(10);
                Assert.Equal(saved.Id, Assert.Single(claimed).Id);
                Assert.Equal("processing", (await queue.GetReceiptAsync(owner.Id, agent, saved.Id))!.CurationStatus);
                // Successful reconciliation may intentionally retain no new knowledge.
                Assert.True(await queue.ApplyAndCompleteAsync(claimed, [], [], [], []));
                var completed = await new MemoryEditQueue(connectionString).GetReceiptAsync(owner.Id, agent, saved.Id);
                Assert.NotNull(completed);
                Assert.Equal(saved.Id, completed.Id);
                Assert.Equal("curated", completed.CurationStatus);
                Assert.Null(completed.Content);
                Assert.Empty(await queue.SearchAsync(owner.Id, agent, "receipt-only-content", 4));
                // The receipt carries what curation did and the pages it touched, and a failure's category.
                Assert.Null(completed.Outcome);
                Assert.Empty(completed.Pages);
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using (var outcome = new NpgsqlCommand("""
                    UPDATE memory_write_candidates SET curation_outcome='{"status":"applied","pagePaths":["people/neo.md"]}'::jsonb WHERE id=@id
                    """, connection))
                {
                    outcome.Parameters.AddWithValue("id", saved.Id);
                    Assert.Equal(1, await outcome.ExecuteNonQueryAsync());
                }
                var applied = (await queue.GetReceiptAsync(owner.Id, agent, saved.Id))!;
                Assert.Equal("applied", applied.Outcome);
                // A page that is gone keeps only its path.
                Assert.Equal([new MemoryEditQueue.MemoryReceiptPage("people/neo.md")], applied.Pages);
                Assert.Null(applied.ErrorCategory);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // memory_get with a request's id leads to the result in one step: the page with its own id, and what the request wrote there.
    [PostgreSqlFact]
    public async Task ACuratedReceiptCarriesThePagesAsTheyAreAndWhatTheRequestWrote()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-receipt-pages-{Guid.NewGuid():N}", "Memory Receipt Pages"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "receipt-pages-agent");
            var queue = new MemoryEditQueue(connectionString);
            var wiki = new MemoryWikiStore(connectionString);
            async Task<Guid> CurateAsync(MemoryEditAction action, string outcome, MemoryWikiStore.WikiPage? existing,
                params MemoryEditQueue.CuratorPageOperation[] operations)
            {
                var saved = await queue.EnqueueAsync(owner.Id, agent, action, $"{outcome} {Guid.NewGuid():N}");
                var claimed = await queue.ClaimBatchAsync(10);
                Assert.Equal(saved.Id, Assert.Single(claimed).Id);
                Assert.True(await queue.ApplyAndCompleteAsync(claimed, operations,
                    existing is null ? [] : [new(existing.Path, existing.Id, existing.UpdatedAt)], [], [], default,
                    [new(saved.Id, outcome, "Kept.", operations.Select(operation => operation.Path).ToArray())]));
                return saved.Id;
            }
            async Task<JsonElement> GetAsync(Guid id)
            {
                using var result = JsonDocument.Parse(MemoryTools.RequestResult((await queue.GetReceiptAsync(owner.Id, agent, id))!));
                return result.RootElement.Clone();
            }

            var first = await CurateAsync(MemoryEditAction.Remember, "applied", null,
                new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, "pets/neo", "Neo", "Neo is a beagle.", null, null));
            var page = (await wiki.GetAsync(owner.Id, agent, "pets/neo"))!;
            var one = await GetAsync(first);
            Assert.Equal(MemoryTools.StableId(page.Id), one.GetProperty("memory").GetProperty("id").GetString());
            Assert.Equal("pets/neo", one.GetProperty("memory").GetProperty("path").GetString());
            Assert.Equal("Neo is a beagle.", one.GetProperty("memory").GetProperty("content").GetString());
            Assert.Equal(MemoryTools.StableId(first), one.GetProperty("receipt").GetProperty("id").GetString());
            Assert.False(one.GetProperty("receipt").TryGetProperty("pages", out _));

            var second = await CurateAsync(MemoryEditAction.Revise, "updated", page,
                new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, "pets/neo", "Neo", "Neo is a beagle.\n\nNeo was born in 2019.", page.Id, page.UpdatedAt),
                new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, "pets/index", "Pets", "Neo (2019).", null, null));
            var several = await GetAsync(second);
            Assert.False(several.TryGetProperty("memory", out _));
            var pages = several.GetProperty("receipt").GetProperty("pages").EnumerateArray().ToArray();
            Assert.Equal([MemoryTools.StableId(page.Id), MemoryTools.StableId((await wiki.GetAsync(owner.Id, agent, "pets/index"))!.Id)],
                pages.Select(item => item.GetProperty("id").GetString()));
            // Only what this request wrote: the sentence from the first request is not repeated.
            Assert.Equal(["Neo was born in 2019.", "Neo (2019)."], pages.Select(item => item.GetProperty("snippet").GetString()));
            Assert.Contains("memory_get", several.GetProperty("note").GetString());
            // The withdrawn wording never comes back with a curated request.
            Assert.False(several.GetProperty("receipt").TryGetProperty("request", out _));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RememberIsImmediatelyRecallableAndCuratorFailureDoesNotSilentlyLoseIt()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-immediate-{Guid.NewGuid():N}", "Immediate Memory"));
        var agent = Guid.NewGuid();
        var otherAgent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "memory-agent");
            await InsertAgent(connectionString, owner.Id, otherAgent, "other-agent");
            var queue = new MemoryEditQueue(connectionString);
            var wiki = new MemoryWikiStore(connectionString);
            var saved = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "deterministic-marker");
            Assert.Equal("pending", saved.CurationStatus);
            // Independent store instance represents a later/isolated run of the same agent.
            var laterRun = new MemoryEditQueue(connectionString);
            Assert.Equal(saved.Id, Assert.Single(await laterRun.SearchAsync(owner.Id, agent, "deterministic-marker", 4)).Id);
            Assert.Equal("deterministic-marker", (await laterRun.GetReceiptAsync(owner.Id, agent, saved.Id))!.Content);
            Assert.Empty(await laterRun.ListRecentAsync(owner.Id, otherAgent, 4));
            Assert.Null(await laterRun.GetReceiptAsync(owner.Id, otherAgent, saved.Id));
            Assert.Empty(await laterRun.ListRecentAsync(Guid.NewGuid(), agent, 4));
            var requests = await queue.ClaimBatchAsync(10);
            Assert.Single(requests);
            Assert.Equal("processing", Assert.Single(await queue.ListRecentAsync(owner.Id, agent, 4)).CurationStatus);
            Assert.True(await queue.RetryOrFailBatchAsync(requests, "provider_unavailable", 1));
            Assert.Equal(saved.Id, Assert.Single(await laterRun.SearchAsync(owner.Id, agent, "deterministic-marker", 4)).Id);
            Assert.Equal("failed", Assert.Single(await laterRun.ListRecentAsync(owner.Id, agent, 4)).CurationStatus);
            var failedReceipt = await laterRun.GetReceiptAsync(owner.Id, agent, saved.Id);
            Assert.Equal("failed", failedReceipt!.CurationStatus);
            Assert.Equal("deterministic-marker", failedReceipt.Content);
            var page = await wiki.UpsertAsync(owner.Id, agent, "newer", "Newer", "curated fact");
            Assert.Equal(page.Id, Assert.Single(await laterRun.ListRecentAsync(owner.Id, agent, 1)).Id);
            Assert.Equal("curated", Assert.Single(await laterRun.ListRecentAsync(owner.Id, agent, 1)).CurationStatus);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => laterRun.ListRecentAsync(owner.Id, agent, 13));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id)
                    VALUES (@owner, @agent, @id, @id);
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("id", saved.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            Assert.Empty(await laterRun.SearchAsync(owner.Id, agent, "deterministic-marker", 4));
            var suppressedReceipt = await laterRun.GetReceiptAsync(owner.Id, agent, saved.Id);
            Assert.NotNull(suppressedReceipt);
            Assert.True(suppressedReceipt.RecallSuppressed);
            Assert.Null(suppressedReceipt.Content);
            Assert.Equal(page.Id, Assert.Single(await laterRun.ListRecentAsync(owner.Id, agent, 4)).Id);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorWorkerApplyConflictTransitionsWholeCurrentLeaseToRetryOrFailure()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        foreach (var (attempts, expectedStatus, expectedAttempts) in new[]
                 {
                     (0, "pending", 1),
                     (MemoryCuratorWorker.MaxAttempts - 1, "failed", MemoryCuratorWorker.MaxAttempts)
                 })
        {
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"memory-worker-conflict-{attempts}-{Guid.NewGuid():N}", "Memory Worker Conflict"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent, $"conflict-agent-{attempts}");
                var store = new MemoryWikiStore(connectionString);
                var queue = new MemoryEditQueue(connectionString);
                await store.UpsertAsync(owner.Id, agent, "z-existing", "Existing", "old");
                var first = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate one");
                var second = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate two");
                await SetAttempts(connectionString, [first.Id, second.Id], attempts);

                var handler = new DelegateHandler(async (request, cancellationToken) =>
                {
                    using var requestJson = JsonDocument.Parse(
                        await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                    using var sourceJson = JsonDocument.Parse(requestJson.RootElement
                        .GetProperty("messages")[1].GetProperty("content").GetString()!);
                    Assert.Single(sourceJson.RootElement.GetProperty("existingPages").EnumerateArray());
                    await store.UpsertAsync(owner.Id, agent, "z-existing", "Concurrent", "concurrent", cancellationToken);
                    return CuratorResponse(new
                    {
                        operations = new object[]
                        {
                            new
                            {
                                action = "upsert",
                                path = "a-new", title = "Must roll back", markdown = "body"
                            },
                            new
                            {
                                action = "append",
                                path = "z-existing", markdown = "stale addition"
                            }
                        },
                        suppressMemoryIds = Array.Empty<string>()
                    }, sourceJson.RootElement);
                });
                var worker = CreateWorker(queue, store, owner.Id, handler);

                Assert.Equal(2, await worker.ProcessAvailableAsync());
                Assert.Null(await store.GetAsync(owner.Id, agent, "a-new"));
                Assert.Equal("concurrent", (await store.GetAsync(owner.Id, agent, "z-existing"))!.Markdown);
                await AssertCandidateState(
                    connectionString, [first.Id, second.Id], expectedStatus, expectedAttempts, "edit_conflict");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }

    [PostgreSqlFact]
    public async Task CuratorWorkerApplyConflictLeavesStaleLeaseUntouchedAndWritesNothing()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-stale-{Guid.NewGuid():N}", "Memory Worker Stale"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "stale-agent");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var queued = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate");
            var replacementLease = Guid.NewGuid();
            var handler = new DelegateHandler(async (request, cancellationToken) =>
            {
                using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(requestJson.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                await ReplaceLease(connectionString, queued.Id, replacementLease, cancellationToken);
                return CuratorResponse(new
                {
                    operations = new[]
                    {
                        new
                        {
                            action = "upsert",
                            path = "must-not-write", title = "Must not write", markdown = "body"
                        }
                    },
                    suppressMemoryIds = Array.Empty<string>()
                }, sourceJson.RootElement);
            });
            var worker = CreateWorker(queue, store, owner.Id, handler);

            Assert.Equal(1, await worker.ProcessAvailableAsync());
            Assert.Null(await store.GetAsync(owner.Id, agent, "must-not-write"));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT status, attempts, lease_id, last_error
                FROM memory_write_candidates WHERE id = @id;
                """, connection);
            command.Parameters.AddWithValue("id", queued.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("processing", reader.GetString(0));
            Assert.Equal(0, reader.GetInt32(1));
            Assert.Equal(replacementLease, reader.GetGuid(2));
            Assert.True(reader.IsDBNull(3));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorWorkerOmitsOversizedContextAndCannotReplaceOmittedPage()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-context-{Guid.NewGuid():N}", "Memory Worker Context"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "context-agent");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var oversizedMarkdown = new string('x', MemoryCuratorWorker.MaxContextUtf8Bytes);
            var oversized = await store.UpsertAsync(
                owner.Id, agent, "oversized", "Oversized", oversizedMarkdown);
            await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate");
            var handler = new DelegateHandler(async (request, cancellationToken) =>
            {
                using var requestJson = JsonDocument.Parse(
                    await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(requestJson.RootElement
                    .GetProperty("messages")[1].GetProperty("content").GetString()!);
                Assert.Empty(sourceJson.RootElement.GetProperty("existingPages").EnumerateArray());
                return CuratorResponse(new
                {
                    operations = new[]
                    {
                        new
                        {
                            action = "upsert",
                            path = "oversized", title = "Destructive", markdown = "truncated replacement"
                        }
                    },
                    suppressMemoryIds = Array.Empty<string>()
                }, sourceJson.RootElement);
            });

            Assert.Equal(1, await CreateWorker(queue, store, owner.Id, handler).ProcessAvailableAsync());
            var unchanged = await store.GetAsync(owner.Id, agent, "oversized");
            Assert.Equal(oversized.Id, unchanged!.Id);
            Assert.Equal(oversizedMarkdown, unchanged.Markdown);
            await AssertCandidateState(connectionString,
                await CandidateIds(connectionString, owner.Id, agent), "pending", 1,
                $"wiki_validation_failed: wiki_page_context (oversized): This path already belongs to page {oversized.Id:D}. Load its complete body before updating it; do not invent another spelling of the same subject.");
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorWorkerCarriesTypedForgetIntentAndRetrievesRelevantOlderPage()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-forget-{Guid.NewGuid():N}", "Memory Worker Forget"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "worker-forget-agent");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var target = await store.UpsertAsync(
                owner.Id, agent, "profile/location", "Location", "The current city is Seattle.");
            for (var index = 0; index < MemoryCuratorWorker.MaxContextPages; index++)
                await store.UpsertAsync(
                    owner.Id, agent, $"recent/page-{index:D2}", $"Recent {index}", $"unrelated value {index}");
            var request = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Forget, "Forget that Seattle is the current city.");
            var handler = new DelegateHandler(async (httpRequest, cancellationToken) =>
            {
                using var requestJson = JsonDocument.Parse(
                    await httpRequest.Content!.ReadAsByteArrayAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(requestJson.RootElement
                    .GetProperty("messages")[1].GetProperty("content").GetString()!);
                var edit = Assert.Single(sourceJson.RootElement
                    .GetProperty("editRequests").EnumerateArray());
                Assert.Equal("forget", edit.GetProperty("action").GetString());
                Assert.Equal("Forget that Seattle is the current city.", edit.GetProperty("content").GetString());
                Assert.Single(
                    sourceJson.RootElement.GetProperty("existingPages").EnumerateArray(),
                    page => page.GetProperty("path").GetString() == target.Path);
                return CuratorResponse(new
                {
                    operations = new[]
                    {
                        new
                        {
                            action = "delete",
                            path = target.Path
                        }
                    },
                    suppressMemoryIds = Array.Empty<string>()
                }, sourceJson.RootElement);
            });

            Assert.Equal(1, await CreateWorker(queue, store, owner.Id, handler).ProcessAvailableAsync());
            Assert.Null(await store.GetAsync(owner.Id, agent, target.Path));
            Assert.Equal(1L, await CandidateCount(connectionString, [request.Id], "curated"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorWorkerRetrievesRelevantOlderPageForRememberDeduplication()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-remember-{Guid.NewGuid():N}", "Memory Worker Remember"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "worker-remember-agent");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var target = await store.UpsertAsync(
                owner.Id, agent, "project/database", "Database", "The project uses PostgreSQL.");
            for (var index = 0; index < MemoryCuratorWorker.MaxContextPages; index++)
                await store.UpsertAsync(
                    owner.Id, agent, $"recent/unrelated-{index:D2}", $"Recent {index}",
                    $"unrelated value {index}");
            var request = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "The project uses PostgreSQL.");
            var handler = new DelegateHandler(async (httpRequest, cancellationToken) =>
            {
                using var requestJson = JsonDocument.Parse(
                    await httpRequest.Content!.ReadAsByteArrayAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(requestJson.RootElement
                    .GetProperty("messages")[1].GetProperty("content").GetString()!);
                var edit = Assert.Single(sourceJson.RootElement
                    .GetProperty("editRequests").EnumerateArray());
                Assert.Equal("remember", edit.GetProperty("action").GetString());
                Assert.Contains(sourceJson.RootElement.GetProperty("existingPages").EnumerateArray(),
                    page => page.GetProperty("id").GetString() == target.Id.ToString("D"));
                return CuratorResponse(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>()
                }, sourceJson.RootElement, new[] { target.Path });
            });

            Assert.Equal(1, await CreateWorker(queue, store, owner.Id, handler).ProcessAvailableAsync());
            Assert.Equal(1L, await CandidateCount(connectionString, [request.Id], "curated"));
            Assert.Equal("The project uses PostgreSQL.",
                (await store.GetAsync(owner.Id, agent, target.Path))!.Markdown);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorWorkerSuppressesOnlyRecallIdsItSuppliedForForget()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-suppress-{Guid.NewGuid():N}", "Memory Worker Suppress"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "worker-suppress-agent");
            var queue = new MemoryEditQueue(connectionString);
            var remembered = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "The current city is Seattle.");
            await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Forget, "Forget that Seattle is the current city.");
            var handler = new DelegateHandler(async (httpRequest, cancellationToken) =>
            {
                using var requestJson = JsonDocument.Parse(
                    await httpRequest.Content!.ReadAsByteArrayAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(requestJson.RootElement
                    .GetProperty("messages")[1].GetProperty("content").GetString()!);
                Assert.Equal(
                    new[] { "remember", "forget" },
                    sourceJson.RootElement.GetProperty("editRequests").EnumerateArray()
                        .Select(request => request.GetProperty("action").GetString()));
                var supplied = Assert.Single(sourceJson.RootElement
                    .GetProperty("existingMemories").EnumerateArray());
                Assert.Equal(remembered.Id.ToString("D"), supplied.GetProperty("id").GetString());
                return CuratorResponse(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = new[] { supplied.GetProperty("id").GetString() }
                }, sourceJson.RootElement);
            });

            Assert.Equal(2, await CreateWorker(
                queue, new MemoryWikiStore(connectionString), owner.Id, handler).ProcessAvailableAsync());
            Assert.Null((await queue.GetReceiptAsync(owner.Id, agent, remembered.Id))!.Content);
            Assert.Empty(await queue.SearchAsync(owner.Id, agent, "Seattle current city", 10));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorSweepDrainsMultipleBatchesAndScopesButStopsAtBound()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-drain-{Guid.NewGuid():N}", "Memory Worker Drain"));
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agentA, "drain-agent-a");
            await InsertAgent(connectionString, owner.Id, agentB, "drain-agent-b");
            var queue = new MemoryEditQueue(connectionString);
            var firstSweepCapacity = MemoryCuratorWorker.BatchSize * MemoryCuratorWorker.MaxBatchesPerSweep;
            for (var index = 0; index <= firstSweepCapacity; index++)
                await queue.EnqueueAsync(owner.Id, agentA, MemoryEditAction.Remember, $"candidate-a-{index}");
            await queue.EnqueueAsync(owner.Id, agentB, MemoryEditAction.Remember, "candidate-b");
            var providerCalls = 0;
            var handler = new DelegateHandler(async (request, cancellationToken) =>
            {
                providerCalls++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                return CuratorResponse(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>()
                }, sourceJson.RootElement);
            });
            var worker = CreateWorker(queue, new MemoryWikiStore(connectionString), owner.Id, handler);

            Assert.Equal(firstSweepCapacity, await worker.ProcessAvailableAsync());
            Assert.Equal(MemoryCuratorWorker.MaxBatchesPerSweep, providerCalls);
            Assert.Equal(2L, await CandidateCountByOwner(connectionString, owner.Id));

            Assert.Equal(2, await worker.ProcessAvailableAsync());
            Assert.Equal(MemoryCuratorWorker.MaxBatchesPerSweep + 2, providerCalls);
            Assert.Equal(0L, await CandidateCountByOwner(connectionString, owner.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // Production 2026-11-13: a backlog of slow Dream candidates filled every sweep, so Dreaming got one quantum per
    // eight curation batches. A Dream-only batch ends the sweep; the explicit batch claimed ahead of it does not.
    [PostgreSqlFact]
    public async Task CuratorSweepEndsAfterOneDreamOnlyBatch()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-dream-sweep-{Guid.NewGuid():N}", "Memory Worker Dream Sweep"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "dream-sweep-agent");
            var queue = new MemoryEditQueue(connectionString);
            for (var index = 0; index < 3 * MemoryCuratorWorker.BatchSize; index++)
                await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, $"dream-candidate-{index}");
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "UPDATE memory_write_candidates SET origin='dream', action='nominate', authority='direct', evidence_provenance='[]'::jsonb, evidence_message_ids=ARRAY[gen_random_uuid()] WHERE owner_user_id=@owner",
                    connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                await command.ExecuteNonQueryAsync();
            }
            for (var index = 0; index < MemoryCuratorWorker.BatchSize; index++)
                await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, $"explicit-candidate-{index}");
            var providerCalls = 0;
            var handler = new DelegateHandler(async (request, cancellationToken) =>
            {
                providerCalls++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                using var sourceJson = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                return CuratorResponse(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>()
                }, sourceJson.RootElement);
            });
            var worker = CreateWorker(queue, new MemoryWikiStore(connectionString), owner.Id, handler);

            // The explicit batch, then one Dream batch.
            Assert.Equal(2 * MemoryCuratorWorker.BatchSize, await worker.ProcessAvailableAsync());
            Assert.Equal(2, providerCalls);
            Assert.Equal(MemoryCuratorWorker.BatchSize, await worker.ProcessAvailableAsync());
            Assert.Equal(3, providerCalls);
            Assert.Equal((long)MemoryCuratorWorker.BatchSize, await CandidateCountByOwner(connectionString, owner.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task UpsertPreservesIdentityAndCreation_AdvancesUpdate_AndScopesAllReads()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var ownerA = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-store-a-{Guid.NewGuid():N}", "Wiki Store A"));
        var ownerB = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-store-b-{Guid.NewGuid():N}", "Wiki Store B"));
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var agentOtherOwner = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, ownerA.Id, agentA, "agent-a");
            await InsertAgent(connectionString, ownerA.Id, agentB, "agent-b");
            await InsertAgent(connectionString, ownerB.Id, agentOtherOwner, "other-owner");
            var store = new MemoryWikiStore(connectionString);

            var first = await store.UpsertAsync(ownerA.Id, agentA, "architecture/database",
                "Database", "# PostgreSQL\n\nFirst.");
            var second = await store.UpsertAsync(ownerA.Id, agentA, "architecture/database",
                "Database authority", "# PostgreSQL\n\nSecond.");

            Assert.Equal(first.Id, second.Id);
            Assert.Equal(first.CreatedAt, second.CreatedAt);
            Assert.True(second.UpdatedAt > first.UpdatedAt);
            Assert.Equal("# PostgreSQL\n\nSecond.", second.Markdown);
            Assert.Equal(second, await store.GetAsync(ownerA.Id, agentA, "architecture/database"));
            Assert.Null(await store.GetAsync(ownerA.Id, agentB, "architecture/database"));
            Assert.Null(await store.GetAsync(ownerB.Id, agentOtherOwner, "architecture/database"));
            var result = Assert.Single(await store.SearchPagesAsync(ownerA.Id, agentA, "second", 10));
            Assert.Equal(second.Id, result.Id);
            Assert.Equal("# PostgreSQL\n\nSecond.", result.Markdown);
            Assert.Single(await store.SearchPagesAsync(
                ownerA.Id, agentA, "what changed in PostgreSQL second", 10));
            Assert.Empty(await store.SearchPagesAsync(ownerA.Id, agentB, "second", 10));
            Assert.Empty(await store.SearchPagesAsync(ownerB.Id, agentOtherOwner, "second", 10));

            var otherAgentPage = await store.UpsertAsync(ownerA.Id, agentB, "architecture/database",
                "Other agent", "Isolated content");
            Assert.NotEqual(first.Id, otherAgentPage.Id);
            Assert.Equal("Isolated content", (await store.GetAsync(ownerA.Id, agentB,
                "architecture/database"))!.Markdown);
            Assert.Equal("# PostgreSQL\n\nSecond.", (await store.GetAsync(ownerA.Id, agentA,
                "architecture/database"))!.Markdown);

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync(
                ownerB.Id, agentA, "invalid", "Invalid", "Must not write"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, ownerA.Id, ownerB.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SchemaHasExactScopedKeysConstraintsForeignKeyCascadeAndIsIdempotent()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var username = $"wiki-schema-{Guid.NewGuid():N}";
        var displayName = "Wiki Schema";
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, username, displayName));
        var agent = Guid.NewGuid();
        try
        {
            await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, username, displayName));
            await InsertAgent(connectionString, owner.Id, agent, "cascade-agent");

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                SELECT contype, pg_get_constraintdef(oid)
                FROM pg_constraint
                WHERE conrelid = 'agent_memory_wiki_pages'::regclass
                ORDER BY contype, conname;
                """, connection))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                var constraints = new List<(char Type, string Definition)>();
                while (await reader.ReadAsync()) constraints.Add((reader.GetChar(0), reader.GetString(1)));
                Assert.Single(constraints, item => item.Type == 'p');
                Assert.Contains(constraints, item => item.Type == 'u' &&
                    item.Definition.Contains("UNIQUE (owner_user_id, agent_id, path)", StringComparison.Ordinal));
                Assert.Contains(constraints, item => item.Type == 'u' &&
                    item.Definition.Contains("UNIQUE (id, owner_user_id, agent_id)", StringComparison.Ordinal));
                Assert.Contains(constraints, item => item.Type == 'f' &&
                    item.Definition.Contains("FOREIGN KEY (agent_id, owner_user_id)", StringComparison.Ordinal) &&
                    item.Definition.Contains("REFERENCES agents(id, owner_user_id) ON DELETE CASCADE", StringComparison.Ordinal));
                Assert.Contains(constraints, item => item.Type == 'f' &&
                    item.Definition.Contains("REFERENCES users(id) ON DELETE CASCADE", StringComparison.Ordinal));
                Assert.True(constraints.Count(item => item.Type == 'c') >= 4);
            }

            var pageId = Guid.NewGuid();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO agent_memory_wiki_pages
                    (id, owner_user_id, agent_id, path, title, markdown)
                VALUES (@id, @owner, @agent, 'cascade/proof', 'Cascade proof', 'body');
                """, connection))
            {
                insert.Parameters.AddWithValue("id", pageId);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("agent", agent);
                Assert.Equal(1, await insert.ExecuteNonQueryAsync());
            }
            await using (var delete = new NpgsqlCommand("DELETE FROM agents WHERE id = @agent;", connection))
            {
                delete.Parameters.AddWithValue("agent", agent);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync());
            }
            await using (var count = new NpgsqlCommand(
                "SELECT count(*) FROM agent_memory_wiki_pages WHERE id = @id;", connection))
            {
                count.Parameters.AddWithValue("id", pageId);
                Assert.Equal(0L, await count.ExecuteScalarAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task MemoryEditQueueDeduplicatesExactActiveContentWithinScopeOnly()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var ownerA = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-dedup-a-{Guid.NewGuid():N}", "Memory Dedup A"));
        var ownerB = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-dedup-b-{Guid.NewGuid():N}", "Memory Dedup B"));
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var agentOtherOwner = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, ownerA.Id, agentA, "agent-a");
            await InsertAgent(connectionString, ownerA.Id, agentB, "agent-b");
            await InsertAgent(connectionString, ownerB.Id, agentOtherOwner, "other-owner");
            var queue = new MemoryEditQueue(connectionString);

            var first = await queue.EnqueueAsync(ownerA.Id, agentA, MemoryEditAction.Remember, "same normalized content");
            var sequential = await queue.EnqueueAsync(ownerA.Id, agentA, MemoryEditAction.Remember, "same normalized content");
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
                queue.EnqueueAsync(ownerA.Id, agentA, MemoryEditAction.Remember, "same normalized content")));

            Assert.Equal(first, sequential);
            Assert.All(concurrent, queued => Assert.Equal(first, queued));
            Assert.Equal(1L, await CandidateCountByScopeContent(
                connectionString, ownerA.Id, agentA, "same normalized content"));

            var otherAgent = await queue.EnqueueAsync(
                ownerA.Id, agentB, MemoryEditAction.Remember, "same normalized content");
            var otherOwner = await queue.EnqueueAsync(
                ownerB.Id, agentOtherOwner, MemoryEditAction.Remember, "same normalized content");
            Assert.NotEqual(first.Id, otherAgent.Id);
            Assert.NotEqual(first.Id, otherOwner.Id);
            Assert.NotEqual(otherAgent.Id, otherOwner.Id);
            Assert.Equal(1L, await CandidateCountByScopeContent(
                connectionString, ownerA.Id, agentB, "same normalized content"));
            Assert.Equal(1L, await CandidateCountByScopeContent(
                connectionString, ownerB.Id, agentOtherOwner, "same normalized content"));
            var remembered = Assert.Single(await queue.SearchAsync(
                ownerA.Id, agentA, "please recall normalized content", 10));
            Assert.Equal(first.Id, remembered.Id);
            Assert.Equal("same normalized content", remembered.Content);
            Assert.Empty(await queue.SearchAsync(
                ownerA.Id, agentB, "zebra unattested", 10));

            await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(
                ownerB.Id, agentA, MemoryEditAction.Remember, "unowned agent"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(
                ownerA.Id, Guid.NewGuid(), MemoryEditAction.Remember, "missing agent"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, ownerA.Id, ownerB.Id);
        }
    }

    [PostgreSqlFact]
    public async Task MemoryEditQueueAcceptsBackslashesAsTextInsteadOfByteaSyntax()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-backslash-{Guid.NewGuid():N}", "Memory Backslash"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "backslash-agent");
            var queue = new MemoryEditQueue(connectionString);
            const string content = @"Windows path C:\Users\agent\project and literal \x-not-hex — 雪";

            var first = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, content);
            var duplicate = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, content);

            Assert.Equal(first, duplicate);
            Assert.Equal(1L, await CandidateCountByScopeContent(
                connectionString, owner.Id, agent, content));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task MemoryEditQueueClaimsInOrderAndUsesLeaseSafeBatchTransition()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-queue-{Guid.NewGuid():N}", "Memory Queue"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "queue-agent");
            var queue = new MemoryEditQueue(connectionString);
            var first = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "first");
            var second = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "second");

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE memory_write_candidates
                    SET available_at = CASE id
                        WHEN @first THEN '2026-01-01T00:00:01Z'::timestamptz
                        ELSE '2026-01-01T00:00:02Z'::timestamptz END
                    WHERE id = ANY(@ids);
                    """, connection);
                command.Parameters.AddWithValue("first", first.Id);
                command.Parameters.AddWithValue("ids", new[] { first.Id, second.Id });
                await command.ExecuteNonQueryAsync();
            }

            var claims = await queue.ClaimBatchAsync(10);
            Assert.Equal(new[] { first.Id, second.Id }, claims.Select(item => item.Id));
            Assert.All(claims, item => Assert.NotEqual(Guid.Empty, item.LeaseId));

            var staleClaims = claims.Select(item => item with { LeaseId = Guid.NewGuid() }).ToArray();
            Assert.False(await queue.RetryOrFailBatchAsync(staleClaims, "stale worker", MemoryCuratorWorker.MaxAttempts));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM memory_write_candidates WHERE id = ANY(@ids) AND status = 'processing';",
                    connection);
                count.Parameters.AddWithValue("ids", new[] { first.Id, second.Id });
                Assert.Equal(2L, await count.ExecuteScalarAsync());
            }

            Assert.True(await queue.RetryOrFailBatchAsync(claims, "retry", MemoryCuratorWorker.MaxAttempts));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status, attempts, lease_id IS NULL, last_error
                    FROM memory_write_candidates
                    WHERE id = ANY(@ids)
                    ORDER BY created_at, id;
                    """, connection);
                command.Parameters.AddWithValue("ids", new[] { first.Id, second.Id });
                await using var reader = await command.ExecuteReaderAsync();
                for (var index = 0; index < 2; index++)
                {
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("pending", reader.GetString(0));
                    Assert.Equal(1, reader.GetInt32(1));
                    Assert.True(reader.GetBoolean(2));
                    Assert.Equal("retry", reader.GetString(3));
                }
                Assert.False(await reader.ReadAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task BatchTransitionReleasesSurvivorsAfterDreamInvalidationDeletesAMember()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-queue-invalidation-{Guid.NewGuid():N}",
            "Memory Queue Invalidation"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "queue-invalidation-agent");
            var queue = new MemoryEditQueue(connectionString);
            var first = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "first survivor");
            var invalidated = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "invalidated member");
            var claims = await queue.ClaimBatchAsync(10);
            Assert.Equal(2, claims.Count);
            Assert.Contains(claims, item => item.Id == first.Id);
            Assert.Contains(claims, item => item.Id == invalidated.Id);
            // A claim puts only untried requests into one lease, so a member near the limit is set up on the
            // owned lease: the transition must still decide from the rows that survive.
            await SetAttempts(
                connectionString, [invalidated.Id], MemoryCuratorWorker.MaxAttempts - 1);

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var delete = new NpgsqlCommand(
                    "DELETE FROM memory_write_candidates WHERE id=@id;", connection);
                delete.Parameters.AddWithValue("id", invalidated.Id);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync());
            }

            Assert.True(await queue.RetryOrFailBatchAsync(
                claims, "member invalidated", MemoryCuratorWorker.MaxAttempts));
            Assert.Equal(1L, await CandidateCount(
                connectionString, [first.Id, invalidated.Id], "pending"));
            Assert.Equal(0L, await CandidateCount(
                connectionString, [first.Id, invalidated.Id], "processing"));
            await AssertCandidateState(
                connectionString, [first.Id], "pending", 1, "member invalidated");
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CuratorBatchAppliesAndCompletesAtomicallyWithOptimisticPageGuards()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-atomic-{Guid.NewGuid():N}", "Memory Atomic"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "atomic-agent");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var existing = await store.UpsertAsync(owner.Id, agent, "existing", "Existing", "old");

            await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate one");
            await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate two");
            var claims = await queue.ClaimBatchAsync(10);
            Assert.Equal(2, claims.Count);
            Assert.Single(claims.Select(item => item.LeaseId).Distinct());
            var context = new[] { new MemoryEditQueue.ContextPage(
                existing.Path, existing.Id, existing.UpdatedAt) };
            Assert.True(await queue.ApplyAndCompleteAsync(claims,
            [
                new(CuratorPageAction.Upsert, "existing", "Updated", "new", existing.Id, existing.UpdatedAt),
                new(CuratorPageAction.Upsert, "created", "Created", "created body", null, null)
            ], context, [], []));
            Assert.Equal("new", (await store.GetAsync(owner.Id, agent, "existing"))!.Markdown);
            Assert.Equal("created body", (await store.GetAsync(owner.Id, agent, "created"))!.Markdown);
            Assert.Equal(2L, await CandidateCount(
                connectionString, claims.Select(item => item.Id).ToArray(), "curated"));

            await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "conflict candidate");
            var conflictClaims = await queue.ClaimBatchAsync(10);
            var observed = await store.GetAsync(owner.Id, agent, "existing");
            await store.UpsertAsync(owner.Id, agent, "existing", "Concurrent", "concurrent");
            Assert.False(await queue.ApplyAndCompleteAsync(conflictClaims,
            [
                new(CuratorPageAction.Upsert, "new-before-conflict", "Must roll back", "body", null, null),
                new(CuratorPageAction.Upsert, "existing", "Stale", "stale", observed!.Id, observed.UpdatedAt)
            ], [new(observed.Path, observed.Id, observed.UpdatedAt)], [], []));
            Assert.Null(await store.GetAsync(owner.Id, agent, "new-before-conflict"));
            Assert.Equal(1L, await CandidateCount(connectionString,
                conflictClaims.Select(item => item.Id).ToArray(), "processing"));

            Assert.False(await queue.ApplyAndCompleteAsync(
                conflictClaims.Select(item => item with { LeaseId = Guid.NewGuid() }).ToArray(),
                [], [], [], []));
            Assert.True(await queue.ApplyAndCompleteAsync(conflictClaims, [], [], [], []));
            Assert.Equal(1L, await CandidateCount(connectionString,
                conflictClaims.Select(item => item.Id).ToArray(), "curated"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ForgetDeletesOnlyObservedPageAndSuppressesRememberedCandidateAtomically()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-forget-{Guid.NewGuid():N}", "Memory Forget"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "forget-agent");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var page = await store.UpsertAsync(
                owner.Id, agent, "preferences/location", "Location", "Current city is Seattle.");
            var remembered = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "Current city is Seattle.");
            var initialClaim = await queue.ClaimBatchAsync(10);
            Assert.True(await queue.ApplyAndCompleteAsync(initialClaim, [], [], [], []));

            await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Forget, "Forget that Seattle is the current city.");
            var forgetClaim = await queue.ClaimBatchAsync(10);
            Assert.True(await queue.ApplyAndCompleteAsync(
                forgetClaim,
                [new(CuratorPageAction.Delete, page.Path, null, null, page.Id, page.UpdatedAt)],
                [new(page.Path, page.Id, page.UpdatedAt)],
                [remembered.Id],
                [new(remembered.Id, "Current city is Seattle.")]));

            Assert.Null(await store.GetAsync(owner.Id, agent, page.Path));
            Assert.Null((await queue.GetReceiptAsync(owner.Id, agent, remembered.Id))!.Content);
            Assert.Empty(await queue.SearchAsync(owner.Id, agent, "Seattle current city", 10));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT request_id
                FROM agent_memory_recall_suppressions
                WHERE owner_user_id = @owner_id AND agent_id = @agent_id AND memory_id = @memory_id;
                """, connection);
            command.Parameters.AddWithValue("owner_id", owner.Id);
            command.Parameters.AddWithValue("agent_id", agent);
            command.Parameters.AddWithValue("memory_id", remembered.Id);
            Assert.Equal(forgetClaim[^1].Id, (Guid)(await command.ExecuteScalarAsync())!);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task QueueDeduplicatesOnlyTheSameActiveActionAndContent()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-action-dedupe-{Guid.NewGuid():N}", "Memory Action Dedupe"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "action-dedupe-agent");
            var queue = new MemoryEditQueue(connectionString);
            var remember = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "same fact");
            var duplicateRemember = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Remember, "same fact");
            var revise = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Revise, "same fact");
            var forget = await queue.EnqueueAsync(
                owner.Id, agent, MemoryEditAction.Forget, "same fact");

            Assert.Equal(remember.Id, duplicateRemember.Id);
            Assert.Equal(3, new[] { remember.Id, revise.Id, forget.Id }.Distinct().Count());
            var claims = await queue.ClaimBatchAsync(10);
            Assert.Equal(
                new[] { MemoryEditAction.Remember, MemoryEditAction.Revise, MemoryEditAction.Forget },
                claims.Select(claim => claim.Action));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task QueueClaimsDeterministicEarliestScopeAndGuardsWholeBatchTransitions()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-transitions-{Guid.NewGuid():N}", "Memory Transitions"));
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agentA, "agent-a");
            await InsertAgent(connectionString, owner.Id, agentB, "agent-b");
            var queue = new MemoryEditQueue(connectionString);
            var laterScope = await queue.EnqueueAsync(owner.Id, agentA, MemoryEditAction.Remember, "a-one");
            var earlyOne = await queue.EnqueueAsync(owner.Id, agentB, MemoryEditAction.Remember, "b-one");
            var earlyTwo = await queue.EnqueueAsync(owner.Id, agentB, MemoryEditAction.Remember, "b-two");
            await SetCreatedAt(connectionString, laterScope.Id, new DateTime(2026, 1, 1, 0, 0, 3, DateTimeKind.Utc));
            await SetCreatedAt(connectionString, earlyOne.Id, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
            await SetCreatedAt(connectionString, earlyTwo.Id, new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc));

            var claims = await queue.ClaimBatchAsync(10);
            Assert.Equal(new[] { earlyOne.Id, earlyTwo.Id }, claims.Select(item => item.Id));
            Assert.All(claims, item => Assert.Equal(agentB, item.AgentId));
            Assert.Single(claims.Select(item => item.LeaseId).Distinct());

            var stale = claims.Select(item => item with { LeaseId = Guid.NewGuid() }).ToArray();
            Assert.False(await queue.RetryOrFailBatchAsync(stale, "stale", MemoryCuratorWorker.MaxAttempts));
            Assert.Equal(2L, await CandidateCount(connectionString,
                claims.Select(item => item.Id).ToArray(), "processing"));
            Assert.True(await queue.RetryOrFailBatchAsync(claims, "retry", MemoryCuratorWorker.MaxAttempts));
            Assert.False(await queue.RetryOrFailBatchAsync(claims, "replay", MemoryCuratorWorker.MaxAttempts));
            await MakeAvailable(connectionString, claims.Select(item => item.Id).ToArray());

            // A request that has failed is claimed alone, as the ordered head; the one behind it waits its turn.
            var retryClaims = await queue.ClaimBatchAsync(10);
            Assert.Equal(new[] { earlyOne.Id }, retryClaims.Select(item => item.Id));
            Assert.False(await queue.ReleaseBatchAsync(
                retryClaims.Select(item => item with { LeaseId = Guid.NewGuid() }).ToArray()));
            Assert.True(await queue.ReleaseBatchAsync(retryClaims));
            var failClaims = await queue.ClaimBatchAsync(10);
            Assert.Equal(new[] { earlyOne.Id }, failClaims.Select(item => item.Id));
            Assert.True(await queue.FailBatchAsync(failClaims, "terminal"));
            Assert.False(await queue.FailBatchAsync(failClaims, "replay"));
            Assert.Equal(1L, await CandidateCount(connectionString, [earlyOne.Id], "failed"));
            Assert.Equal(1L, await CandidateCount(connectionString, [earlyTwo.Id], "pending"));
            Assert.Equal(new[] { earlyTwo.Id }, (await queue.ClaimBatchAsync(10)).Select(item => item.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task QueueReclaimsStaleWorkOnlyInsideTheSelectedScope()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-reclaim-scope-{Guid.NewGuid():N}", "Memory Reclaim Scope"));
        var selectedAgent = Guid.NewGuid();
        var unrelatedAgent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, selectedAgent, "selected-agent");
            await InsertAgent(connectionString, owner.Id, unrelatedAgent, "unrelated-agent");
            var queue = new MemoryEditQueue(connectionString);
            var selected = await queue.EnqueueAsync(
                owner.Id, selectedAgent, MemoryEditAction.Remember, "selected scope");
            var unrelated = await queue.EnqueueAsync(
                owner.Id, unrelatedAgent, MemoryEditAction.Remember, "unrelated stale scope");
            await SetCreatedAt(connectionString, selected.Id,
                new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var stale = new NpgsqlCommand("""
                    UPDATE memory_write_candidates
                    SET status = 'processing', lease_id = gen_random_uuid(),
                        locked_at = clock_timestamp() - interval '31 minutes'
                    WHERE id = @id;
                    """, connection);
                stale.Parameters.AddWithValue("id", unrelated.Id);
                Assert.Equal(1, await stale.ExecuteNonQueryAsync());
            }

            var claims = await queue.ClaimBatchAsync(10);

            Assert.Equal(selected.Id, Assert.Single(claims).Id);
            Assert.Equal(selectedAgent, claims[0].AgentId);
            Assert.Equal(1L, await CandidateCount(connectionString, [unrelated.Id], "processing"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task<long> CandidateCount(
        string connectionString, Guid[] ids, string? status = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM memory_write_candidates WHERE id = ANY(@ids)" +
            (status is null ? ";" : " AND status = @status;"), connection);
        command.Parameters.AddWithValue("ids", ids);
        if (status is not null) command.Parameters.AddWithValue("status", status);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CandidateCountByScopeContent(
        string connectionString, Guid ownerId, Guid agentId, string content)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*)
            FROM memory_write_candidates
            WHERE owner_user_id = @owner AND agent_id = @agent AND content = @content;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("content", content);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CandidateCountByOwner(string connectionString, Guid ownerId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM memory_write_candidates WHERE owner_user_id = @owner " +
            "AND status IN ('pending', 'processing');", connection);
        command.Parameters.AddWithValue("owner", ownerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<Guid[]> CandidateIds(
        string connectionString, Guid ownerId, Guid agentId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT id FROM memory_write_candidates
            WHERE owner_user_id = @owner AND agent_id = @agent ORDER BY id;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids.ToArray();
    }

    internal static MemoryCuratorWorker CreateWorker(
        MemoryEditQueue queue,
        MemoryWikiStore store,
        Guid ownerId,
        HttpMessageHandler handler, int maxAdmittedRequests = 5, bool fixtureAnswersMeasurement = true,
        string providerType = ProviderTypes.Vllm, BackgroundProviderLoadGate? loadGate = null,
        Func<TensorFoldProviderAdapter, IProviderPlugin>? decorateTensorFold = null, OwnerWorkFence? ownerWork = null)
    {
        var provider = new ProviderConfig(
            Guid.NewGuid(), ownerId, "Curator", providerType,
            new Uri("http://provider.invalid/"), "test-model", TimeSpan.FromSeconds(5), true, 0,
            ConfigurationJson: providerType == ProviderTypes.Vllm
                ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);
        // Without the fixture, the supplied handler also owns metadata/tokenize.
        var factory = new HttpClientFactory(fixtureAnswersMeasurement
            ? new CuratorAdmissionHandler { InnerHandler = handler, MaxAdmittedRequests = maxAdmittedRequests }
            : handler);
        var contextService = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var statusProbe = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var tensorFold = new TensorFoldProviderAdapter(new TensorFoldContextService(contextService,
            ThinkingTestConfiguration.UnavailableMetadata()), statusProbe, transport, new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var adapters = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(contextService, statusProbe, transport, embeddings, new LlamaCppRerankTransport(factory)),
            new VllmProviderAdapter(contextService, statusProbe, transport, embeddings, new LlamaCppRerankTransport(factory)),
            decorateTensorFold?.Invoke(tensorFold) ?? tensorFold]);
        var registry = new StaticProviderRegistryReader(provider);
        var maintenanceStore = new MemoryMaintenanceStore(PostgreSqlFactAttribute.ConnectionString!, MaintenanceTestClock.Shared);
        var maintenance = new MemoryMaintenanceCoordinator(
            maintenanceStore, registry, adapters,
            NullLogger<MemoryMaintenanceCoordinator>.Instance, loadGate: loadGate);
        return new MemoryCuratorWorker(
            queue, store,
            new MemoryStore(PostgreSqlFactAttribute.ConnectionString!, registry, adapters),
            registry, adapters,
            new DatabaseInitializationReadiness(), maintenance,
            NullLogger<MemoryCuratorWorker>.Instance, loadGate: loadGate, ownerWork: ownerWork);
    }

    // An account disabled after its batch was claimed is refused at the fence before anything runs. That is the account's
    // state, not a provider failure: the batch waits with no attempt charged, no error and no provider request.
    [PostgreSqlFact]
    public async Task ABatchWhoseAccountLostItsAuthorityAfterTheClaimIsDeferredWithoutAnAttempt()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-refused-{Guid.NewGuid():N}", "Memory Worker Refused"));
        var agent = Guid.NewGuid();
        var trigger = $"test_disable_on_claim_{Guid.NewGuid():N}";
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "refused");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "A durable fact.");
            // The claim's own commit disables the account: the worker chose it while active and enters the fence after.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($$"""
                    CREATE FUNCTION {{trigger}}() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
                    BEGIN UPDATE users SET state='disabled' WHERE id=NEW.owner_user_id; RETURN NEW; END $$;
                    CREATE TRIGGER {{trigger}} AFTER UPDATE OF lease_id ON memory_write_candidates FOR EACH ROW
                        WHEN (NEW.lease_id IS NOT NULL AND NEW.owner_user_id='{{owner.Id}}') EXECUTE FUNCTION {{trigger}}();
                    """, connection);
                await command.ExecuteNonQueryAsync();
            }
            var requests = 0;
            var handler = new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                throw new InvalidOperationException("A refused batch must reach no provider.");
            });
            var fence = new OwnerWorkFence(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build());

            Assert.Equal(0, await CreateWorker(queue, store, owner.Id, handler, ownerWork: fence).ProcessAvailableAsync());

            Assert.Equal(0, Volatile.Read(ref requests));
            await using var check = new NpgsqlConnection(connectionString);
            await check.OpenAsync();
            await using var read = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status='pending' AND attempts=0 AND lease_id IS NULL AND last_error IS NULL
                    AND available_at > clock_timestamp()), count(*)
                FROM memory_write_candidates WHERE owner_user_id=@owner;
                """, check);
            read.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }
        finally
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"DROP TRIGGER IF EXISTS {trigger} ON memory_write_candidates; DROP FUNCTION IF EXISTS {trigger}();", connection);
                await command.ExecuteNonQueryAsync();
            }
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // A disablement while the curator's provider call is in flight cancels it through the fence. That is the account's state,
    // as a refusal before the start is, not a provider timeout: the batch waits with no attempt charged and no error, so a
    // disable during the curation window cannot push an explicit edit towards terminal failure.
    [PostgreSqlFact]
    public async Task ABatchCancelledByItsFenceWhileCuratingIsDeferredWithoutAnAttempt()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-fenced-{Guid.NewGuid():N}", "Memory Worker Fenced"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "fenced");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "A durable fact.");
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new DelegateHandler(async (_, token) =>
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("The held provider request must end by cancellation.");
            });
            var fence = new OwnerWorkFence(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build());

            var sweep = CreateWorker(queue, store, owner.Id, handler, ownerWork: fence).ProcessAvailableAsync();
            await held.Task.WaitAsync(TestContext.Current.CancellationToken);
            fence.Cancel(owner.Id);
            Assert.Equal(0, await sweep);

            await using var check = new NpgsqlConnection(connectionString);
            await check.OpenAsync();
            await using var read = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status='pending' AND attempts=0 AND lease_id IS NULL AND last_error IS NULL
                    AND available_at > clock_timestamp()), count(*)
                FROM memory_write_candidates WHERE owner_user_id=@owner;
                """, check);
            read.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // The gate admits a claimed batch once (here at its deferral bound); the
    // admission-size retry of its smaller part is that same work, not a new check.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TensorFoldAdmissionRetryOfAnAdmittedBatchIsNotGatedAgain(bool allowReplacement)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-load-retry-{Guid.NewGuid():N}", "Memory Worker Load Retry"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "load-retry");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var action = allowReplacement ? MemoryEditAction.Revise : MemoryEditAction.Remember;
            await queue.EnqueueAsync(owner.Id, agent, action, "The first durable fact.");
            await queue.EnqueueAsync(owner.Id, agent, action, "The second durable fact.");
            var completions = 0;
            var handler = new DelegateHandler(async (request, cancellationToken) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/v1/models") return JsonResponse("{\"data\":[{\"id\":\"test-model\"}]}");
                if (path == "/health") return JsonResponse("{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":32768}");
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                using var source = JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                Assert.Equal(allowReplacement ? "revision" : "additions_only", source.RootElement.GetProperty("editMode").GetString());
                Assert.Equal((allowReplacement ? MemoryCompletionSchemas.Curator : MemoryCompletionSchemas.AdditiveCurator).Name,
                    json.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("name").GetString());
                MemoryCuratorWorkerTests.AssertScopedOutcomeIdentities(json.RootElement, source.RootElement);
                if (path == "/v1/tokenize")
                    return JsonResponse("{\"harness_tokenizer_version\":1,\"model\":\"test-model\",\"context_length\":32768,\"count\":"
                        + (source.RootElement.GetProperty("editRequests").GetArrayLength() > 1 ? 32768 : 100) + "}");
                Assert.Equal("/v1/chat/completions", path);
                Assert.Equal("background", json.RootElement.GetProperty("priority").GetString());
                completions++;
                return CuratorResponse(new
                {
                    operations = new[]
                    {
                        new
                        {
                            action = "upsert", path = "facts/first", title = "First fact", markdown = "The first durable fact."
                        }
                    },
                    suppressMemoryIds = Array.Empty<string>()
                }, source.RootElement);
            });
            var clock = new TensorFoldServerStatsTests.ManualClock();
            var stats = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(
                """{"schema_version":1,"load":{"requests_running":1,"requests_waiting":0}}"""));
            var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(stats,
                NullLogger<TensorFoldServerStatsReader>.Instance, clock), NullLogger<BackgroundProviderLoadGate>.Instance, clock);
            var sameServer = TensorFoldContextServiceTests.Provider("http://provider.invalid/");
            for (var minute = 0; minute < 10; minute++)
            {
                Assert.False(await gate.TryAdmitAsync(sameServer, BackgroundProviderWorkload.MemoryCuration,
                    TestContext.Current.CancellationToken));
                clock.Advance(TimeSpan.FromMinutes(1));
            }

            Assert.Equal(1, await CreateWorker(queue, store, owner.Id, handler, fixtureAnswersMeasurement: false,
                providerType: ProviderTypes.TensorFold, loadGate: gate).ProcessAvailableAsync());

            Assert.Equal(1, completions);
            Assert.NotNull(await store.GetAsync(owner.Id, agent, "facts/first"));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status='curated'),
                    count(*) FILTER (WHERE status='pending' AND attempts=0 AND available_at > clock_timestamp())
                FROM memory_write_candidates WHERE owner_user_id=@owner;
                """, connection);
            command.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // While TensorFold reports load, the claimed batch returns to pending for a
    // later recheck: no provider request, attempt, error or outcome, and the sweep
    // stops instead of claiming and deferring every other batch.
    [PostgreSqlFact]
    public async Task TensorFoldLoadDefersACuratorBatchWithoutAnAttemptOrError()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-load-{Guid.NewGuid():N}", "Memory Worker Load"));
        var agents = new[] { Guid.NewGuid(), Guid.NewGuid() };
        try
        {
            foreach (var agent in agents) await InsertAgent(connectionString, owner.Id, agent, $"load-{agent:N}");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            foreach (var agent in agents) await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "candidate");
            var handler = new DelegateHandler((request, _) =>
                throw new InvalidOperationException($"No provider request is expected: {request.RequestUri}"));
            var clock = new TensorFoldServerStatsTests.ManualClock();
            var stats = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(
                """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_running":4,"requests_waiting":0}}"""));
            var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(stats,
                NullLogger<TensorFoldServerStatsReader>.Instance, clock), NullLogger<BackgroundProviderLoadGate>.Instance, clock);

            Assert.Equal(0, await CreateWorker(queue, store, owner.Id, handler,
                providerType: ProviderTypes.TensorFold, loadGate: gate).ProcessAvailableAsync());

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status='pending' AND attempts=0 AND unavailable_attempts=0
                        AND last_error IS NULL AND lease_id IS NULL AND locked_at IS NULL
                        AND available_at > clock_timestamp() + interval '20 seconds'),
                    count(*) FILTER (WHERE status='pending' AND available_at <= clock_timestamp()),
                    count(*)
                FROM memory_write_candidates WHERE owner_user_id=@owner;
                """, connection);
            command.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
            Assert.Equal(2L, reader.GetInt64(2));
            Assert.Equal(["/v1/stats"], stats.Paths);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // The same on a llama.cpp server whose only slot a person's request holds. The admitted batch's own request then holds the
    // slot against other jobs until it is answered.
    [PostgreSqlFact]
    public async Task AFullLlamaCppServerDefersACuratorBatchWithoutAnAttempt()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"memory-worker-slots-{Guid.NewGuid():N}", "Memory Worker Slots"));
        var agent = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, owner.Id, agent, "slots");
            var store = new MemoryWikiStore(connectionString);
            var queue = new MemoryEditQueue(connectionString);
            var candidate = await queue.EnqueueAsync(owner.Id, agent, MemoryEditAction.Remember, "A durable fact.");
            var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var (places, _) = new RunProviderPlacesTests.Servers { Slots = 1 }.Places(clock);
            var gate = RunProviderPlacesTests.Gate(clock, null, places);
            var provider = TensorFoldContextServiceTests.Provider("http://provider.invalid/") with { Type = ProviderTypes.LlamaCpp };
            var others = new List<bool>();
            var worker = CreateWorker(queue, store, owner.Id, new DelegateHandler(async (request, cancellationToken) =>
            {
                switch (request.RequestUri!.AbsolutePath)
                {
                    case "/props": return JsonResponse("""{"default_generation_settings":{"n_ctx":32768},"chat_template_caps":{"supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}""");
                    case "/v1/models": return JsonResponse("""{"data":[{"id":"test-model","n_ctx":32768}],"models":[{"name":"test-model","capabilities":["completion"]}]}""");
                    case "/apply-template": return JsonResponse("""{"prompt":"rendered"}""");
                    case "/tokenize": return JsonResponse("""{"tokens":[1]}""");
                }
                others.Add(await gate.TryAdmitAsync(provider, BackgroundProviderWorkload.SkillLearning, cancellationToken));
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                using var source = JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                return CuratorResponse(new { operations = Array.Empty<object>(), suppressMemoryIds = Array.Empty<string>() }, source.RootElement);
            }), fixtureAnswersMeasurement: false, providerType: ProviderTypes.LlamaCpp, loadGate: gate);

            using var person = places.Take(provider, subagent: false);
            using (await person.EnterAsync(token)) Assert.Equal(0, await worker.ProcessAvailableAsync(token));
            Assert.Empty(others);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand("""
                    SELECT status='pending' AND attempts=0 AND unavailable_attempts=0 AND last_error IS NULL AND lease_id IS NULL
                    FROM memory_write_candidates WHERE id=@id;
                    """, connection);
                command.Parameters.AddWithValue("id", candidate.Id);
                Assert.Equal(true, await command.ExecuteScalarAsync(token));
            }

            await MakeAvailable(connectionString, [candidate.Id]);
            Assert.Equal(1, await worker.ProcessAvailableAsync(token));
            Assert.Equal([false], others);
            Assert.True(await gate.TryAdmitAsync(provider, BackgroundProviderWorkload.SkillLearning, token));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static HttpResponseMessage CuratorResponse(object decision, JsonElement source, string[]? represented = null)
    {
        var value = JsonSerializer.SerializeToElement(decision);
        var additionsOnly = source.GetProperty("editRequests").EnumerateArray().All(edit => edit.GetProperty("action").GetString() is "remember" or "nominate");
        Assert.Equal(additionsOnly ? "additions_only" : "revision", source.GetProperty("editMode").GetString());
        var operations = value.GetProperty("operations").EnumerateArray().Select(operation =>
        {
            var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(operation.GetRawText())!;
            if (additionsOnly && operation.GetProperty("action").GetString() == "upsert"
                && !source.GetProperty("existingPages").EnumerateArray().Any(page => page.GetProperty("path").GetString() == operation.GetProperty("path").GetString()))
                fields["action"] = JsonSerializer.SerializeToElement("create");
            return fields;
        }).ToArray();
        var destinations = operations.Where(op => op["action"].GetString() is "upsert" or "create" or "append")
            .Select(op => op["path"].GetString()!).ToArray();
        var changed = value.GetProperty("operations").GetArrayLength() > 0 || value.GetProperty("suppressMemoryIds").GetArrayLength() > 0;
        return CuratorResponse(new
        {
            operations,
            suppressMemoryIds = value.GetProperty("suppressMemoryIds"),
            loadPageIds = Array.Empty<string>(),
            outcomes = source.GetProperty("editRequests").EnumerateArray().Select(edit => new
            {
                requestId = edit.GetProperty("id").GetString(),
                status = represented is not null ? "already_represented" : edit.GetProperty("action").GetString() is "remember" or "nominate" && destinations.Length == 0
                    ? "not_retained" : changed ? "applied" : "not_retained",
                reason = represented is not null ? "The complete supplied page already represents the fixture fact."
                    : changed && (edit.GetProperty("action").GetString() is not ("remember" or "nominate") || destinations.Length > 0)
                        ? "The fixture decision applies the supplied request."
                        : "The fixture candidate is transient or superseded by the later explicit request.",
                pagePaths = represented ?? (edit.GetProperty("action").GetString() is "remember" or "nominate" ? destinations : Array.Empty<string>())
            }).ToArray()
        });
    }

    private static HttpResponseMessage CuratorResponse(object decision)
    {
        var content = JsonSerializer.Serialize(new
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
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
            }
        };
    }

    private sealed class CuratorAdmissionHandler : DelegatingHandler
    {
        internal int MaxAdmittedRequests { get; init; } = 5;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models")
                return JsonResponse("{\"data\":[{\"id\":\"test-model\",\"max_model_len\":32768}]}");
            if (path == "/tokenize")
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                using var context = JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                return JsonResponse(context.RootElement.GetProperty("editRequests").GetArrayLength() > MaxAdmittedRequests
                    ? "{\"count\":32768}" : "{\"count\":100}");
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
        }
    };

    private static async Task SetAttempts(string connectionString, Guid[] ids, int attempts)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE memory_write_candidates SET attempts = @attempts WHERE id = ANY(@ids);", connection);
        command.Parameters.AddWithValue("attempts", attempts);
        command.Parameters.AddWithValue("ids", ids);
        Assert.Equal(ids.Length, await command.ExecuteNonQueryAsync());
    }

    private static async Task ReplaceLease(
        string connectionString,
        Guid id,
        Guid replacementLease,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE memory_write_candidates
            SET lease_id = @lease_id, locked_at = clock_timestamp(), updated_at = clock_timestamp()
            WHERE id = @id AND status = 'processing';
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease_id", replacementLease);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
    }

    private static async Task AssertCandidateState(
        string connectionString,
        Guid[] ids,
        string expectedStatus,
        int expectedAttempts,
        string expectedError)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT status, attempts, lease_id IS NULL, last_error
            FROM memory_write_candidates
            WHERE id = ANY(@ids)
            ORDER BY id;
            """, connection);
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync();
        var count = 0;
        while (await reader.ReadAsync())
        {
            count++;
            Assert.Equal(expectedStatus, reader.GetString(0));
            Assert.Equal(expectedAttempts, reader.GetInt32(1));
            Assert.True(reader.GetBoolean(2));
            Assert.Equal(expectedError, reader.GetString(3));
        }
        Assert.Equal(ids.Length, count);
    }

    private static async Task SetCreatedAt(string connectionString, Guid id, DateTime createdAt)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE memory_write_candidates SET created_at = @created_at, available_at = @created_at, updated_at = @created_at WHERE id = @id;",
            connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("created_at", createdAt);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task MakeAvailable(string connectionString, Guid[] ids)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE memory_write_candidates SET available_at = clock_timestamp() - interval '1 second' WHERE id = ANY(@ids);",
            connection);
        command.Parameters.AddWithValue("ids", ids);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertAgent(string connectionString, Guid ownerId, Guid agentId, string name)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@id, @owner, @name, 'prompt');
            """, connection);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("name", name);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private sealed class StaticProviderRegistryReader(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);
    }

    private sealed class HttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => response(request, cancellationToken);
    }
}
