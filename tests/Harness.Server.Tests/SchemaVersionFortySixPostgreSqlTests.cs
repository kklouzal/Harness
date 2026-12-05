using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 46 (ChannelAddresseeScores.LiveOnlySql, docs/channels.md "Audience scoring"): a chatter score keeps only the live
/// decision; the legacy and shadow decisions, recorded and never acted on, are dropped, and the error check is kept without
/// them. RestoreSchemaFortyFiveSql is the release's down-SQL: it adds the three columns back and stamps version 45. They are
/// reconstructed from what the row keeps, because the rules read text and replies the row does not hold: legacy respond for
/// a name mentioned or a message answered other than by the threshold, else ignore (also the column's default, so a write
/// that omits it stays valid); shadow, on every row with a model answer (the schema-45 page refuses a chatter page with a
/// scored row lacking it), respond for what was answered by a call, a bot mention or reply, or always, respond ("score") for
/// a name only mentioned at P(agent) ≥ 0.9, else ignore; rows with an error keep it null. A threshold-admitted message that
/// also named the agent (legacy respond) and a no-name follow-up (shadow "follow_up") cannot be told from the row and read
/// ignore. Schema 35's error check over the shadow columns comes back in place of schema 46's, as a schema-45 database has
/// it. It acts only while the table lacks legacy_decision, so it composes with the earlier steps' down-SQL. Run the
/// schema-45 image's migration job afterwards.
/// </summary>
public sealed class SchemaVersionFortySixPostgreSqlTests
{
    internal const string RestoreSchemaFortyFiveSql = """
        DO $restore45$ BEGIN
            IF to_regclass(format('%I.channel_addressee_scores', current_schema())) IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM pg_attribute
                    WHERE attrelid=to_regclass(format('%I.channel_addressee_scores', current_schema()))
                        AND attname='legacy_decision' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 45;
                ALTER TABLE channel_addressee_scores
                    ADD COLUMN legacy_decision text NOT NULL DEFAULT 'ignore' CHECK (legacy_decision IN ('respond', 'ignore')),
                    ADD COLUMN shadow_decision text CHECK (shadow_decision IS NULL OR shadow_decision IN ('respond', 'ignore')),
                    ADD COLUMN shadow_reason text
                        CHECK (shadow_reason IS NULL OR shadow_reason IN ('call', 'score', 'follow_up', 'native', 'always', 'none'));
                UPDATE channel_addressee_scores SET legacy_decision = 'respond'
                    WHERE live_reason = 'mention' OR live_decision = 'respond' AND live_reason <> 'audience';
                UPDATE channel_addressee_scores SET (shadow_decision, shadow_reason) = (
                        CASE WHEN live_reason IN ('call', 'native', 'always') OR live_reason = 'mention' AND agent_probability >= 0.9
                            THEN 'respond' ELSE 'ignore' END,
                        CASE WHEN live_reason IN ('call', 'native', 'always') THEN live_reason
                            WHEN live_reason = 'mention' AND agent_probability >= 0.9 THEN 'score' ELSE 'none' END)
                    WHERE error IS NULL;
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT IF EXISTS channel_addressee_scores_answer_check;
                ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_check CHECK ((error IS NULL) = (
                    shadow_decision IS NOT NULL AND shadow_reason IS NOT NULL AND agent_probability IS NOT NULL AND unclear IS NOT NULL
                    AND to_group IS NOT NULL AND latency_ms IS NOT NULL));
            END IF;
        END $restore45$;
        """;

