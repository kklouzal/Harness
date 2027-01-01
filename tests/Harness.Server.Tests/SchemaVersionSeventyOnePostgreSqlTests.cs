using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-70 catalog from schema 75: what follows schema 71, and schema 71 itself, which only added a column.
public static class BranchedCheckpointsSchemaRollback
{
    internal const string Sql = SkillSourceTriggerSchemaRollback.Sql + """
        DO $restore70$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 71 THEN RETURN; END IF;
            ALTER TABLE coding_checkpoints DROP COLUMN copied_from_id;
            UPDATE harness_schema_version SET version=70;
        END $restore70$;

        """;
}

/// <summary>Schema 71: the checkpoints a conversation recorded before the upgrade are its own (ConversationBranchSchema.CheckpointsSql).</summary>
public sealed class SchemaVersionSeventyOnePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryCheckpointAsTheConversationsOwn()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema71-{Guid.NewGuid():N}", "Branched checkpoints");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, BranchedCheckpointsSchemaRollback.Sql);
        Assert.Equal(70, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        var (agent, conversation, project, checkpoint) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Parser');
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit) VALUES (@project, @owner, 'Tools', 'main', 'ready', repeat('a', 40));
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                VALUES (@conversation, @project, @owner, @agent, 'harness/parser-1', repeat('a', 40), 'present');
            INSERT INTO coding_checkpoints (id, conversation_id, sequence, kind, ref_name, commit_sha, tree_sha, label)
                VALUES (@checkpoint, @conversation, 1, 'base', 'refs/harness/checkpoints/x/y', repeat('a', 40), repeat('b', 40), 'Branch created');
            """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("project", project), ("checkpoint", checkpoint));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            var kept = await new CodingStore(cs).GetCheckpointAsync(owner, conversation, checkpoint, token);
            Assert.Equal(("Branch created", null, checkpoint), (kept!.Label, kept.CopiedFromId, kept.OriginalId));
        }
    }
}
