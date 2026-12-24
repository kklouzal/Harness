using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 61 marks the coding conversations that began as a chat and adds nothing else.</summary>
public sealed class SchemaVersionSixtyOnePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeAddsTheMoveColumnsOnceKeepsConversationsAndCanBeUndone()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema61-{Guid.NewGuid():N}", "Moved chats");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);
        const string unmoved = "SELECT count(*) FROM coding_conversations WHERE moved_from_chat_at IS NULL AND moved_root IS NULL AND chat_files_carried_at IS NULL";

        await ExecuteAsync(cs, ChatMoveSchemaRollback.RestoreSchemaSixtySql);
        await ExecuteAsync(cs, ChatMoveSchemaRollback.RestoreSchemaSixtySql);
        Assert.Equal(60, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        await ExecuteAsync(cs, """
            INSERT INTO projects (id, owner_user_id, name, default_branch, state) VALUES (@project, @owner, 'Existing', 'main', 'creating');
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                VALUES (@conversation, @project, @owner, @agent, 'harness/existing', repeat('a', 40), 'pending');
            INSERT INTO coding_conversations (conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
            """, ("owner", owner.Id), ("project", Guid.NewGuid()), ("conversation", conversation.Id), ("agent", conversation.AgentId));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.Equal(1L, await ScalarAsync<long>(cs, unmoved));
        }

        // The way back to the earlier server: a conversation that moved stays an ordinary coding conversation.
        await ExecuteAsync(cs, "UPDATE coding_conversations SET moved_from_chat_at=clock_timestamp(), moved_root='app'");
        await ExecuteAsync(cs, ChatMoveSchemaRollback.RestoreSchemaSixtySql);
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM coding_conversations"));
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
    }
}
