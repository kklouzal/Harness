using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-68 catalog from schema 72: what came after (71 and 72), and schema 69, which only added the two functions of the search by words.
public static class MessageWordSearchSchemaRollback
{
    internal const string Sql = BranchedCheckpointsSchemaRollback.Sql + """
        DO $restore68$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 69 THEN RETURN; END IF;
            DROP FUNCTION harness_find_messages(text[], uuid[], integer);
            DROP FUNCTION harness_message_query(text);
            UPDATE harness_schema_version SET version=68;
        END $restore68$;

        """;
}

/// <summary>Schema 69: the search by words finds the messages that were there before the upgrade (MessageWordSearch).</summary>
public sealed class SchemaVersionSixtyNinePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeFromSixtyFiveFindsTheMessagesThatWereThere()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema69-{Guid.NewGuid():N}", "Word search");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        Assert.Equal(65, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace=current_schema()::regnamespace AND proname IN ('harness_find_messages', 'harness_message_query')"));
        var (agent, conversation, message) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Garden');
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                VALUES (@message, @owner, @conversation, 'user', 'The greenhouse pump has fuse F7.', '2026-05-01');
            """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("message", message));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            var (messages, _) = await ActiveMemoryTestSupport.Create(cs).Store.SearchWordsAsync(owner, agent, RecallWords.Parse("greenhouse fuse"), 6, null, token);
            Assert.Equal(message, Assert.Single(messages).Id);
        }
    }
}
