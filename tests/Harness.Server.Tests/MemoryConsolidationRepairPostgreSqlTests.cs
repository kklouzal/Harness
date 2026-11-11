using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private sealed class RepairEmbeddingPlugin(string type) : IProviderPlugin, IProviderEmbeddingCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Isolated repair embedding", ProviderCapabilities.Embeddings, []);
        internal int Calls;
        internal List<string> Inputs { get; } = [];
        public int GetDimensions(ProviderConfig provider) => 3;
        public Task<float[]> EmbedAsync(ProviderConfig provider, string input, int expectedDimensions, CancellationToken token) =>
            throw new InvalidOperationException("Repair must use the existing bounded batch path.");
        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(ProviderConfig provider, IReadOnlyList<string> inputs, int expectedDimensions, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Calls++; Inputs.AddRange(inputs); Assert.Equal(3, expectedDimensions);
            return Task.FromResult<IReadOnlyList<float[]>>(inputs.Select(_ => new[] { 1f, 0f, 0f }).ToArray());
        }
    }

    private sealed class VectorRepairFixture : IAsyncDisposable
    {
        internal required string ConnectionString { get; init; }
        internal required Microsoft.Extensions.Configuration.IConfiguration Configuration { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required Guid Agent { get; init; }
        internal required MemoryWikiStore Wiki { get; init; }
        internal required MemoryMaintenanceStore Store { get; init; }
        internal required ProviderRegistryStore Registry { get; init; }
        internal required ProviderConfig Provider { get; init; }
        internal required MemoryWikiStore.WikiPage Target { get; init; }
        internal required MemoryWikiStore.WikiPage Candidate { get; init; }
        internal required MemoryMaintenanceStore.MaintenanceRun Run { get; set; }
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal static async Task<VectorRepairFixture> Create(string? ownConnectionString = null)
        {
            var cs = ownConnectionString ?? InstanceScope.ConnectionString!;
            var config = PostgresTestSupport.Configuration(cs, "wiki-vector-repair-" + Guid.NewGuid().ToString("N"), "Vector repair owner");
            var token = TestContext.Current.CancellationToken;
            var owner = await TestDatabase.InitializeAsync(config, token);
            if (ownConnectionString is not null)
            {
                // A private schema's migration imports no configured service; this fixture needs the configured
                // embedding default, as the instance scope imports it.
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                await using (var reset = new NpgsqlCommand("UPDATE provider_registry_imports SET embedding_imported=FALSE", connection, transaction))
                    await reset.ExecuteNonQueryAsync(token);
                await ProviderRegistryStore.ImportConfiguredServicesAsync(connection, transaction, config, token);
                await transaction.CommitAsync(token);
            }
            try
            {
                var agent = Guid.NewGuid(); await InsertAgent(cs, owner.Id, agent);
                var wiki = new MemoryWikiStore(cs); var store = new MemoryMaintenanceStore(cs, MaintenanceTestClock.Shared);
                var target = await wiki.UpsertAsync(owner.Id, agent, "a/target", "Target subject", "Target authoritative facts and qualifications.", token);
                var candidate = await wiki.UpsertAsync(owner.Id, agent, "b/candidate", "Candidate subject", "Independent candidate facts; do not infer deletion.", token);
                var registry = new ProviderRegistryStore(config);
                var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultEmbeddingAsync(owner.Id, token));
                Assert.Equal(3, provider.EmbeddingDimensions);
                await store.EnsureDueRunsAsync(token);
                async Task<MemoryMaintenanceStore.MaintenanceRun> Claim()
                {
                    for (var remaining = 0; remaining < 100; remaining++)
                    {
                        var claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync(token));
                        if (claimed.AgentId == agent) return claimed;
                        Assert.True(await store.CompleteAsync(claimed, token));
                    }
                    throw new InvalidOperationException("Isolated repair fixture could not claim its source scope.");
                }
                var run = await Claim(); Assert.Equal(2, await store.RefreshConsolidationIndexAsync(run, token));
                run = await Claim();
                var pages = await store.LoadConsolidationEmbeddingBatchAsync(run, provider.Id.ToString("D"), provider.Model, 3,
                    EmbeddingIndexProfile.Fingerprint(provider), token);
                Assert.Equal(2, pages.Count);
                var registered = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.RegisterProviderCallAsync(run, token));
                Assert.True(await store.ApplyConsolidationEmbeddingsAsync(registered, pages,
                    pages.Select(_ => (IReadOnlyList<float[]>)new[] { new[] { 1f, 0f, 0f }, new[] { 0f, 1f, 0f } }).ToArray(),
                    provider.Id.ToString("D"), provider.Model, 3, EmbeddingIndexProfile.Fingerprint(provider), token));
                run = await Claim();
                Assert.Equal(target.Id, (await store.LoadConsolidationNeighborhoodAsync(run, token))!.Target.Page.Id);
                return new()
                {
                    ConnectionString = cs,
                    Configuration = config,
                    Owner = owner,
                    Agent = agent,
                    Wiki = wiki,
                    Store = store,
                    Registry = registry,
                    Provider = provider,
                    Target = target,
                    Candidate = candidate,
                    Run = run
                };
            }
            catch { await PostgresTestSupport.DeleteUsers(cs, owner.Id); throw; }
        }
        internal Task Corrupt(Guid page, bool child) => Sql(child
            ? "UPDATE memory_consolidation_embedding_chunks SET embedding='[0,0,0]'::public.vector WHERE page_id=@page"
            : "UPDATE memory_consolidation_page_state SET embedding='[0,0,0]'::public.vector WHERE page_id=@page", page);
        internal async Task Sql(string sql, Guid? page = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString); await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("provider", Provider.Id); command.Parameters.AddWithValue("candidate", Candidate.Id);
            command.Parameters.AddWithValue("run", Run.Id); command.Parameters.AddWithValue("page", page ?? Candidate.Id);
            await command.ExecuteNonQueryAsync(Token);
        }
        internal async Task AssertCache(Guid page, bool present)
        {
            await using var connection = new NpgsqlConnection(ConnectionString); await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("SELECT embedding IS NOT NULL FROM memory_consolidation_page_state WHERE page_id=@page", connection);
            command.Parameters.AddWithValue("page", page);
            Assert.Equal(present, await command.ExecuteScalarAsync(Token));
        }
        public ValueTask DisposeAsync() => new(PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id));
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryConsolidationRepairPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClaimedCorruptionQuantumRebuildsOnlyTheMalformedPageSetBeforeAnyReview(bool targetCorrupted)
        {
            await using var f = await VectorRepairFixture.Create();
            var corruptId = targetCorrupted ? f.Target.Id : f.Candidate.Id;
            await f.Corrupt(corruptId, child: !targetCorrupted);
            var failure = await Assert.ThrowsAsync<WikiEmbeddingCorruptionException>(() => f.Store.LoadConsolidationNeighborhoodAsync(f.Run, f.Token));
            Assert.Contains(failure.Proofs, proof => proof.PageId == corruptId);
            Assert.True(await f.Store.ReleaseAsync(f.Run, f.Token));
            var adapter = new RepairEmbeddingPlugin(f.Provider.Type);
            var coordinator = new MemoryMaintenanceCoordinator(f.Store, f.Registry, new([adapter]),
                NullLogger<MemoryMaintenanceCoordinator>.Instance);
            var failedQuantum = await coordinator.ProcessOneAsync(f.Token);
            Assert.True(failedQuantum.Claimed); Assert.False(failedQuantum.GeneratedCandidates);
            Assert.Equal(0, adapter.Calls); // Failed comparison never becomes a successful review.
            await f.AssertCache(corruptId, present: false);
            await f.AssertCache(targetCorrupted ? f.Candidate.Id : f.Target.Id, present: true);
            Assert.Equal(f.Target, await f.Wiki.GetByIdAsync(f.Owner.Id, f.Agent, f.Target.Id, f.Token));
            Assert.Equal(f.Candidate, await f.Wiki.GetByIdAsync(f.Owner.Id, f.Agent, f.Candidate.Id, f.Token));
            var rebuiltQuantum = await coordinator.ProcessOneAsync(f.Token);
            Assert.True(rebuiltQuantum.Claimed); Assert.False(rebuiltQuantum.GeneratedCandidates);
            Assert.Equal(1, adapter.Calls); Assert.Single(adapter.Inputs);
            await f.AssertCache(corruptId, present: true);
            await f.AssertCache(targetCorrupted ? f.Candidate.Id : f.Target.Id, present: true);
        }

        [PostgreSqlTheory]
        [InlineData("source")]
        [InlineData("provider")]
        [InlineData("lease")]
        [InlineData("healthy_now")]
        [InlineData("budget")]
        public async Task CorruptVectorRepairRollsBackOnChangedAuthorityOrUnprovedCurrentCorruption(string change)
        {
            await using var f = await VectorRepairFixture.Create();
            await f.Corrupt(f.Candidate.Id, child: true);
            var failure = await Assert.ThrowsAsync<WikiEmbeddingCorruptionException>(() => f.Store.LoadConsolidationNeighborhoodAsync(f.Run, f.Token));
            if (change == "source")
                await f.Wiki.UpsertAsync(f.Owner.Id, f.Agent, f.Candidate.Path, f.Candidate.Title,
                    f.Candidate.Markdown + " Corrected authoritative fact.", f.Token);
            else if (change == "provider")
                await f.Sql("UPDATE providers SET model=model||'-changed' WHERE id=@provider");
            else if (change == "lease")
                Assert.True(await f.Store.ReleaseAsync(f.Run, f.Token));
            else if (change == "healthy_now")
                await f.Sql("UPDATE memory_consolidation_embedding_chunks SET embedding='[0,1,0]'::public.vector WHERE page_id=@candidate");
            else
                await f.Sql("UPDATE memory_maintenance_runs SET database_pages=2048 WHERE id=@run");
            if (change == "lease")
                Assert.False(await f.Store.RepairMalformedConsolidationCacheAsync(f.Run, failure.Proofs, f.Token));
            else if (change is "source" or "provider")
                await Assert.ThrowsAsync<ConsolidationProjectionChangedException>(() => f.Store.RepairMalformedConsolidationCacheAsync(f.Run, failure.Proofs, f.Token));
            else if (change == "healthy_now")
                await Assert.ThrowsAsync<ProviderProtocolException>(() => f.Store.RepairMalformedConsolidationCacheAsync(f.Run, failure.Proofs, f.Token));
            else
                await Assert.ThrowsAsync<ProviderContextUnavailableException>(() => f.Store.RepairMalformedConsolidationCacheAsync(f.Run, failure.Proofs, f.Token));
            await f.AssertCache(f.Target.Id, present: true);
            await f.AssertCache(f.Candidate.Id, present: true);
        }
    }
}
