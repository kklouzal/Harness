using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 52 keeps actual chatter reasons and prior destinations without Audience probabilities.</summary>
public sealed class SchemaVersionFiftyTwoPostgreSqlTests
{
    // Disposable fixtures only. An actual rollback needs the pre-52 backup for the removed scores and thresholds.
    internal const string RestoreSchemaFiftyOneSql = EsphomeVoiceSchemaRollback.RestoreSchemaFiftyTwoSql + """
        DO $restore51$ BEGIN
            IF to_regclass(format('%I.channel_chatter_history', current_schema())) IS NOT NULL THEN
                DROP TRIGGER channel_inbound_events_retire_edited_chatter_history ON channel_inbound_events;
                DROP FUNCTION harness_retire_edited_chatter_history();
                DROP TABLE channel_chatter_history;
                DROP INDEX channel_inbound_events_chatter_conversation_idx;
                ALTER TABLE channel_bindings DROP COLUMN sidechat_enabled;
                ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_disposition_detail_check;
                UPDATE channel_inbound_events SET disposition_detail=CASE disposition_detail
                    WHEN 'model' THEN 'sidechat' WHEN 'name_mentioned' THEN 'name_mentioned' ELSE NULL END;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                    CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned', 'audience', 'sidechat'));
                ALTER TABLE channel_sidechat_scores DROP CONSTRAINT channel_sidechat_scores_disposition_detail_check;
                UPDATE channel_sidechat_scores SET disposition_detail=CASE disposition_detail
                    WHEN 'model' THEN 'sidechat' WHEN 'name_mentioned' THEN 'name_mentioned' ELSE NULL END;
                ALTER TABLE channel_sidechat_scores RENAME TO channel_voice_sidechat_scores;
                ALTER TABLE channel_voice_sidechat_scores ADD CONSTRAINT channel_voice_sidechat_scores_disposition_detail_check
                    CHECK (disposition_detail IN ('name_mentioned', 'audience', 'sidechat'));
                EXECUTE $restore_scores$
        """ + LegacyChannelAddresseeSchema.ScoresSql + LegacyChannelAdmissionSchema.AudienceThresholdSql
        + LegacyChannelAddresseeSchema.RosterSql + LegacyChannelAddresseeSchema.RetireSql
        + LegacyChannelAddresseeSchema.LiveOnlySql + LegacyChannelAdmissionSchema.VoiceScoresSql
        + LegacyChannelAdmissionSchema.SourceRetirementSql + """
                $restore_scores$;
                UPDATE harness_schema_version SET version=51;
            END IF;
        END $restore51$;
        """;

