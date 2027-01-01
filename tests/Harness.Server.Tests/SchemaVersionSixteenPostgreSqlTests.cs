using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 16 (voice stop words, docs/channels.md#voice-stop-word): channel_bindings.voice_stop_phrases, a voice binding's own
/// list, null for the default ("stop"), so every existing binding keeps today's stop word. RestoreSchemaFifteenSql is the
/// release's down-SQL: it drops the column (and its check), so a binding's own stop words are lost and every binding is back
/// on "stop". Run the schema-15 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionSixteenPostgreSqlTests
{
    internal static readonly string RestoreSchemaFifteenSql = SchemaVersionSeventeenPostgreSqlTests.RestoreSchemaSixteenSql + """
        UPDATE harness_schema_version SET version = 15;
        ALTER TABLE channel_bindings DROP COLUMN voice_stop_phrases;
        """;

    [PostgreSqlFact]
    public async Task SchemaFifteenMigratesInPlaceKeepsBindingsOnTheDefaultAndTheDownSqlDropsTheList()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema16-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema16-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // A schema-16 list, then the down step: the column and its check are gone and the version is 15.
        var (agent, conversation, account, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Claudia','Claudia');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Voice');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,voice_stop_phrases)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Voice','group','server','room','voice',ARRAY['cancel','be quiet']);
            """, ("owner", owner), ("agent", agent), ("conversation", conversation), ("account", account), ("binding", binding));
        // The check: a text binding has none, an empty list or an empty entry is no list.
        foreach (var refused in new[] { "UPDATE channel_bindings SET voice_stop_phrases='{}' WHERE id=@binding",
            "UPDATE channel_bindings SET voice_stop_phrases=ARRAY['cancel',''] WHERE id=@binding",
            "UPDATE channel_bindings SET voice_stop_phrases=ARRAY['cancel',NULL] WHERE id=@binding",
            "UPDATE channel_bindings SET voice_stop_phrases=array_fill('x'::text, ARRAY[17]) WHERE id=@binding",
            "UPDATE channel_bindings SET channel_mode='text' WHERE id=@binding" })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused, ("binding", binding)))).SqlState);

        await ExecuteAsync(cs, RestoreSchemaFifteenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid='channel_bindings'::regclass " +
            "AND attname='voice_stop_phrases' AND NOT attisdropped"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_constraint WHERE conrelid='channel_bindings'::regclass AND conname='channel_bindings_voice_stop_phrases_check'"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 15 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the binding is on the default list (null) and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT voice_stop_phrases IS NULL FROM channel_bindings WHERE id=@binding", ("binding", binding)));
        await ExecuteAsync(cs, "UPDATE channel_bindings SET voice_stop_phrases=ARRAY['cancel'] WHERE id=@binding", ("binding", binding));
        Assert.Equal(["cancel"], await ScalarAsync<string[]>(cs, "SELECT voice_stop_phrases FROM channel_bindings WHERE id=@binding", ("binding", binding)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
