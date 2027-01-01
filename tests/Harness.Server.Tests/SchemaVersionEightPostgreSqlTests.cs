using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 8 (docs/design/active-memory.md section 11): active memory. A schema-7 database migrates in place and ends with
/// the catalog a fresh schema-8 database has; the binding, passage-job and note invariants hold in the database itself.
/// RestoreSchemaSevenSql is also the release's down-SQL (then run the schema-7 image's migration job, which restores the
/// schema-7 function bodies, such as the embedding fingerprint).
/// </summary>
public sealed class SchemaVersionEightPostgreSqlTests
{
    // Everything schema 8 added, taken away again.
    internal static readonly string RestoreSchemaSevenSql = SchemaVersionNinePostgreSqlTests.RestoreSchemaEightSql + """
        UPDATE harness_schema_version SET version = 7;
        DROP TRIGGER IF EXISTS messages_retire_active_memory ON messages;
        DROP FUNCTION IF EXISTS harness_retire_edited_active_memory();
        DROP TRIGGER IF EXISTS agent_memory_wiki_pages_enqueue_passages ON agent_memory_wiki_pages;
        DROP FUNCTION IF EXISTS harness_enqueue_wiki_passages();
        DROP FUNCTION IF EXISTS harness_owners_with_wiki_passage_jobs();
        DROP FUNCTION IF EXISTS harness_owners_with_active_memory();
        DROP TABLE IF EXISTS active_memory_notes, active_memory_thresholds, active_memory_calibrations,
            memory_wiki_passage_jobs, memory_wiki_passages;
        DROP INDEX IF EXISTS agent_memories_search_idx;
        ALTER TABLE agent_memories DROP COLUMN IF EXISTS search_vector;
        ALTER TABLE agents DROP COLUMN IF EXISTS active_memory, DROP COLUMN IF EXISTS active_memory_summarize,
            DROP COLUMN IF EXISTS active_memory_past_conversations;
        ALTER TABLE channel_bindings DROP CONSTRAINT IF EXISTS channel_bindings_active_memory_check,
            DROP CONSTRAINT IF EXISTS channel_bindings_active_memory_summarize_check,
            DROP COLUMN IF EXISTS active_memory, DROP COLUMN IF EXISTS active_memory_summarize;
        ALTER TABLE provider_defaults DROP CONSTRAINT IF EXISTS provider_defaults_private_no_reranking,
            DROP CONSTRAINT IF EXISTS provider_defaults_reranking_fkey, DROP COLUMN IF EXISTS default_reranking_provider_id;

        """;

    [PostgreSqlFact]
    public async Task SchemaSevenMigratesInPlaceAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema8-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema8-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaSevenSql);
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('memory_wiki_passages') IS NULL"));
        // A schema-7 Wiki page and a multi-user binding's agent: the migration queues the page and leaves the binding off.
        var agent = Guid.NewGuid();
        var page = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO agent_memory_wiki_pages (id, owner_user_id, agent_id, path, title, markdown)
            VALUES (@page, @owner, @agent, 'pets/mochi', 'Mochi', '# Mochi\nMochi is a cat.');
            """, ("agent", agent), ("owner", owner), ("page", page));
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 7 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(page, await ScalarAsync<Guid>(cs, "SELECT page_id FROM memory_wiki_passage_jobs"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT active_memory FROM agents WHERE id=@agent", ("agent", agent)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT active_memory_summarize FROM agents WHERE id=@agent", ("agent", agent)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    [PostgreSqlFact]
    public async Task TheDatabaseHoldsTheActiveMemoryInvariants()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"schema8-rules-{Guid.NewGuid():N}", "Rules"), token)).Id;
        var agent = Guid.NewGuid();
        var page = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO agent_memory_wiki_pages (id, owner_user_id, agent_id, path, title, markdown)
            VALUES (@page, @owner, @agent, 'pets/mochi', 'Mochi', 'Mochi is a cat.');
            """, ("agent", agent), ("owner", owner), ("page", page));
        // A page write queues its passages; finishing the job and editing the page queues it again; deleting cascades.
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_wiki_passage_jobs WHERE page_id=@page", ("page", page)));
        await ExecuteAsync(cs, "DELETE FROM memory_wiki_passage_jobs");
        await ExecuteAsync(cs, "UPDATE agent_memory_wiki_pages SET markdown='Mochi is a grey cat.' WHERE id=@page", ("page", page));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_wiki_passage_jobs WHERE page_id=@page", ("page", page)));
        // An edit while the job is being built revokes that build's lease, so its lease-fenced finish cannot drop the newer revision.
        var lease = Guid.NewGuid();
        await ExecuteAsync(cs, "UPDATE memory_wiki_passage_jobs SET lease_id=@lease, locked_at=clock_timestamp() WHERE page_id=@page",
            ("lease", lease), ("page", page));
        await ExecuteAsync(cs, "UPDATE agent_memory_wiki_pages SET markdown='Mochi is a grey cat who sleeps a lot.' WHERE id=@page", ("page", page));
        await ExecuteAsync(cs, "DELETE FROM memory_wiki_passage_jobs WHERE page_id=@page AND lease_id=@lease", ("page", page), ("lease", lease));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT lease_id IS NULL AND locked_at IS NULL FROM memory_wiki_passage_jobs WHERE page_id=@page", ("page", page)));
        await ExecuteAsync(cs, """
            INSERT INTO memory_wiki_passages (page_id, owner_user_id, agent_id, page_revision, ordinal, header, content)
            SELECT id, owner_user_id, agent_id, revision, 0, 'Page: Mochi', markdown FROM agent_memory_wiki_pages WHERE id=@page
            """, ("page", page));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT search_vector @@ to_tsquery('english', 'cats') FROM memory_wiki_passages WHERE page_id=@page", ("page", page)));
        await ExecuteAsync(cs, "DELETE FROM agent_memory_wiki_pages WHERE id=@page", ("page", page));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_wiki_passages"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_wiki_passage_jobs"));
    }
}
