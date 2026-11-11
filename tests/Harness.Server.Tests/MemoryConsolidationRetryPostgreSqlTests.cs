using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    private static async Task<IReadOnlyList<MemoryMaintenanceStore.ConsolidationEmbeddingPage>> ClearEmbeddingSets(VectorRepairFixture f)
    {
        await f.Sql("""
            DELETE FROM memory_consolidation_embedding_chunks WHERE page_id IN (@page,@candidate);
            UPDATE memory_consolidation_page_state SET embedding=NULL,embedding_provider=NULL,
                embedding_model=NULL,embedding_dimensions=NULL,embedding_revision=NULL,
                embedding_provider_fingerprint=NULL WHERE page_id IN (@page,@candidate);
            """, f.Target.Id);
        var pages = await f.Store.LoadConsolidationEmbeddingBatchAsync(f.Run, f.Provider.Id.ToString("D"),
            f.Provider.Model, 3, EmbeddingIndexProfile.Fingerprint(f.Provider), f.Token);
        Assert.Equal(2, pages.Count); return pages;
    }

    private static async Task<MemoryMaintenanceStore.MaintenanceRun> ClaimRetryFixture(VectorRepairFixture f)
    {
        for (var remaining = 0; remaining < 100; remaining++)
        {
            var claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await f.Store.ClaimAsync(f.Token));
            if (claimed.AgentId == f.Agent) return claimed;
            Assert.True(await f.Store.CompleteAsync(claimed, f.Token));
        }
        throw new InvalidOperationException("Isolated retry fixture could not claim its source scope.");
    }

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryConsolidationRetryPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData("unchanged")]
        [InlineData("daily")]
        [InlineData("source")]
        [InlineData("provider")]
        [InlineData("legacy")]
        public async Task CompletedLexicalFallbackRetriesOnlyAtDailyOrChangedAuthorityGate(string change)
        {
            await using var f = await VectorRepairFixture.Create();
            var pages = await ClearEmbeddingSets(f);
            var registered = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                await f.Store.RegisterProviderCallAsync(f.Run, f.Token));
            Assert.True(await f.Store.DisableConsolidationEmbeddingsForRunAsync(registered, pages, f.Provider, f.Token));
            var review = await ClaimRetryFixture(f);
            Assert.True(await f.Store.ApplyConsolidationReviewAsync(review, [f.Target, f.Candidate], [],
                [f.Target.Id, f.Candidate.Id], 0, false, f.Token));
            var finishing = await ClaimRetryFixture(f);
            Assert.Null(await f.Store.LoadConsolidationNeighborhoodAsync(finishing, f.Token));
            Assert.True(await f.Store.CompleteAsync(finishing, f.Token));
            if (change == "daily")
                await f.Sql("UPDATE memory_maintenance_runs SET created_at=clock_timestamp()-interval '25 hours',completed_at=clock_timestamp()-interval '25 hours' WHERE id=@run");
            else if (change == "provider")
                await f.Sql("UPDATE providers SET model=model||'-changed' WHERE id=@provider");
            else if (change == "source")
                await f.Wiki.UpsertAsync(f.Owner.Id, f.Agent, f.Candidate.Path, f.Candidate.Title,
                    f.Candidate.Markdown + " New authoritative revision.", f.Token);
            else if (change == "legacy")
                await f.Sql("UPDATE memory_maintenance_runs SET failed_embedding_profile_fingerprint=NULL WHERE id=@run");
            await f.Store.EnsureDueRunsAsync(f.Token);
            await f.Store.EnsureDueRunsAsync(f.Token);
            await using var connection = new NpgsqlConnection(f.ConnectionString);
            await connection.OpenAsync(f.Token);
            await using var verify = new NpgsqlCommand("""
                SELECT count(*),count(*) FILTER(WHERE status IN ('pending','processing'))
                FROM memory_maintenance_runs WHERE owner_user_id=@owner AND agent_id=@agent AND kind='consolidate';
                """, connection);
            verify.Parameters.AddWithValue("owner", f.Owner.Id); verify.Parameters.AddWithValue("agent", f.Agent);
            await using var reader = await verify.ExecuteReaderAsync(f.Token);
            Assert.True(await reader.ReadAsync(f.Token));
            Assert.Equal(change == "unchanged" ? 1L : 2L, reader.GetInt64(0));
            Assert.Equal(change == "unchanged" ? 0L : 1L, reader.GetInt64(1));
        }

        [PostgreSqlTheory]
        [InlineData("source")]
        [InlineData("provider")]
        [InlineData("lease")]
        [InlineData("routing")]
        public async Task FailedEmbeddingWindowCannotSuppressAChangedBatchOrProfile(string change)
        {
            await using var f = await VectorRepairFixture.Create();
            var pages = await ClearEmbeddingSets(f);
            if (change == "source")
                await f.Wiki.UpsertAsync(f.Owner.Id, f.Agent, f.Candidate.Path, f.Candidate.Title,
                    f.Candidate.Markdown + " Corrected authoritative source.", f.Token);
            else if (change == "provider")
                await f.Sql("UPDATE providers SET model=model||'-changed' WHERE id=@provider");
            else if (change == "routing")
                await f.Sql("UPDATE memory_consolidation_page_state SET routing_text=routing_text||' changed' WHERE page_id=@candidate");
            else
                Assert.True(await f.Store.ReleaseAsync(f.Run, f.Token));
            if (change == "lease")
                Assert.False(await f.Store.DisableConsolidationEmbeddingsForRunAsync(f.Run, pages, f.Provider, f.Token));
            else
                await Assert.ThrowsAsync<ConsolidationProjectionChangedException>(() =>
                    f.Store.DisableConsolidationEmbeddingsForRunAsync(f.Run, pages, f.Provider, f.Token));
            await using var connection = new NpgsqlConnection(f.ConnectionString);
            await connection.OpenAsync(f.Token);
            await using var proof = new NpgsqlCommand("""
                SELECT embedding_unavailable,failed_embedding_profile_fingerprint
                FROM memory_maintenance_runs WHERE id=@run;
                """, connection);
            proof.Parameters.AddWithValue("run", f.Run.Id);
            await using var reader = await proof.ExecuteReaderAsync(f.Token);
            Assert.True(await reader.ReadAsync(f.Token)); Assert.False(reader.GetBoolean(0)); Assert.True(reader.IsDBNull(1));
        }

        [PostgreSqlFact]
        public async Task NewRevisionCannotHotLoopAnIncompleteFailedTargetOrStarveAfterItsCompletion()
        {
            await using var f = await VectorRepairFixture.Create();
            var pages = await ClearEmbeddingSets(f);
            Assert.True(await f.Store.DisableConsolidationEmbeddingsForRunAsync(f.Run, pages, f.Provider, f.Token));
            var lexical = await ClaimRetryFixture(f);
            Assert.True(await f.Store.ApplyConsolidationReviewAsync(lexical, [f.Target, f.Candidate], [],
                [f.Target.Id, f.Candidate.Id], 0, false, f.Token));
            var finishing = await ClaimRetryFixture(f);
            Assert.True(await f.Store.CompleteAsync(finishing, f.Token));
            await f.Sql("UPDATE memory_maintenance_runs SET consolidation_complete=FALSE WHERE id=@run");
            var changed = await f.Wiki.UpsertAsync(f.Owner.Id, f.Agent, f.Candidate.Path, f.Candidate.Title,
                f.Candidate.Markdown + " New distinct work beyond the frozen target.", f.Token);
            await f.Store.EnsureDueRunsAsync(f.Token);
            await using var connection = new NpgsqlConnection(f.ConnectionString);
            await connection.OpenAsync(f.Token);
            async Task<long> Count()
            {
                await using var command = new NpgsqlCommand("SELECT count(*) FROM memory_maintenance_runs WHERE agent_id=@agent", connection);
                command.Parameters.AddWithValue("agent", f.Agent);
                return (long)(await command.ExecuteScalarAsync(f.Token))!;
            }
            Assert.Equal(1L, await Count());
            await f.Sql("UPDATE memory_maintenance_runs SET created_at=clock_timestamp()-interval '25 hours',completed_at=clock_timestamp()-interval '25 hours' WHERE id=@run");
            await f.Store.EnsureDueRunsAsync(f.Token);
            var catchUp = await ClaimRetryFixture(f);
            Assert.Equal(f.Run.TargetRevision, catchUp.TargetRevision);
            Assert.True(await f.Store.CompleteAsync(catchUp, f.Token));
            await f.Store.EnsureDueRunsAsync(f.Token);
            var fresh = await ClaimRetryFixture(f);
            Assert.True(fresh.TargetRevision >= changed.Revision);
            Assert.Equal(3L, await Count());
        }

        [PostgreSqlFact]
        public async Task FailedProfileMigrationPreservesNullableLegacyAndRepeatedBootstrapEvidence()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await using var f = await VectorRepairFixture.Create(schema.ConnectionString);
            // Existing rows remain unclassified rather than guessing their historical
            // provider. One current reevaluation establishes the new bounded policy.
            await f.Sql("UPDATE memory_maintenance_runs SET embedding_unavailable=TRUE WHERE id=@run");
            Assert.Equal(f.Owner.Id, (await TestDatabase.InitializeAsync(f.Configuration, f.Token)).Id);
            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                f.Sql("UPDATE memory_maintenance_runs SET failed_embedding_profile_fingerprint=decode('00','hex') WHERE id=@run"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
            var pages = await ClearEmbeddingSets(f);
            Assert.True(await f.Store.DisableConsolidationEmbeddingsForRunAsync(f.Run, pages, f.Provider, f.Token));
            Assert.Equal(f.Owner.Id, (await TestDatabase.InitializeAsync(f.Configuration, f.Token)).Id);
            await using var connection = new NpgsqlConnection(f.ConnectionString);
            await connection.OpenAsync(f.Token);
            await using var proof = new NpgsqlCommand("""
                SELECT failed_embedding_profile_fingerprint FROM memory_maintenance_runs WHERE id=@run;
                """, connection);
            proof.Parameters.AddWithValue("run", f.Run.Id);
            // A failure belongs to its attempt identity (the request timeout included), so a
            // changed timeout re-evaluates it; the vector identity omits the timeout.
            Assert.Equal(EmbeddingIndexProfile.AttemptFingerprint(f.Provider), Assert.IsType<byte[]>(await proof.ExecuteScalarAsync(f.Token)));
        }
    }
}
