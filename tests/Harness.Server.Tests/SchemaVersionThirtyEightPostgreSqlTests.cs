using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 38 (ChannelAddresseeScores.RetireSql, docs/channels.md "Audience scoring"): a score follows its event's text. A new
/// text or turn revision removes the row; the text gone (a delete, its deletion marker, or payload pruning) nulls the people's labels and keeps
/// the numbers; rows of messages deleted before schema 38 lose their labels in the migration. RestoreSchemaThirtySevenSql is
/// the release's down-SQL: it restores schema 36's trigger (a new turn revision only) and stamps version 37; labels already
/// removed stay removed. It acts only while the trigger watches the content, so it composes with the earlier steps'
/// down-SQL. Run the schema-37 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtyEightPostgreSqlTests
{
    internal const string RestoreSchemaThirtySevenSql = """
        DO $restore38$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid=to_regclass(format('%I.channel_inbound_events', current_schema()))
                    AND tgname='channel_inbound_events_retire_addressee_score' AND pg_get_triggerdef(oid) LIKE '%OF content, turn_revision%') THEN
                UPDATE harness_schema_version SET version = 37;
                CREATE OR REPLACE FUNCTION harness_retire_edited_addressee_score() RETURNS trigger LANGUAGE plpgsql AS $function$
                BEGIN
                    DELETE FROM channel_addressee_scores WHERE event_id = NEW.id;
                    RETURN NULL;
                END $function$;
                DROP TRIGGER channel_inbound_events_retire_addressee_score ON channel_inbound_events;
                CREATE TRIGGER channel_inbound_events_retire_addressee_score AFTER UPDATE OF turn_revision ON channel_inbound_events
                    FOR EACH ROW WHEN (NEW.turn_revision IS DISTINCT FROM OLD.turn_revision)
                    EXECUTE FUNCTION harness_retire_edited_addressee_score();
            END IF;
        END $restore38$;
        """;

    [PostgreSqlFact]
    public async Task AScoreFollowsItsEventsTextAndTheDownSqlRestoresSchemaThirtySeven()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema38-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema38-upgrade-{Guid.NewGuid():N}", "Upgrade");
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
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room','text',TRUE,TRUE);
            """, ("owner", owner), ("agent", agent), ("account", account), ("conversation", conversation), ("binding", binding));
        // Below schema 46 a row also holds the legacy and shadow decisions (SchemaVersionFortySixPostgreSqlTests).
        var (decisionColumns, decisionValues) = ("", "");
        async Task<Guid> ScoredAsync(string text)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync(cs, $$"""
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                        native_user_id,native_message_id,content,channel_mode,status,disposition,binding_id)
                    VALUES(@event,@owner,@account,@key,'message','group','room','u1',@key,@text,'text','ignored','agent_name_not_present',@binding);
                INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                        latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,{{decisionColumns}}history_lines,roster_source,
                        present_count,active_speakers,crowded)
                    VALUES(@event,@owner,@binding,@conversation,'text',now(),'rc2.1',12.5,0.2,0.01,0.01,
                        '[{"label":"Nova","isAgent":true,"probability":0.2},{"label":"Dana","isAgent":false,"probability":0.7}]',
                        'ignore','none',{{decisionValues}}0,'activity',NULL,1,FALSE);
                """, ("owner", owner), ("account", account), ("conversation", conversation), ("binding", binding), ("event", id),
                ("key", id.ToString("N")), ("text", text));
            return id;
        }
        Task<string> State(Guid id) => ScalarAsync<string>(cs, """
            SELECT COALESCE((SELECT CASE WHEN people IS NULL THEN 'numbers' ELSE 'labels' END || '/' || agent_probability
                FROM channel_addressee_scores WHERE event_id=@event), 'none')
            """, ("event", id));

        // Any other change keeps the score.
        var kept = await ScoredAsync("anyone around");
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET updated_at=clock_timestamp(), content=content WHERE id=@event", ("event", kept));
        Assert.Equal("labels/0.2", await State(kept));
        // A new text (an admitted message's edit while its run has not finished keeps its turn revision) removes it.
        var edited = await ScoredAsync("anyone around");
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='Nova, anyone around' WHERE id=@event", ("event", edited));
        Assert.Equal("none", await State(edited));
        // The text gone (a delete or pruning): the labels go, the numbers stay.
        var deleted = await ScoredAsync("anyone around");
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content=NULL, disposition='message_deleted' WHERE id=@event", ("event", deleted));
        Assert.Equal("numbers/0.2", await State(deleted));
        // A deleted admitted message whose run the delete cancelled keeps the deletion marker as its text: that is the text
        // gone too, and the shadow worker never scores the marker (its pending read skips deleted messages).
        var marked = await ScoredAsync("anyone around");
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='[Deleted channel message.]', disposition='message_deleted' WHERE id=@event",
            ("event", marked));
        Assert.Equal("numbers/0.2", await State(marked));

        // Down, twice (idempotent): version 37, schema 36's trigger, and this build refuses the database. A delete then
        // keeps the labels, as schema 37 did, and an edit (a new turn revision) still removes the row.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + RestoreSchemaThirtySevenSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + RestoreSchemaThirtySevenSql);
        Assert.Equal(37, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        (decisionColumns, decisionValues) = ("legacy_decision,shadow_decision,shadow_reason,", "'ignore','ignore','none',");
        Assert.Equal("numbers/0.2", await State(deleted));
        var deletedBefore = await ScoredAsync("anyone around");
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content=NULL WHERE id=@event", ("event", deletedBefore));
        Assert.Equal("labels/0.2", await State(deletedBefore));
        // Schema 37 deleted an admitted message's row only on a new turn revision, so the marker kept the labels.
        var markedBefore = await ScoredAsync("anyone around");
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='[Deleted channel message.]', disposition='message_deleted' WHERE id=@event",
            ("event", markedBefore));
        Assert.Equal("labels/0.2", await State(markedBefore));
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='x', turn_revision=turn_revision + 1 WHERE id=@event", ("event", kept));
        Assert.Equal("none", await State(kept));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 37 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the deleted-message diagnostics reduce to their actual labels-free chatter reasons.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('channel_addressee_scores') IS NULL"));
        Assert.Equal(2L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM channel_chatter_history WHERE event_id IN (@deleted,@marked) AND live_reason='none'
            """, ("deleted", deletedBefore), ("marked", markedBefore)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
