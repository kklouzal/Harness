using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 35 (ChannelAddresseeScores.SchemaSql, docs/channels.md "Audience scoring"): channel_addressee_scores, owner-scoped
/// and removed with its inbound event, and channel_inbound_events.disposition_detail ("name_mentioned").
/// RestoreSchemaThirtyFourSql is the release's down-SQL: it drops the table, the column and the two indexes and stamps
/// version 34. It acts only while the table exists, so it composes with the earlier steps' down-SQL. Run the schema-34
/// image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtyFivePostgreSqlTests
{
    internal const string RestoreSchemaThirtyFourSql = """
        DO $restore35$ BEGIN
            IF to_regclass(format('%I.channel_addressee_scores', current_schema())) IS NOT NULL THEN
                UPDATE harness_schema_version SET version = 34;
                DROP TABLE channel_addressee_scores;
                DROP INDEX IF EXISTS channel_inbound_events_binding_time_idx;
                DROP INDEX IF EXISTS channel_voice_outbox_binding_time_idx;
                ALTER TABLE channel_inbound_events DROP COLUMN IF EXISTS disposition_detail;
            END IF;
        END $restore35$;
        """;

    [PostgreSqlFact]
    public async Task ScoresFollowTheirEventAndTheDownSqlRestoresSchemaThirtyFour()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema35-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema35-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql);

        var (agent, account, conversation, binding, inbound) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                    native_user_id,native_message_id,content,channel_mode,status,disposition,disposition_detail,binding_id)
                VALUES(@event,@owner,@account,'k1','message','group','room','u1','m1','tell Nova hi','voice','ignored',
                    'agent_name_not_present','name_mentioned',@binding);
            INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                    latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,history_lines)
                VALUES(@event,@owner,@binding,@conversation,'voice',now(),'rc2.1',12.5,0.4,0.1,0.05,
                    '[{"label":"Nova","isAgent":true,"probability":0.4}]','ignore','mention',0);
            """, ("owner", owner), ("agent", agent), ("account", account), ("conversation", conversation), ("binding", binding),
            ("event", inbound));
        // A score without a model answer must say why; a detail is one of the known ones.
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, """
            UPDATE channel_addressee_scores SET agent_probability=NULL WHERE event_id=@event
            """, ("event", inbound)))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, """
            UPDATE channel_inbound_events SET disposition_detail='other' WHERE id=@event
            """, ("event", inbound)))).SqlState);
        await ExecuteAsync(cs, "DELETE FROM channel_inbound_events WHERE id=@event", ("event", inbound));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_addressee_scores"));

        // Down, twice (idempotent): version 34, no table or column, and this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + RestoreSchemaThirtyFourSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + RestoreSchemaThirtyFourSql);
        Assert.Equal(34, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT to_regclass('channel_addressee_scores') IS NOT NULL"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass AND attname='disposition_detail' AND NOT attisdropped
            """));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 34 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