    [PostgreSqlFact]
    public async Task AudienceRemovalPreservesRouteTruthAndNeverReimportsBindingDefaults()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema52-{Guid.NewGuid():N}", "Chatter migration");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        Guid oldAgent, currentAgent, oldConversation, currentConversation;
        await using (var app = new DatabaseApplicationFactory(cs, owner))
        {
            using var client = app.CreateClient();
            var historical = await PostgresTestSupport.CreateConversation(client);
            var current = await PostgresTestSupport.CreateConversation(client);
            (oldAgent, currentAgent, oldConversation, currentConversation) = (historical.AgentId, current.AgentId, historical.Id, current.Id);
        }

        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, RestoreSchemaFiftyOneSql);
        await ExecuteAsync(cs, RestoreSchemaFiftyOneSql);
        Assert.Equal(51, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        var (account, enabled, disabled, oldWake, newerWake, mention) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state, enabled)
            VALUES (@account, @owner, 'Chatter schema migration', 'cloak', '{}'::jsonb, 'authenticated', TRUE);
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                conversation_kind, native_conversation_id, multi_user, audience_threshold)
            VALUES (@enabled, @owner, @account, @old_agent, @old, 'Active', 'group', 'old', TRUE, 0.75),
                (@disabled, @owner, @account, @current_agent, @current, 'Inactive', 'group', 'current', TRUE, NULL);
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                native_conversation_id, native_user_id, native_message_id, content, channel_mode, status, disposition_detail,
                conversation_id, binding_id)
            VALUES (@old_wake, @owner, @account, 'old wake', 'message', 'group', 'current', 'speaker', 'old wake',
                    'A previous response', 'voice', 'admitted', 'audience', @current, @disabled),
                (@newer_wake, @owner, @account, 'newer wake', 'message', 'group', 'current', 'speaker', 'newer wake',
                    'Another previous response', 'voice', 'admitted', 'sidechat', NULL, @disabled),
                (@mention, @owner, @account, 'mention', 'message', 'group', 'current', 'speaker', 'mention',
                    'An unaddressed mention', 'voice', 'ignored', 'name_mentioned', @current, @disabled);
            INSERT INTO channel_addressee_scores (event_id, owner_user_id, binding_id, conversation_id, channel_mode,
                occurred_at, release, latency_ms, agent_probability, unclear, to_group, live_decision, live_reason, history_lines)
            VALUES (@old_wake, @owner, @enabled, @old, 'voice', clock_timestamp(), 'legacy', 4, 0.95, 0.01, 0.01,
                    'respond', 'always', 0),
                (@mention, @owner, @enabled, @old, 'voice', clock_timestamp(), 'legacy', 4, 0.1, 0.01, 0.01,
                    'ignore', 'none', 0);
            INSERT INTO channel_voice_sidechat_scores (event_id, owner_user_id, turn_revision, source_mutation_revision,
                model_revision, decision, admits, responded, disposition_detail)
            VALUES (@newer_wake, @owner, 0, 0, @model, 'question_shortcut', TRUE, TRUE, 'sidechat');
            """, ("account", account), ("owner", owner.Id), ("old_agent", oldAgent), ("current_agent", currentAgent),
            ("old", oldConversation), ("current", currentConversation),
            ("enabled", enabled), ("disabled", disabled), ("old_wake", oldWake), ("newer_wake", newerWake), ("mention", mention),
            ("model", VoiceSidechatPolicy.ModelRevision));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        const string readSetting = "SELECT sidechat_enabled FROM channel_bindings WHERE id=@id";
        Assert.True(await ScalarAsync<bool>(cs, readSetting, ("id", enabled)));
        Assert.False(await ScalarAsync<bool>(cs, readSetting, ("id", disabled)));
        Assert.Equal(oldConversation, await ScalarAsync<Guid>(cs,
            "SELECT conversation_id FROM channel_chatter_history WHERE event_id=@id", ("id", oldWake)));
        Assert.Equal("model", await ScalarAsync<string>(cs,
            "SELECT live_reason FROM channel_chatter_history WHERE event_id=@id", ("id", oldWake)));
        Assert.Equal("mention", await ScalarAsync<string>(cs,
            "SELECT live_reason FROM channel_chatter_history WHERE event_id=@id", ("id", mention)));
        foreach (var (scopeId, expectedCount) in new[] { (owner.Id, 2L), (Guid.NewGuid(), 0L) })
        {
            await using var scope = await OwnerDb.ScopeAsync(cs, scopeId, token);
            await using var read = new NpgsqlCommand("SELECT count(*) FROM channel_chatter_history", scope.Connection);
            Assert.Equal(expectedCount, Assert.IsType<long>(await read.ExecuteScalarAsync(token)));
        }
        Assert.Equal(2L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM channel_inbound_events WHERE id IN (@old,@newer) AND disposition_detail='model'",
            ("old", oldWake), ("newer", newerWake)));
        Assert.Equal("model", await ScalarAsync<string>(cs,
            "SELECT disposition_detail FROM channel_sidechat_scores WHERE event_id=@id", ("id", newerWake)));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT to_regclass('channel_addressee_scores') IS NULL AND to_regclass('channel_voice_sidechat_scores') IS NULL"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='channel_bindings'::regclass
                AND attname='audience_threshold' AND NOT attisdropped
            """));

        await ExecuteAsync(cs, "UPDATE channel_bindings SET sidechat_enabled=FALSE WHERE id=@id", ("id", enabled));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.False(await ScalarAsync<bool>(cs, readSetting, ("id", enabled)));
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
        const string archivedDestination = "SELECT conversation_id FROM channel_chatter_history WHERE event_id=@id AND NOT retired";
        const string retiredAnchor = "SELECT retired FROM channel_chatter_history WHERE event_id=@id AND conversation_id=@old";
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content=content WHERE id=@id", ("id", oldWake));
        Assert.Equal(oldConversation, await ScalarAsync<Guid>(cs, archivedDestination, ("id", oldWake)));
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='Corrected utterance' WHERE id=@id", ("id", oldWake));
        Assert.True(await ScalarAsync<bool>(cs, retiredAnchor, ("id", oldWake), ("old", oldConversation)));
        await ExecuteAsync(cs, "UPDATE channel_chatter_history SET retired=FALSE WHERE event_id=@id", ("id", oldWake));
        await ExecuteAsync(cs, "UPDATE channel_inbound_events SET turn_revision=turn_revision+1 WHERE id=@id", ("id", oldWake));
        Assert.True(await ScalarAsync<bool>(cs, retiredAnchor, ("id", oldWake), ("old", oldConversation)));
        await ExecuteAsync(cs, """
            UPDATE channel_inbound_events SET content=NULL WHERE id=@id;
            UPDATE channel_inbound_events SET content='[Deleted channel message.]', disposition='message_deleted' WHERE id=@id;
            """, ("id", mention));
        Assert.Equal(oldConversation, await ScalarAsync<Guid>(cs, archivedDestination, ("id", mention)));
        const string auditCount = "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id";
        const string stamp = "UPDATE channel_inbound_events SET conversation_id=@conversation WHERE id=@id";
        await ExecuteAsync(cs, stamp, ("id", newerWake), ("conversation", currentConversation));
        Assert.Equal(1L, await ScalarAsync<long>(cs, auditCount, ("id", newerWake)));
        await ExecuteAsync(cs, stamp, ("id", newerWake), ("conversation", oldConversation));
        Assert.Equal(0L, await ScalarAsync<long>(cs, auditCount, ("id", newerWake)));
    }
}
