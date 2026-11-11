using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 18 (the conversation list, ConversationDirectory): conversations.created_at, null for every existing row and
/// set by the column default on every insert, and the row triggers that announce a created, deleted or relisted
/// conversation on the harness_conversation_directory channel; and messages_content_search_idx, the text index that
/// message search reads (ConversationMessageSearch). RestoreSchemaSeventeenSql is the release's down-SQL: it drops the
/// triggers, their function, the column and the index, so creation times are lost and the lists order conversations
/// without a turn as schema 17 did. Run the schema-17 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionEighteenPostgreSqlTests
{
    internal const string RestoreSchemaSeventeenSql = """
        UPDATE harness_schema_version SET version = 17;
        DROP TRIGGER conversations_directory_membership ON conversations;
        DROP TRIGGER conversations_directory_listing ON conversations;
        DROP FUNCTION harness_notify_conversation_directory();
        ALTER TABLE conversations DROP COLUMN created_at;
        """ + ConversationMessageSearch.DownSql + "\n";

    [PostgreSqlFact]
    public async Task SchemaSeventeenMigratesInPlaceKeepsExistingConversationsUndatedAndTheDownSqlDropsTheColumnAndTriggers()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema18-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema18-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        const string catalogSql = "SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid='conversations'::regclass AND attname='created_at' AND NOT attisdropped)"
            + " + (SELECT count(*) FROM pg_trigger WHERE tgrelid='conversations'::regclass AND tgname LIKE 'conversations_directory_%')"
            + " + (SELECT count(*) FROM pg_proc WHERE proname='harness_notify_conversation_directory' AND pronamespace=current_schema()::regnamespace)"
            + " + (SELECT count(*) FROM pg_class WHERE relname='messages_content_search_idx' AND relkind='i' AND relnamespace=current_schema()::regnamespace)";

        // Schema 18: an insert that names no time is dated by the column default.
        var (agent, dated, legacy, later) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@dated,@owner,@agent,'Dated');
            """, ("owner", owner), ("agent", agent), ("dated", dated));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT created_at BETWEEN clock_timestamp() - interval '1 minute' AND clock_timestamp() FROM conversations WHERE id=@id", ("id", dated)));
        // The column, two triggers, their function and the message text index.
        Assert.Equal(5L, await ScalarAsync<long>(cs, catalogSql));

        // Down: the column, both triggers, their function and the index are gone, and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaSeventeenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, catalogSql));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 17 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }
        // A conversation written by the schema-17 release.
        await ExecuteAsync(cs, "INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@legacy,@owner,@agent,'Legacy')",
            ("owner", owner), ("agent", agent), ("legacy", legacy));

        // Up again, twice: existing conversations stay undated, new ones are dated, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id IN (@dated,@legacy) AND created_at IS NULL", ("dated", dated), ("legacy", legacy)));
        await ExecuteAsync(cs, "INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@later,@owner,@agent,'Later')",
            ("owner", owner), ("agent", agent), ("later", later));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT created_at IS NOT NULL FROM conversations WHERE id=@id", ("id", later)));
        Assert.Equal(5L, await ScalarAsync<long>(cs, catalogSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
