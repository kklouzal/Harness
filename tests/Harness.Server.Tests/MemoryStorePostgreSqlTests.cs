using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryStorePostgreSqlTests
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
            Assert.Equal(memory.Content, handler.Inputs[^1]);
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
    public async Task DefaultProviderIdentityChange_QueuesOnlyOwnerMemory_AndExcludesItUntilRegenerated()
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
            Assert.True(await fixture.JobExistsAsync(sourceId));
            Assert.False(await fixture.JobExistsAsync(otherSourceId));
            Assert.Empty(await replacementStore.SearchAsync(
                fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None));
            Assert.Equal(1, replacementHandler.CallCount);

            await fixture.PrioritizeJobsAsync(sourceId);
            Assert.True(await replacementStore.ProcessNextIndexJobAsync(CancellationToken.None));
            var regenerated = await fixture.ReadMemoryMetadataAsync(sourceId);
            Assert.NotEqual(original.Provider, regenerated.Provider);
            Assert.Equal(replacementProviderId.ToString("D"), regenerated.Provider);
            Assert.Single(await replacementStore.SearchAsync(
                fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None));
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
    public async Task RetiredVectorKeepsItsNeutralIdAndRebuildsAttachmentProjectionForGet()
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

            await fixture.RetireMemoryAsync(sourceId, memoryId);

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
            var queue = new MemoryEditQueue(PostgreSqlFactAttribute.ConnectionString!);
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

            var queue = new MemoryEditQueue(PostgreSqlFactAttribute.ConnectionString!);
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
            await using var replacement = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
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
                await using var monitor = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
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
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT last_error,locked_at,lease_id,attempts FROM memory_index_jobs WHERE source_message_id=@source;
            """, connection);
        command.Parameters.AddWithValue("source", source);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.True(TextBounds.IsPersistable(reader.GetString(0)));
        Assert.Equal("llama.cpp embeddings are unavailable.", reader.GetString(0));
        Assert.DoesNotContain("provider failed", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
        Assert.True(reader.IsDBNull(2));
        Assert.Equal(1, reader.GetInt32(3));
    }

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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var input = document.RootElement.GetProperty("input").GetString()!;
            Inputs.Add(input);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    data = new[] { new { index = 0, embedding = embedding(input) } }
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
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var ownerA = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"memory-a-{Guid.NewGuid():N}", "Memory A"));
            var ownerB = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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

        internal MemoryStore Store(HttpMessageHandler handler)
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
                new LlamaCppProviderAdapter(context, status, transport, embeddings),
                new VllmProviderAdapter(context, status, transport, embeddings)]);
            return new MemoryStore(
                configuration,
                new ProviderRegistryStore(configuration),
                catalog);
        }

        internal async Task<Guid> ReplaceDefaultEmbeddingProviderAsync()
        {
            var providerId = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO providers (
                    id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order, embedding_dimensions)
                SELECT @id, owner_user_id, 'Replacement embeddings', type, base_url, model,
                       request_timeout_seconds, TRUE, display_order + 100, embedding_dimensions
                FROM providers
                WHERE id = (SELECT default_embedding_provider_id FROM provider_defaults WHERE owner_user_id = @owner_id);
                UPDATE provider_defaults
                SET default_embedding_provider_id = @id
                WHERE owner_user_id = @owner_id;
                """, command =>
            {
                command.Parameters.AddWithValue("id", providerId);
                command.Parameters.AddWithValue("owner_id", OwnerA);
            });
            return providerId;
        }

        internal Task UpdateDefaultEmbeddingProviderAsync(string model, int dimensions) => ExecuteAsync("""
            UPDATE providers p
            SET model = @model, embedding_dimensions = @dimensions
            FROM provider_defaults d
            WHERE d.owner_user_id = @owner_id
              AND p.id = d.default_embedding_provider_id
              AND p.owner_user_id = d.owner_user_id
            """, command =>
        {
            command.Parameters.AddWithValue("owner_id", OwnerA);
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

        internal Task RetireMemoryAsync(Guid sourceId, Guid memoryId) => ExecuteAsync("""
            INSERT INTO memory_index_retirements (
                source_message_id, owner_user_id, agent_id, memory_id, reason)
            VALUES (@source, @owner, @agent, @memory, 'dreamed_and_consolidated');
            DELETE FROM memory_index_jobs WHERE source_message_id=@source;
            DELETE FROM agent_memories WHERE source_message_id=@source;
            """, command =>
        {
            command.Parameters.AddWithValue("source", sourceId);
            command.Parameters.AddWithValue("owner", OwnerA);
            command.Parameters.AddWithValue("agent", AgentA);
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

        private Task InsertConversationRowAsync(Guid ownerId, Guid agentId, Guid conversationId, string title) => ExecuteAsync(
            "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner_id, @agent_id, @title)",
            command =>
            {
                command.Parameters.AddWithValue("id", conversationId);
                command.Parameters.AddWithValue("owner_id", ownerId);
                command.Parameters.AddWithValue("agent_id", agentId);
                command.Parameters.AddWithValue("title", title);
            });

        private async Task ExecuteAsync(string sql, Action<NpgsqlCommand> parameters)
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
}
