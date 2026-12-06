using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 37 (AudienceRoster.SchemaSql, docs/channels.md "Audience roster"): a score row's roster source, present and
/// active-speaker counts and crowded flag, all null on rows scored before, all set (present only for "presence") after.
/// RestoreSchemaThirtySixSql is the release's down-SQL: it drops the constraint and the columns and stamps version 36. It
/// acts only while the columns exist, so it composes with the earlier steps' down-SQL. Run the schema-36 image's
/// migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtySevenPostgreSqlTests
{
    internal const string RestoreSchemaThirtySixSql = """
        DO $restore37$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=to_regclass(format('%I.channel_addressee_scores', current_schema()))
                    AND attname='roster_source' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 36;
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT IF EXISTS channel_addressee_scores_roster_check;
                ALTER TABLE channel_addressee_scores DROP COLUMN roster_source, DROP COLUMN present_count,
                    DROP COLUMN active_speakers, DROP COLUMN crowded;
            END IF;
        END $restore37$;
        """;

    [PostgreSqlFact]
    public async Task ScoresRecordTheirRosterAndTheDownSqlRestoresSchemaThirtySix()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema37-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema37-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql);

        var (agent, account, conversation, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,require_agent_name,multi_user)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room','voice',TRUE,TRUE);
            """, ("owner", owner), ("agent", agent), ("account", account), ("conversation", conversation), ("binding", binding));
        var events = new List<Guid>();
        async Task<Guid> ScoreAsync(string roster)
        {
            var id = Guid.NewGuid();
            events.Add(id);
            await ExecuteAsync(cs, $$"""
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                        native_user_id,native_message_id,content,channel_mode,status,disposition,binding_id)
                    VALUES(@event,@owner,@account,@key,'message','group','room','u1',@key,'hi','voice','admitted','turn_admitted',@binding);
                INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                        latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,history_lines,roster_source,present_count,active_speakers,crowded)
                    SELECT @event,@owner,@binding,@conversation,'voice',now(),'rc2.1',12.5,0.99,0.01,0.01,
                        '[{"label":"Nova","isAgent":true,"probability":0.99}]','respond','call',0,{{roster}};
                """, ("owner", owner), ("account", account), ("conversation", conversation), ("binding", binding), ("event", id),
                ("key", id.ToString("N")));
            return id;
        }
        // Before schema 37 every field is null; after, a source and its counts.
        await ScoreAsync("NULL,NULL,NULL,NULL");
        await ScoreAsync("'presence',3,1,FALSE");
        await ScoreAsync("'recent_speakers',NULL,9,TRUE");
        await ScoreAsync("'activity',NULL,0,FALSE");
        foreach (var bad in new[]
                 {
                     "'presence',NULL,1,FALSE", "'recent_speakers',3,1,FALSE", "'other',NULL,1,FALSE", "'activity',NULL,-1,FALSE",
                     "'activity',NULL,1,NULL", "'presence',-1,1,FALSE", "NULL,NULL,1,NULL",
                 })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ScoreAsync(bad))).SqlState);

        // Down, twice (idempotent): version 36, no columns, the rows stay, and this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + RestoreSchemaThirtySixSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + RestoreSchemaThirtySixSql);
        Assert.Equal(36, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='channel_addressee_scores'::regclass
                AND attname IN ('roster_source','present_count','active_speakers','crowded') AND NOT attisdropped
            """));
        Assert.Equal(4L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_addressee_scores"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 36 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: all four actual reasons survive without roster data.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('channel_addressee_scores') IS NULL"));
        Assert.Equal(4L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_chatter_history WHERE live_reason='call'"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
