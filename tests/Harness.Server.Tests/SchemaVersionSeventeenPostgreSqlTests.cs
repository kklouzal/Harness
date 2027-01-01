using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 17 (docs/channels.md#only-when-addressed): channel_bindings.require_agent_name is allowed on any group binding
/// (it was voice only), channel_inbound_events.context_event_id records the event whose turn carried an unaddressed
/// message as context, and failure_dismissed_at on inbound events and outbox rows takes a failure out of the Channels
/// page's counts. RestoreSchemaSixteenSql is the release's down-SQL: text bindings lose the requirement (they answer
/// every message again), carried and dismissed marks are dropped, and the voice-only check returns. Run the schema-16
/// image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionSeventeenPostgreSqlTests
{
    internal static readonly string RestoreSchemaSixteenSql = SchemaVersionEighteenPostgreSqlTests.RestoreSchemaSeventeenSql + """
        UPDATE harness_schema_version SET version = 16;
        UPDATE channel_bindings SET require_agent_name = FALSE WHERE channel_mode <> 'voice';
        ALTER TABLE channel_bindings DROP CONSTRAINT channel_bindings_require_agent_name_group_check;
        ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_require_agent_name_voice_check
            CHECK (NOT require_agent_name OR channel_mode = 'voice');
        DROP INDEX channel_inbound_events_unaddressed_idx;
        ALTER TABLE channel_inbound_events DROP COLUMN context_event_id;
        ALTER TABLE channel_inbound_events DROP COLUMN failure_dismissed_at;
        ALTER TABLE channel_outbox DROP COLUMN failure_dismissed_at;
        """;

    [PostgreSqlFact]
    public async Task SchemaSixteenMigratesInPlaceAllowsTheRequirementOnGroupTextAndTheDownSqlRestoresTheVoiceCheck()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema17-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema17-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Schema 17: a group text binding may have the requirement, a direct one may not.
        var (agent, account) = (Guid.NewGuid(), Guid.NewGuid());
        var (text, direct) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@text_conversation,@owner,@agent,'Text'),(@direct_conversation,@owner,@agent,'Direct');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,require_agent_name)
                VALUES(@text,@owner,@account,@agent,@text_conversation,'Text','group','server','room','text',TRUE);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode)
                VALUES(@direct,@owner,@account,@agent,@direct_conversation,'Direct','direct',NULL,'dm','text');
            """, ("owner", owner), ("agent", agent), ("account", account), ("text", text), ("direct", direct),
            ("text_conversation", Guid.NewGuid()), ("direct_conversation", Guid.NewGuid()));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@binding", ("binding", direct)))).SqlState);

        // Down: the text binding answers everything again, the voice-only check is back, the columns and index are gone.
        await ExecuteAsync(cs, RestoreSchemaSixteenSql);
        Assert.False(await ScalarAsync<bool>(cs, "SELECT require_agent_name FROM channel_bindings WHERE id=@binding", ("binding", text)));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@binding", ("binding", text)))).SqlState);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid IN ('channel_inbound_events'::regclass,'channel_outbox'::regclass) " +
            "AND attname IN ('context_event_id','failure_dismissed_at') AND NOT attisdropped"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relname IN ('channel_inbound_events_unaddressed_idx','channel_inbound_events_context_idx') AND relnamespace=current_schema()::regnamespace"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 16 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the requirement can be set on the text binding and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@binding", ("binding", text));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT require_agent_name FROM channel_bindings WHERE id=@binding", ("binding", text)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
