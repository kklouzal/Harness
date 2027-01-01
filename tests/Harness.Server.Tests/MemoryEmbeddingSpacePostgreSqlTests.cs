using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryStorePostgreSqlTests
{
    // EmbeddingGemma's document prefix for a document without a title (EmbeddingTaskFormats defaults).
    private const string DocumentPrefix = "title: none | text: ";

    private static async Task IndexAsync(Fixture fixture, MemoryStore store, Guid sourceId)
    {
        await fixture.PrioritizeJobsAsync(sourceId);
        Assert.True(await store.ProcessNextIndexJobAsync(CancellationToken.None));
    }

    private static EmbeddingSpaceGuard SpaceGuard(HttpMessageHandler handler, int ownersPerPass = 100, TimeProvider? clock = null)
    {
        var factory = new Factory(handler);
        var context = new OpenAiCompatibleContextService(factory);
        var status = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory);
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var catalog = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(context, status, transport, embeddings, new LlamaCppRerankTransport(factory)),
            new VllmProviderAdapter(context, status, transport, embeddings, new LlamaCppRerankTransport(factory))]);
        return new EmbeddingSpaceGuard(InstanceScope.ConnectionString!, catalog,
            NullLogger<EmbeddingSpaceGuard>.Instance, clock ?? TimeProvider.System)
        { OwnersPerPass = ownersPerPass };
    }

    private static async Task<(int Generation, int Dimensions, string? ConfiguredDimensions)> ReadEmbeddingSpaceAsync(Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT p.embedding_space_generation, p.embedding_dimensions, p.configuration->>'embeddingDimensions'
            FROM provider_defaults d JOIN providers p ON p.id=d.default_embedding_provider_id
            WHERE d.owner_user_id IS NULL
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static async Task<(string? Kind, string? Code, bool Quarantined)> ReadIndexFailureAsync(Guid sourceId)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT failure_kind, failure_code, quarantined_at IS NOT NULL FROM memory_index_jobs WHERE source_message_id=@id",
            connection);
        command.Parameters.AddWithValue("id", sourceId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2));
    }

    private static async Task AssertFingerprintFormulasAgreeAsync(Guid owner, int generation = 1)
    {
        var configuration = PostgresTestSupport.Configuration(InstanceScope.ConnectionString!, "ignored", "Ignored");
        var provider = Assert.IsType<ProviderConfig>(
            await new ProviderRegistryStore(configuration).GetDefaultEmbeddingAsync(owner, CancellationToken.None));
        Assert.Equal(generation, provider.EmbeddingSpaceGeneration);
        Assert.Equal(EmbeddingIndexProfile.Fingerprint(provider), (byte[])(await QueryAsync(
            "SELECT harness_embedding_profile_fingerprint(p) FROM provider_defaults d JOIN providers p ON p.id=d.default_embedding_provider_id WHERE d.owner_user_id IS NULL",
            owner))!);
    }

    private static async Task<object?> QueryAsync(string sql, Guid owner)
    {
        await using var connection = new NpgsqlConnection(InstanceScope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, owner);
        return await command.ExecuteScalarAsync();
    }

    /// <summary>One of MemoryStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryEmbeddingSpacePostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task UnchangedServedSpaceKeepsGenerationAndVectors()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [1, 0, 0]);
            var store = fixture.Store(handler);
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "steady alpha");
            await IndexAsync(fixture, store, source);

            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.False(await fixture.JobExistsAsync(source));
            Assert.Equal(await fixture.ReadMemoryIdAsync(source),
                Assert.Single(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None)).Id);
        }

        // Each sample is compared with its own stored vector, and the samples of a pass are one request.
        [PostgreSqlFact]
        public async Task ThreeSamplesAreOneRequest()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(text => text.EndsWith("alpha", StringComparison.Ordinal) ? [1, 0, 0]
                : text.EndsWith("beta", StringComparison.Ordinal) ? [0, 1, 0] : [0, 0, 1]);
            var store = fixture.Store(handler);
            foreach (var text in new[] { "alpha", "beta", "gamma", "delta" })
                await IndexAsync(fixture, store, await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", text));
            var (calls, inputs) = (handler.CallCount, handler.Inputs.Count);

            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal(calls + 1, handler.CallCount);
            Assert.Equal(["beta", "delta", "gamma"], handler.Inputs.Skip(inputs).Select(input => input[DocumentPrefix.Length..]).Order());
            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
        }

        // The index worker waits for the pass: a server that hangs holds it for a minute, or the provider's timeout when shorter.
        [PostgreSqlTheory]
        [InlineData(900, 60)]
        [InlineData(20, 20)]
        public async Task AServerThatNeverAnswersEndsThePassWithinAMinute(int requestTimeout, int expected)
        {
            await using var fixture = await Fixture.CreateAsync();
            await IndexAsync(fixture, fixture.Store(new EmbeddingHandler(_ => [1, 0, 0])),
                await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "waiting alpha"));
            await QueryAsync($"""
                UPDATE providers p SET request_timeout_seconds={requestTimeout}
                FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id
                """, fixture.OwnerA);
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var guard = SpaceGuard(new ResponseHandler(async (_, token) =>
            {
                asked.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("The request was not cancelled.");
            }), clock: clock);

            var pass = guard.VerifyAsync(CancellationToken.None, fixture.OwnerA);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(15));
            clock.Advance(TimeSpan.FromSeconds(expected - 1));
            await Task.Delay(100);
            Assert.False(pass.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.Equal(0, await pass.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            Assert.Equal(EmbeddingSpaceGuard.VerificationInterval - TimeSpan.FromSeconds(expected), guard.UntilDue);
        }

        [PostgreSqlFact]
        public async Task SameWidthModelSwapBehindUnchangedRecordRebuildsEveryVector()
        {
            await using var fixture = await Fixture.CreateAsync();
            var space = 0;
            var handler = new EmbeddingHandler(_ => space == 0 ? [1, 0, 0] : [0, 1, 0]);
            var store = fixture.Store(handler);
            var first = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "first source");
            var second = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "assistant", "second source");
            await IndexAsync(fixture, store, first);
            await IndexAsync(fixture, store, second);

            space = 1;
            Assert.Equal(1, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal((1, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            await AssertFingerprintFormulasAgreeAsync(fixture.OwnerA);
            // The old-space vectors are no longer current: both sources are queued and hidden from recall.
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.True(await fixture.JobExistsAsync(first));
            Assert.True(await fixture.JobExistsAsync(second));
            Assert.Empty(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "source", 10, CancellationToken.None));

            await IndexAsync(fixture, store, first);
            await IndexAsync(fixture, store, second);
            var found = await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "source", 10, CancellationToken.None);
            Assert.Equal(new[] { await fixture.ReadMemoryIdAsync(first), await fixture.ReadMemoryIdAsync(second) }.Order(),
                found.Select(result => result.Id).Order());
            Assert.All(found, result => Assert.Equal(1, result.SemanticScore, 6));
            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));
        }

        // A memory stored as several windows has a first vector that covers only part of
        // its input, so a fresh embedding (at whatever context size the server now has)
        // is not comparable with it: such a memory is never similarity evidence.
        [PostgreSqlFact]
        public async Task MultiWindowMemoriesAreNotSpaceEvidence()
        {
            await using var fixture = await Fixture.CreateAsync();
            var space = 0;
            var handler = new EmbeddingHandler(_ => space == 0 ? [1, 0, 0] : [0, 1, 0]);
            var store = fixture.Store(handler);
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "split source");
            await IndexAsync(fixture, store, source);
            await using (var connection = new NpgsqlConnection(InstanceScope.ConnectionString))
            {
                await connection.OpenAsync();
                await using var chunk = new NpgsqlCommand("""
                    INSERT INTO agent_memory_embedding_chunks(source_message_id,owner_user_id,agent_id,provider_fingerprint,dimensions,ordinal,embedding)
                    SELECT source_message_id,owner_user_id,agent_id,embedding_provider_fingerprint,embedding_dimensions,1,'[1,0,0]'::public.vector
                    FROM agent_memories WHERE source_message_id=@source
                    """, connection);
                chunk.Parameters.AddWithValue("source", source);
                Assert.Equal(1, await chunk.ExecuteNonQueryAsync());
            }

            space = 1;
            var indexed = handler.Inputs.Count;
            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));
            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            // Only the space probe was embedded; the split memory was not sampled.
            // The probe is embedded as a document, as stored vectors are (EmbeddingTaskFormats).
            Assert.Equal([DocumentPrefix + EmbeddingSpaceGuard.ProbeInput], handler.Inputs.Skip(indexed));
        }

        [PostgreSqlFact]
        public async Task TimeoutChangeKeepsVectors()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [1, 0, 0]);
            var store = fixture.Store(handler);
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "steady timeout");
            await IndexAsync(fixture, store, source);
            var memory = await fixture.ReadMemoryIdAsync(source);

            // The request timeout cannot change a vector: the index stays current.
            await QueryAsync("""
                UPDATE providers p SET request_timeout_seconds=p.request_timeout_seconds+7
                FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id
                """, fixture.OwnerA);
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.False(await fixture.JobExistsAsync(source));
            Assert.Equal(memory, Assert.Single(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "timeout", 10, CancellationToken.None)).Id);
        }

        [PostgreSqlFact]
        public async Task ServedWidthChangeAdoptsDimensionsAndRecoversQuarantinedSources()
        {
            await using var fixture = await Fixture.CreateAsync();
            var width = 3;
            var handler = new EmbeddingHandler(_ => width == 3 ? [1, 0, 0] : [0, 1, 0, 0]);
            var store = fixture.Store(handler);
            var indexed = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "indexed before");
            await IndexAsync(fixture, store, indexed);

            width = 4;
            var rejected = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "arrived after");
            await IndexAsync(fixture, store, rejected);
            Assert.Equal(("configuration", "dimension_mismatch", true), await ReadIndexFailureAsync(rejected));
            Assert.True(store.TakeEmbeddingSpaceVerificationRequest());
            Assert.False(store.TakeEmbeddingSpaceVerificationRequest());

            Assert.Equal(1, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal((1, 4, "4"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            await AssertFingerprintFormulasAgreeAsync(fixture.OwnerA);
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.Equal((null, null, false), await ReadIndexFailureAsync(rejected));
            Assert.True(await fixture.JobExistsAsync(indexed));
            await IndexAsync(fixture, store, indexed);
            await IndexAsync(fixture, store, rejected);
            Assert.Equal(4, (await fixture.ReadMemoryMetadataAsync(indexed)).Dimensions);
            Assert.Equal(4, (await fixture.ReadMemoryMetadataAsync(rejected)).Dimensions);
            Assert.Equal(2, (await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "after", 10, CancellationToken.None)).Count);
        }

        // Nobody types the dimensions: a default whose server could not be asked when it was saved is asked at the first use.
        [PostgreSqlFact]
        public async Task UnknownDimensionsAreFoundAtTheFirstUseAndTheWaitingSourcesAreIndexed()
        {
            await using var fixture = await Fixture.CreateAsync();
            await QueryAsync("""
                UPDATE providers p SET embedding_dimensions=NULL, configuration=p.configuration - 'embeddingDimensions'
                FROM provider_defaults d WHERE d.owner_user_id IS NULL AND p.id=d.default_embedding_provider_id
                """, fixture.OwnerA);
            var down = true;
            var embeddings = new EmbeddingHandler(_ => [0.5f, 0.5f]);
            var handler = new DelegatingStub(async (request, token) => down
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : await embeddings.SendForTestAsync(request, token));
            var store = fixture.Store(handler);
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "first alpha");
            await store.EnqueueBackfillAsync(CancellationToken.None);
            await fixture.PrioritizeJobsAsync(source);
            await store.ProcessNextIndexJobAsync(CancellationToken.None);
            Assert.False(await fixture.MemoryExistsAsync(source));

            var guard = SpaceGuard(handler);
            Assert.Equal(0, await guard.VerifyAsync(CancellationToken.None));
            // Still unknown: asked again within a minute instead of after the usual interval.
            Assert.InRange(guard.UntilDue, TimeSpan.Zero, EmbeddingSpaceGuard.MinimumRequestedInterval);

            down = false;
            Assert.Equal(0, await guard.VerifyAsync(CancellationToken.None, fixture.OwnerA));
            Assert.Equal((0, 2, null), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            await AssertFingerprintFormulasAgreeAsync(fixture.OwnerA, generation: 0);
            await store.EnqueueBackfillAsync(CancellationToken.None);
            await IndexAsync(fixture, store, source);
            Assert.Equal(2, (await fixture.ReadMemoryMetadataAsync(source)).Dimensions);
            Assert.Single(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "alpha", 10, CancellationToken.None));
        }

        [PostgreSqlFact]
        public async Task QueuedSourcesWithoutVectorsStillAdoptAServedWidthChange()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [0.5f, 0.5f]);
            var queued = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "first source");
            Assert.True(await fixture.JobExistsAsync(queued));

            Assert.Equal(1, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal([DocumentPrefix + EmbeddingSpaceGuard.ProbeInput], handler.Inputs);
            Assert.Equal((1, 2, "2"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
        }

        [PostgreSqlTheory]
        [InlineData(false, "[\"bad\",\"bad\"]")]
        [InlineData(true, "[\"bad\",\"bad\"]")]
        [InlineData(false, "[0,0]")]
        [InlineData(true, "[0,0]")]
        [InlineData(false, "[1e40,0]")]
        [InlineData(true, "[1e40,0]")]
        public async Task MalformedWidthChangeCannotAlterProviderOrInvalidateUsableVectors(
            bool indexed, string vectorJson)
        {
            await using var fixture = await Fixture.CreateAsync();
            var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
            var source = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA,
                "user", "preserved embedding source");
            if (indexed) await IndexAsync(fixture, store, source);
            var handler = new ResponseHandler((_, _) => Task.FromResult(JsonResponse(
                "{\"data\":[{\"index\":0,\"embedding\":" + vectorJson + "}]}")));

            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.Equal(!indexed, await fixture.JobExistsAsync(source));
            if (indexed)
            {
                Assert.Equal(3, (await fixture.ReadMemoryMetadataAsync(source)).Dimensions);
                Assert.Equal(await fixture.ReadMemoryIdAsync(source),
                    Assert.Single(await store.SearchAsync(fixture.OwnerA, fixture.AgentA,
                        "preserved", 10, CancellationToken.None)).Id);
            }
        }

        [PostgreSqlFact]
        public async Task OwnerWithNothingIndexedOrQueuedIsNeitherProbedNorChanged()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [0.5f, 0.5f]);

            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerB));

            Assert.Equal(0, handler.CallCount);
            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerB));
        }

        [PostgreSqlFact]
        public async Task ConcurrentProviderEditWinsOverStaleSpaceAdoption()
        {
            await using var fixture = await Fixture.CreateAsync();
            var store = fixture.Store(new EmbeddingHandler(_ => [1, 0, 0]));
            await IndexAsync(fixture, store, await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "edited later"));
            // The operator saves an edit after the guard read the record but before it adopts.
            var guardHandler = new ResponseHandler(async (_, token) =>
            {
                await fixture.UpdateDefaultEmbeddingProviderAsync("operator-edited-model", 3);
                return JsonResponse("{\"data\":[{\"index\":0,\"embedding\":[0,1,0]}]}");
            });

            Assert.Equal(0, await SpaceGuard(guardHandler).VerifyAsync(CancellationToken.None, fixture.OwnerA));

            Assert.Equal((0, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            Assert.Equal("operator-edited-model", (string)(await QueryAsync(
                "SELECT p.model FROM provider_defaults d JOIN providers p ON p.id=d.default_embedding_provider_id WHERE d.owner_user_id IS NULL",
                fixture.OwnerA))!);
        }

        // AC100: one shared endpoint swaps its model at equal width while two owners index and search.
        [PostgreSqlFact]
        public async Task ASharedEndpointSwapIsOneSerializedTransitionWithStaleCommitsRejectedAndEveryOwnerRebuilt()
        {
            await using var fixture = await Fixture.CreateAsync();
            var space = 0;
            var handler = new EmbeddingHandler(_ => space switch { 0 => [1, 0, 0], 1 => [0, 1, 0], _ => [0, 0, 1] });
            var store = fixture.Store(handler);
            var mine = await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "owner a private source");
            var theirs = await fixture.InsertMessageAsync(fixture.AgentOtherOwner, fixture.ConversationOtherOwner, "user", "owner b private source");
            await IndexAsync(fixture, store, mine);
            await IndexAsync(fixture, store, theirs);
            var before = (byte[])(await QueryAsync(
                "SELECT harness_embedding_profile_fingerprint(p) FROM provider_defaults d JOIN providers p ON p.id=d.default_embedding_provider_id WHERE d.owner_user_id IS NULL",
                fixture.OwnerA))!;

            space = 1;
            var indexed = handler.Inputs.Count;
            Assert.Equal(1, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA));
            // Sampled in that owner's transaction: nothing of the other owner's reached the endpoint.
            Assert.DoesNotContain(handler.Inputs.Skip(indexed), input => input.Contains("owner b"));
            Assert.Equal((1, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerA));
            // One shared generation: the other owner's check neither advances it again nor needs its own.
            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerB));
            Assert.Equal((1, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerB));

            // A commit still holding the old fingerprint is rejected for any owner.
            foreach (var owner in new[] { fixture.OwnerA, fixture.OwnerB })
            {
                await using var scope = await OwnerDb.BeginAsync(InstanceScope.ConnectionString!, owner, CancellationToken.None);
                Assert.False(await EmbeddingIndexProfile.LockCurrentAsync(scope.Connection, scope.Transaction, before, CancellationToken.None));
            }
            // Neither owner's old vectors are compared with the new space.
            Assert.Empty(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "private", 10, CancellationToken.None));
            Assert.Empty(await store.SearchAsync(fixture.OwnerB, fixture.AgentOtherOwner, "private", 10, CancellationToken.None));

            // Both owners are queued by the rotation and rebuilt, each still seeing only its own source.
            await store.EnqueueBackfillAsync(CancellationToken.None);
            Assert.True(await fixture.JobExistsAsync(mine));
            Assert.True(await fixture.JobExistsAsync(theirs));
            await IndexAsync(fixture, store, mine);
            await IndexAsync(fixture, store, theirs);
            Assert.Equal(await fixture.ReadMemoryIdAsync(mine),
                Assert.Single(await store.SearchAsync(fixture.OwnerA, fixture.AgentA, "private", 10, CancellationToken.None)).Id);
            Assert.Equal(await fixture.ReadMemoryIdAsync(theirs),
                Assert.Single(await store.SearchAsync(fixture.OwnerB, fixture.AgentOtherOwner, "private", 10, CancellationToken.None)).Id);

            // The transition waits for a configuration edit holding the instance lock, then applies.
            space = 2;
            await using (var edit = new NpgsqlConnection(InstanceScope.ConnectionString))
            {
                await edit.OpenAsync();
                await using var transaction = await edit.BeginTransactionAsync();
                await using (var hold = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", edit, transaction))
                    await hold.ExecuteScalarAsync();
                var transition = SpaceGuard(handler).VerifyAsync(CancellationToken.None, fixture.OwnerA);
                await Task.Delay(750);
                Assert.False(transition.IsCompleted);
                await transaction.RollbackAsync();
                Assert.Equal(1, await transition);
            }
            Assert.Equal((2, 3, "3"), await ReadEmbeddingSpaceAsync(fixture.OwnerB));
        }

        // The global pass is bounded per pass but pages with an owner cursor, so owners beyond the first
        // page are verified on later passes instead of never (each pass previously re-read the same page).
        [PostgreSqlFact]
        public async Task GlobalVerificationPagesEveryEligibleOwnerAcrossBoundedPasses()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [1, 0, 0]);
            var store = fixture.Store(handler);
            await IndexAsync(fixture, store, await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "owner a"));
            // A queued job makes the second owner eligible without indexing it.
            await fixture.InsertMessageAsync(fixture.AgentOtherOwner, fixture.ConversationOtherOwner, "user", "owner b");
            var guard = SpaceGuard(handler, ownersPerPass: 1);
            var visited = new HashSet<Guid>();
            // The shared database holds other owners too; one full cycle ends when an owner repeats.
            for (var pass = 0; pass < 100_000; pass++)
            {
                var page = await guard.NextOwnerPageAsync(CancellationToken.None);
                Assert.InRange(page.Count, 1, 1);
                if (!visited.Add(page[0].Owner)) break;
            }
            Assert.Contains(fixture.OwnerA, visited);
            Assert.Contains(fixture.OwnerB, visited);
        }

        // One provider serves every owner: once one owner's vectors give a conclusive verdict, the pass does not ask the provider
        // again with the next owner's samples (up to a hundred owners every ten minutes).
        [PostgreSqlFact]
        public async Task AGlobalPassStopsAskingOnceAVerdictIsConclusive()
        {
            await using var fixture = await Fixture.CreateAsync();
            var handler = new EmbeddingHandler(_ => [1, 0, 0]);
            var store = fixture.Store(handler);
            await IndexAsync(fixture, store, await fixture.InsertMessageAsync(fixture.AgentA, fixture.ConversationA, "user", "conclusive owner alpha"));
            await IndexAsync(fixture, store, await fixture.InsertMessageAsync(fixture.AgentOtherOwner, fixture.ConversationOtherOwner, "user", "conclusive owner beta"));
            var indexed = handler.Inputs.Count;

            Assert.Equal(0, await SpaceGuard(handler).VerifyAsync(CancellationToken.None));

            var asked = handler.Inputs.Skip(indexed).ToArray();
            Assert.NotEmpty(asked);
            Assert.False(asked.Any(input => input.Contains("conclusive owner alpha", StringComparison.Ordinal))
                && asked.Any(input => input.Contains("conclusive owner beta", StringComparison.Ordinal)));
        }
    }
}
