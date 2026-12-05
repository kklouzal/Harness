using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 36 (ChannelAudienceAdmission.SchemaSql, docs/channels.md "Audience threshold"): channel_bindings.audience_threshold,
/// greater than 0 and at most 1 on a multi-user binding only, and the "audience" live reason of a score row.
/// An edit (a new turn revision) retires the event's score. RestoreSchemaThirtyFiveSql is the release's down-SQL: it drops
/// the trigger, its function and the column, gives rows admitted by a threshold the reason
/// schema 35 would have recorded for them ("always": admitted, neither called nor native), restores the reason check and
/// stamps version 35. It acts only while the column exists, so it composes with the earlier steps' down-SQL. Run the
/// schema-35 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtySixPostgreSqlTests
{
    internal const string RestoreSchemaThirtyFiveSql = """
        DO $restore36$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=format('%I.channel_bindings', current_schema())::regclass
                    AND attname='audience_threshold' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 35;
                DROP TRIGGER IF EXISTS channel_inbound_events_retire_addressee_score ON channel_inbound_events;
                DROP FUNCTION IF EXISTS harness_retire_edited_addressee_score();
                ALTER TABLE channel_bindings DROP COLUMN audience_threshold;
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT channel_addressee_scores_live_reason_check;
                UPDATE channel_addressee_scores SET live_reason='always' WHERE live_reason='audience';
                ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_live_reason_check
                    CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'none'));
            END IF;
        END $restore36$;
        """;

    [PostgreSqlFact]
    public async Task ThresholdsBelongToMultiUserBindingsAndTheDownSqlRestoresSchemaThirtyFive()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema36-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema36-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql);

        var (agent, account, conversation, binding, inbound) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,require_agent_name,multi_user,audience_threshold)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room','voice',TRUE,TRUE,0.98);
            INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                    native_user_id,native_message_id,content,channel_mode,status,disposition,binding_id)
                VALUES(@event,@owner,@account,'k1','message','group','room','u1','m1','what time is it','voice','admitted',
                    'turn_admitted',@binding);
            INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                    latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,history_lines)
                VALUES(@event,@owner,@binding,@conversation,'voice',now(),'rc2.1',12.5,0.99,0.01,0.01,
                    '[{"label":"Nova","isAgent":true,"probability":0.99}]','respond','audience',0);
            """, ("owner", owner), ("agent", agent), ("account", account), ("conversation", conversation), ("binding", binding),
            ("event", inbound));
        // A threshold is a share in (0, 1] of a multi-user binding.
        foreach (var update in new[]
                 {
                     "UPDATE channel_bindings SET audience_threshold=0 WHERE id=@binding",
                     "UPDATE channel_bindings SET audience_threshold=1.01 WHERE id=@binding",
                     "UPDATE channel_bindings SET audience_threshold='NaN' WHERE id=@binding",
                     "UPDATE channel_bindings SET multi_user=FALSE WHERE id=@binding",
                 })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, update, ("binding", binding)))).SqlState);
        await ExecuteAsync(cs, "UPDATE channel_bindings SET audience_threshold=1 WHERE id=@binding", ("binding", binding));
        // Any other change keeps the score; an edit (a new turn revision) retires it, so the new text is scored again.
        var edited = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                    native_user_id,native_message_id,content,channel_mode,status,disposition,binding_id)
                VALUES(@event,@owner,@account,'k2','message','group','room','u1','m2','anyone around','voice','ignored',
                    'agent_name_not_present',@binding);
            INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                    latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,history_lines)
                VALUES(@event,@owner,@binding,@conversation,'voice',now(),'rc2.1',12.5,0.2,0.01,0.01,
                    '[{"label":"Nova","isAgent":true,"probability":0.2}]','ignore','none',0);
            UPDATE channel_inbound_events SET updated_at=clock_timestamp(), turn_revision=turn_revision WHERE id=@event;
            """, ("owner", owner), ("account", account), ("conversation", conversation), ("binding", binding), ("event", edited));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_addressee_scores WHERE event_id=@event", ("event", edited)));
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='Nova, anyone around', turn_revision=turn_revision + 1 WHERE id=@event",
            ("event", edited));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_addressee_scores WHERE event_id=@event", ("event", edited)));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET live_reason='other' WHERE event_id=@event", ("event", inbound)))).SqlState);

        // Down, twice (idempotent): version 35, no column, the row keeps schema 35's reason, and this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + RestoreSchemaThirtyFiveSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + RestoreSchemaThirtyFiveSql);
        Assert.Equal(35, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='channel_bindings'::regclass AND attname='audience_threshold' AND NOT attisdropped
            """));
        Assert.Equal("always", await ScalarAsync<string>(cs, "SELECT live_reason FROM channel_addressee_scores WHERE event_id=@event",
            ("event", inbound)));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET live_reason='audience' WHERE event_id=@event", ("event", inbound)))).SqlState);
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 35 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the older binding remains off and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT sidechat_enabled FROM channel_bindings WHERE id=@binding", ("binding", binding)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
