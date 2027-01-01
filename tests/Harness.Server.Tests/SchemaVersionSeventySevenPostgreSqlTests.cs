using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-76 catalog: what came after 77, and schema 77, which only took away the table of messages whose vectors were deleted by age. The
// triggers that used it keep their new text: an upgrade replaces them before it moves the rows.
public static class KeptVectorsSchemaRollback
{
    internal const string Sql = TaskLedgerSchemaRollback.Sql + """
        DO $restore76$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 77 THEN RETURN; END IF;
            CREATE TABLE memory_index_retirements (
                source_message_id uuid PRIMARY KEY REFERENCES messages (id) ON DELETE CASCADE,
                owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
                agent_id uuid NOT NULL,
                memory_id uuid NOT NULL,
                retired_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                reason text NOT NULL CHECK (reason IN ('dreamed_and_consolidated')),
                FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX memory_index_retirements_memory_id_idx ON memory_index_retirements (memory_id);
            CREATE INDEX memory_index_retirements_scope_idx ON memory_index_retirements (owner_user_id, agent_id, retired_at, source_message_id);
            DROP INDEX memory_index_jobs_memory_id_idx;
            UPDATE harness_schema_version SET version=76;
        END $restore76$;

        """;
}

/// <summary>Schema 77: message vectors stay as long as their messages (KeptVectorsSchema).</summary>
public sealed class SchemaVersionSeventySevenPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task MessagesWithoutTheirVectorsAreIndexedAgainUnderTheirIdsAndAForgottenOneStaysUnfindable()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema77-{Guid.NewGuid():N}", "Kept vectors");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        await ActiveMemoryTestSupport.ConfigureAsync(cs, reranker: false);
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, KeptVectorsSchemaRollback.Sql);
        Assert.Equal(76, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));

        // Four messages without their vectors: one with nothing else, one with a job that failed for good, one with a job that knows the
        // id, and one that was forgotten by the id it had. All were read by Dreaming.
        var (agent, conversation) = (Guid.NewGuid(), Guid.NewGuid());
        var (plain, failed, queued, forgotten) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var ids = new Dictionary<Guid, Guid> { [plain] = Guid.NewGuid(), [failed] = Guid.NewGuid(), [queued] = Guid.NewGuid(), [forgotten] = Guid.NewGuid() };
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Harbour');
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            SELECT message, @owner, @conversation, 'user', 'The harbour lamp number ' || place || ' stays green.', clock_timestamp() - interval '121 days'
            FROM unnest(@messages::uuid[]) WITH ORDINALITY AS item(message, place);
            DELETE FROM memory_index_jobs;
            INSERT INTO memory_index_retirements (source_message_id, owner_user_id, agent_id, memory_id, reason)
            SELECT message, @owner, @agent, memory, 'dreamed_and_consolidated' FROM unnest(@messages::uuid[], @memories::uuid[]) AS item(message, memory);
            INSERT INTO memory_index_jobs (source_message_id, quarantined_at, failure_kind, failure_code, last_error)
            VALUES (@failed, clock_timestamp(), 'permanent', 'http_400', 'Refused.');
            INSERT INTO memory_index_jobs (source_message_id, memory_id) VALUES (@queued, @queued_memory);
            INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id) VALUES (@owner, @agent, @forgotten_memory, gen_random_uuid());
            WITH dream AS (
                INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at, completed_at)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'dream', 'succeeded', clock_timestamp(), clock_timestamp()) RETURNING id)
            INSERT INTO memory_dream_receipts (source_message_id, owner_user_id, agent_id, maintenance_run_id, outcome, content_hash, stage)
            SELECT message.id, @owner, @agent, dream.id, 'processed', sha256(convert_to(message.content, 'UTF8')), 1 FROM messages message, dream;
            """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("messages", ids.Keys.ToArray()), ("memories", ids.Values.ToArray()),
            ("failed", failed), ("queued", queued), ("queued_memory", ids[queued]), ("forgotten_memory", ids[forgotten]));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.Equal(4L, await ScalarAsync<long>(cs, """
                SELECT count(*) FROM memory_index_jobs job JOIN unnest(@messages::uuid[], @memories::uuid[]) AS item(message, memory)
                    ON job.source_message_id=item.message AND job.memory_id=item.memory
                """, ("messages", ids.Keys.ToArray()), ("memories", ids.Values.ToArray())));
            Assert.Equal(failed, await ScalarAsync<Guid>(cs, "SELECT source_message_id FROM memory_index_jobs WHERE quarantined_at IS NOT NULL"));
        }
        Assert.Equal(4L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_dream_receipts"));

        // While they wait: by their ids and, for the curator, by their words.
        var store = ActiveMemoryTestSupport.Create(cs).Store;
        await ReadableAsync();
        Assert.Equal(3, (await store.SearchLexicalAsync(owner, agent, "harbour lamp", 10, token)).Count);
        Assert.Empty(await store.SearchAsync(owner, agent, "harbour lamp", 10, token));

        // Once they are indexed: by meaning too, under the same ids. The failed one waits for its person.
        while (await store.ProcessNextIndexJobAsync(token)) { }
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(*) FROM agent_memories"));
        Assert.Equal(new[] { ids[plain], ids[queued] }.Order(), (await store.SearchAsync(owner, agent, "harbour lamp", 10, token)).Select(hit => hit.Id).Order());
        await ReadableAsync();
        Assert.Equal(3, (await store.SearchLexicalAsync(owner, agent, "harbour lamp", 10, token)).Count);

        async Task ReadableAsync()
        {
            foreach (var (message, memory) in ids)
                Assert.Equal(message == forgotten ? null : message, (await store.GetAsync(owner, agent, memory, token))?.SourceMessageId);
            Assert.Null(await store.GetAsync(owner, agent, forgotten, token));
        }
    }

    // What the age rule asked for before it deleted a vector: 121 days old, read by Dreaming, and a complete consolidation since.
    [PostgreSqlFact]
    public async Task HousekeepingKeepsTheVectorOfAnOldMessageThatDreamingHasRead()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema77-{Guid.NewGuid():N}", "Kept vectors");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        await ActiveMemoryTestSupport.ConfigureAsync(cs, reranker: false);
        var (agent, message) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (gen_random_uuid(), @owner, @agent, 'Harbour');
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            SELECT @message, @owner, id, 'user', 'The harbour lamp stays green.', clock_timestamp() - interval '121 days' FROM conversations;
            """, ("agent", agent), ("owner", owner), ("message", message));
        var memory = ActiveMemoryTestSupport.Create(cs).Store;
        Assert.True(await memory.ProcessNextIndexJobAsync(token));
        await ExecuteAsync(cs, """
            INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at, completed_at, created_at, target_revision, consolidation_complete)
            SELECT gen_random_uuid(), @owner, @agent, CASE WHEN kind='dream' THEN conversation.id END, kind, 'succeeded', at, at, at,
                CASE WHEN kind='consolidate' THEN 0 END, kind='consolidate'
            FROM conversations conversation, (VALUES ('dream', clock_timestamp() - interval '2 days'), ('consolidate', clock_timestamp() - interval '1 day')) run(kind, at);
            INSERT INTO memory_dream_pages (id, owner_user_id, agent_id, conversation_id, current_stage, stage_one_completed_at, completed_at, created_at)
            SELECT gen_random_uuid(), @owner, @agent, conversation_id, 1, completed_at, completed_at, completed_at FROM memory_maintenance_runs WHERE kind='dream';
            INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id) SELECT id, 0, @message FROM memory_dream_pages;
            INSERT INTO memory_dream_receipts (source_message_id, owner_user_id, agent_id, maintenance_run_id, outcome, content_hash, created_at, stage, page_id, projection_version)
            SELECT @message, @owner, @agent, run.id, 'processed', indexed.content_hash, run.completed_at, 1, page.id, indexed.index_version
            FROM memory_maintenance_runs run, memory_dream_pages page, agent_memories indexed WHERE run.kind='dream';
            """, ("agent", agent), ("owner", owner), ("message", message));

        var workspace = Directory.CreateTempSubdirectory("harness-kept-vectors-");
        try
        {
            var roots = TestWorkspaces.Create(workspace.FullName).AgentRoots();
            var storage = new StorageGovernanceStore(cs, roots, TimeProvider.System);
            var ready = new DatabaseInitializationReadiness();
            ready.MarkReady();
            using var housekeeping = new StorageGovernanceWorker(storage, ready, NullLogger<StorageGovernanceWorker>.Instance,
                new SavedOutputRetention(configuration, roots, TimeProvider.System, NullLogger<SavedOutputRetention>.Instance));
            await housekeeping.StartAsync(token);
            StorageHousekeepingStatus pass;
            while ((pass = (await storage.GetStatusAsync(owner, token)).Housekeeping!).LastCompletedAt is null) await Task.Delay(20, token);
            await housekeeping.StopAsync(token);

            Assert.Empty(pass.LastFailedSteps);
            Assert.Equal(1L, (await storage.GetStatusAsync(owner, token)).SemanticIndexCount);
            Assert.Equal(message, Assert.Single(await memory.SearchAsync(owner, agent, "harbour lamp", 10, token)).SourceMessageId);
        }
        finally { workspace.Delete(recursive: true); }
    }
}