    [PostgreSqlFact]
    public async Task ScoresKeepOnlyTheLiveDecisionAndTheDownSqlRestoresSchemaFortyFive()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema46-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema46-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql);
        const string ColumnsSql = """
            SELECT COALESCE(string_agg(attname, ',' ORDER BY attname), '') FROM pg_attribute
            WHERE attrelid='channel_addressee_scores'::regclass AND attname IN ('legacy_decision', 'shadow_decision', 'shadow_reason')
                AND NOT attisdropped
            """;
        const string DroppedSql = "SELECT count(*) FROM pg_attribute WHERE attrelid='channel_addressee_scores'::regclass AND attisdropped";
        Assert.Equal("", await ScalarAsync<string>(cs, ColumnsSql));

        var (agent, account, conversation, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var ids = new (string, object)[] { ("owner", owner), ("agent", agent), ("account", account), ("conversation", conversation), ("binding", binding) };
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            """, ids);
        async Task<Guid> ScoreAsync(string key, string live, string reason, bool failed)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync(cs, $$"""
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                        native_user_id,native_message_id,content,channel_mode,status,disposition,binding_id)
                    VALUES(@event,@owner,@account,@key,'message','group','room','u1',@key,'hi','voice','ignored','agent_name_not_present',@binding);
                INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                        latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,history_lines,error)
                    VALUES(@event,@owner,@binding,@conversation,'voice',now(),'rc2.1',
                        {{(failed ? "NULL,NULL,NULL,NULL,NULL" : "12.5,0.4,0.1,0.05,'[]'")}},@live,@reason,0,
                        {{(failed ? "'model_unavailable: missing'" : "NULL")}});
                """, [.. ids, ("event", id), ("key", key), ("live", live), ("reason", reason)]);
            return id;
        }
        var mentioned = await ScoreAsync("k1", "ignore", "mention", failed: false);
        var audience = await ScoreAsync("k2", "respond", "audience", failed: false);
        var failedScore = await ScoreAsync("k3", "ignore", "none", failed: true);
        // The error check holds without the shadow columns: a score without a model answer must say why, and one with
        // an answer has no error.
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET agent_probability=NULL WHERE event_id=@event", ("event", mentioned)))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET error='x' WHERE event_id=@event", ("event", audience)))).SqlState);

        // Down, twice (idempotent): version 45, the columns back with legacy filled and shadow set on every answered row
        // (null only with an error), schema 35's error check in place of schema 46's, and a schema-45 write (all three named)
        // works; this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + RestoreSchemaFortyFiveSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + RestoreSchemaFortyFiveSql);
        Assert.Equal(45, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("legacy_decision,shadow_decision,shadow_reason", await ScalarAsync<string>(cs, ColumnsSql));
        Assert.Equal("respond/ignore/none,ignore/ignore/none,ignore/-/-", await ScalarAsync<string>(cs, """
            SELECT string_agg(legacy_decision || '/' || COALESCE(shadow_decision, '-') || '/' || COALESCE(shadow_reason, '-'), ','
                ORDER BY e.event_key)
            FROM channel_addressee_scores s JOIN channel_inbound_events e ON e.id=s.event_id
            """));
        Assert.Equal("channel_addressee_scores_check", await ScalarAsync<string>(cs, """
            SELECT string_agg(conname, ',') FROM pg_constraint WHERE conrelid='channel_addressee_scores'::regclass
                AND conname IN ('channel_addressee_scores_check', 'channel_addressee_scores_answer_check')
            """));
        await ExecuteAsync(cs, """
            UPDATE channel_addressee_scores SET legacy_decision='respond', shadow_decision='respond', shadow_reason='score'
            WHERE event_id=@event
            """, ("event", mentioned));
        Assert.Equal("23502", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET legacy_decision=NULL WHERE event_id=@event", ("event", failedScore)))).SqlState);
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET shadow_reason='guess' WHERE event_id=@event", ("event", failedScore)))).SqlState);
        // Schema 35's check is back: an answered row needs its shadow decision.
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE channel_addressee_scores SET shadow_decision=NULL WHERE event_id=@event", ("event", audience)))).SqlState);
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 45 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Apply the historical step to verify its old schema, then upgrade through v52 and compare the current catalog.
        await ExecuteAsync(cs, LegacyChannelAddresseeSchema.LiveOnlySql);
        var dropped = await ScalarAsync<long>(cs, DroppedSql);
        await ExecuteAsync(cs, LegacyChannelAddresseeSchema.LiveOnlySql);
        Assert.Equal(dropped, await ScalarAsync<long>(cs, DroppedSql));
        Assert.Equal("", await ScalarAsync<string>(cs, ColumnsSql));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('channel_addressee_scores') IS NULL"));
        Assert.Equal("mention,model,none", await ScalarAsync<string>(cs, """
            SELECT string_agg(h.live_reason, ',' ORDER BY e.event_key)
            FROM channel_chatter_history h JOIN channel_inbound_events e ON e.id=h.event_id
            """));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
