using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 65 rewrites the request fields out of the stored Wiki pages once, without new model work (docs/memory.md "Page wording").</summary>
public sealed class SchemaVersionSixtyFivePostgreSqlTests
{
    private const string Before = "# Profile\n\n- Likes tea.\n- Evidence: delegated assistant report, toolsSucceeded=true.\n- According to a direct dream nomination (2026-12-12; evidence: user; unverified report), the user is a chess fan.";
    private const string After = "# Profile\n\n- Likes tea.\n- The user is a chess fan.";

    [PostgreSqlFact]
    public async Task StoredPagesLoseTheRequestFieldsAndKeepTheirOriginHistoryAndReview()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema65-{Guid.NewGuid():N}", "Page wording");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova')", ("agent", agent), ("owner", owner));
        var wiki = new MemoryWikiStore(cs);
        var worded = await wiki.UpsertAsync(owner, agent, "user/profile", "Profile", Before, token);
        var plain = await wiki.UpsertAsync(owner, agent, "user/plain", "Plain", "The film got a nomination.", token);

        // Every block has its own source, and consolidation indexed, embedded (a long page: two vectors) and reviewed both pages.
        var requests = MemoryWikiBlocks.Parse(Before).Select(_ => Guid.NewGuid()).ToArray();
        var at = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        var sources = requests.Select(request => new MemoryWikiProvenance.BlockSource(MemoryWikiProvenance.Direct, request, MemoryWikiProvenance.OwnerSubject, null, at)).ToArray();
        await ExecuteAsync(cs, "UPDATE agent_memory_wiki_pages SET block_provenance=@provenance::jsonb WHERE id=@page", ("page", worded.Id),
            ("provenance", MemoryWikiProvenance.Serialize(MemoryWikiProvenance.Carry(MemoryWikiProvenance.Pairs(Before, sources), Before, sources[0]))));
        var store = new MemoryMaintenanceStore(cs, MaintenanceTestClock.Shared);
        async Task<MemoryMaintenanceStore.MaintenanceRun> Claim()
        {
            await store.EnsureDueRunsAsync(token);
            return Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync(token));
        }
        var run = await Claim();
        Assert.Equal(2, await store.RefreshConsolidationIndexAsync(run, token));
        await ExecuteAsync(cs, """
            BEGIN;
            UPDATE memory_consolidation_page_state SET embedding='[1,0,0]'::public.vector, embedding_provider='p', embedding_model='m',
                embedding_dimensions=3, embedding_revision=indexed_revision, embedding_provider_fingerprint=sha256('p'),
                last_reviewed_revision=indexed_revision, last_reviewed_at=clock_timestamp();
            INSERT INTO memory_consolidation_embedding_chunks(page_id,owner_user_id,agent_id,provider_fingerprint,dimensions,revision,ordinal,embedding)
                SELECT page_id,owner_user_id,agent_id,embedding_provider_fingerprint,3,embedding_revision,1,'[0,1,0]'::public.vector FROM memory_consolidation_page_state;
            COMMIT;
            """);

        await ExecuteAsync(cs, SchemaSixtyFourRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyFourRestore.Sql);
        Assert.Equal(64, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }

        var cleaned = (await wiki.GetByIdAsync(owner, agent, worded.Id, token))!;
        Assert.Equal(After, cleaned.Markdown);
        Assert.True(cleaned.Revision > worded.Revision);
        Assert.Equal(worded.UpdatedAt.AddMicroseconds(1), cleaned.UpdatedAt);
        var untouched = (await wiki.GetByIdAsync(owner, agent, plain.Id, token))!;
        Assert.Equal((plain.Revision, plain.UpdatedAt, plain.Markdown), (untouched.Revision, untouched.UpdatedAt, untouched.Markdown));

        // One history row: the earlier text, restorable, by the cleanup.
        var history = (await wiki.ListHistoryAsync(owner, agent, worded.Id, null, 10, token))!.Entries;
        Assert.Equal(["wording", "unrecorded"], history.Select(entry => entry.Cause));
        Assert.Equal(Before, (await wiki.GetHistoryAsync(owner, agent, history[0].Id, token))!.Markdown);

        // Each remaining block keeps its own source; the removed line's is gone.
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            var provenance = (await MemoryWikiProvenance.LoadAsync(connection, transaction, owner, agent, [worded.Id], token))[worded.Id];
            Assert.Equal([requests[0], requests[1], requests[3]], provenance.Blocks.Select(block => block.Request!.Value));
        }

        // Consolidation has nothing to index, embed or review again, and its stored derivations are those of the new text.
        Assert.Equal(2L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM memory_consolidation_page_state state JOIN agent_memory_wiki_pages page ON page.id=state.page_id
            JOIN memory_consolidation_embedding_chunks chunk ON chunk.page_id=page.id AND chunk.revision=page.revision
            WHERE state.indexed_revision=page.revision AND state.embedding_revision=page.revision AND state.last_reviewed_revision=page.revision
              AND state.last_reviewed_at IS NOT NULL AND state.embedding IS NOT NULL
            """));
        async Task<string> Derived() => await ScalarAsync<string>(cs, """
            SELECT string_agg(encode(content_hash,'hex') || encode(normalized_hash,'hex') || routing_text || search_vector::text, '|' ORDER BY page_id)
            FROM memory_consolidation_page_state
            """);
        var carried = await Derived();
        await ExecuteAsync(cs, "DELETE FROM memory_maintenance_runs; UPDATE agent_memory_wiki_state SET last_consolidated_revision=0;");
        run = await Claim();
        Assert.Equal(0, await store.RefreshConsolidationIndexAsync(run, token));
        Assert.Null(await store.LoadConsolidationNeighborhoodAsync(run, token));
        await ExecuteAsync(cs, "DELETE FROM memory_consolidation_page_state;");
        Assert.Equal(2, await store.RefreshConsolidationIndexAsync(run, token));
        Assert.Equal(carried, await Derived());
    }
}
