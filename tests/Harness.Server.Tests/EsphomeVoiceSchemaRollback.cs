using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Test fixtures for restoring historical catalogs. These do not settle live voice work.
public sealed class EsphomeVoiceSchemaRollback
{
    internal const string RestoreSchemaFiftyFourSql = ProviderCallSchemaRollback.RestoreSchemaFiftyFiveSql + """
        DO $restore54$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 55 THEN RETURN; END IF;

            ALTER TABLE esphome_voice_devices DROP COLUMN end_silence_ms,
                DROP COLUMN require_agent_name, DROP COLUMN continuous_listening;
            UPDATE harness_schema_version SET version=54;
        END $restore54$;
        """;

    internal const string RestoreSchemaFiftyThreeSql = RestoreSchemaFiftyFourSql + """
        DO $restore_voice_evidence$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 54 THEN RETURN; END IF;
            DROP TRIGGER channel_inbound_events_retire_playback_evidence ON channel_inbound_events;
            DROP FUNCTION harness_retire_voice_playback_evidence();
            ALTER TABLE channel_inbound_events DROP COLUMN voice_unstarted_outbox_id;
            ALTER TABLE esphome_voice_devices DROP COLUMN needs_private_conversation;
            UPDATE harness_schema_version SET version=53;
        END $restore_voice_evidence$;
        """;

    internal const string RestoreSchemaFiftyTwoSql = RestoreSchemaFiftyThreeSql + """
        DO $restore_esphome$ DECLARE current_ddl text; restored_ddl text; BEGIN
            IF (SELECT version FROM harness_schema_version) <> 53 THEN RETURN; END IF;

            -- Replace the appended voice clauses without dropping the functions' grants or fixed search paths.
            current_ddl := replace(pg_get_functiondef('harness_activation_live(uuid)'::regprocedure), E'\r\n', E'\n');
            restored_ddl := replace(current_ddl,
                E'\n        OR NOT harness_esphome_voice_current(authority.owner_user_id, authority.esphome_voice_device_id, authority.esphome_voice_revision)', '');
            IF restored_ddl = current_ddl THEN RAISE EXCEPTION 'Missing schema-53 activation authority clause'; END IF;
            EXECUTE restored_ddl;

            current_ddl := replace(pg_get_functiondef('harness_owners_with_goal_evidence()'::regprocedure), E'\r\n', E'\n');
            restored_ddl := replace(current_ddl,
                E'\nAND NOT EXISTS (\n    SELECT 1 FROM runs voice_origin WHERE voice_origin.id=harness_esphome_wake_origin(wake.kind, wake.source_id, wake.owner_user_id)\n      AND (voice_origin.status=''cancelled'' OR NOT harness_esphome_voice_current(voice_origin.owner_user_id,\n          voice_origin.esphome_voice_device_id, voice_origin.esphome_voice_revision)))', '');
            IF restored_ddl = current_ddl THEN RAISE EXCEPTION 'Missing schema-53 voice wake clause'; END IF;
            EXECUTE restored_ddl;

            DROP FUNCTION harness_owners_with_unsettled_esphome_voice(boolean);
            DROP FUNCTION harness_owners_with_enabled_esphome_voice();
            DROP FUNCTION harness_esphome_wake_origin(text, uuid, uuid);
            DROP FUNCTION harness_esphome_run_origin(uuid, uuid);
            DROP FUNCTION harness_esphome_voice_current(uuid, uuid, uuid);
            DROP INDEX runs_esphome_voice_unsettled_idx;
            current_ddl := replace(pg_get_functiondef('harness_owners_with_active_memory()'::regprocedure), E'\r\n', E'\n');
            restored_ddl := replace(current_ddl,
                E'\n        OR EXISTS (SELECT 1 FROM esphome_voice_devices voice WHERE voice.owner_user_id=account.id AND voice.enabled AND voice.active_memory))', ')');
            IF restored_ddl = current_ddl THEN RAISE EXCEPTION 'Missing schema-53 active memory owner clause'; END IF;
            EXECUTE restored_ddl;

            ALTER TABLE runs DROP COLUMN esphome_voice_device_id, DROP COLUMN esphome_voice_revision,
                DROP COLUMN esphome_voice_active_memory, DROP COLUMN esphome_voice_active_memory_summarize;
            DROP TABLE esphome_voice_devices;
            UPDATE harness_schema_version SET version=52;
        END $restore_esphome$;
        """;

    [PostgreSqlFact]
    public async Task VoiceSchemaRollbackRestoresItsPredecessorAndRoundTrips()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"voice-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"voice-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        var cs = upgraded.ConnectionString;

        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        await ExecuteAsync(cs, RestoreSchemaFiftyThreeSql + RestoreSchemaFiftyThreeSql);
        Assert.Equal(53, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));

        var device = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var encrypted = Enumerable.Repeat((byte)0x5A, 69).ToArray();
        await ExecuteAsync(cs, """
            INSERT INTO esphome_voice_devices (id, owner_user_id, name, host, port, agent_id, conversation_id, enabled,
                disabled_tools, active_memory, active_memory_summarize, stop_phrases, encryption_key, revision)
            VALUES (@device, @owner, 'Existing Echo', '192.168.241.201', 6053, @agent, @conversation, true,
                ARRAY['memory_search'], false, 'agent', ARRAY['stop'], @key, @revision);
            """, ("device", device), ("owner", owner.Id), ("agent", conversation.AgentId), ("conversation", conversation.Id),
            ("key", encrypted), ("revision", revision));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT NOT continuous_listening AND NOT require_agent_name AND end_silence_ms=2000 AND encryption_key=@key AND revision=@revision
                AND name='Existing Echo' AND enabled AND conversation_id=@conversation
            FROM esphome_voice_devices WHERE id=@device
            """, ("device", device), ("conversation", conversation.Id), ("key", encrypted), ("revision", revision)));
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
            "UPDATE esphome_voice_devices SET require_agent_name=true WHERE id=@device", ("device", device)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);
        var invalidSilence = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
            "UPDATE esphome_voice_devices SET end_silence_ms=550 WHERE id=@device", ("device", device)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalidSilence.SqlState);

        await ExecuteAsync(cs, "UPDATE esphome_voice_devices SET end_silence_ms=3300 WHERE id=@device", ("device", device));
        await ExecuteAsync(cs, RestoreSchemaFiftyFourSql + RestoreSchemaFiftyFourSql);
        Assert.Equal(54, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT NOT continuous_listening AND NOT needs_private_conversation AND revision=@revision AND end_silence_ms=2000
            FROM esphome_voice_devices WHERE id=@device
            """, ("device", device), ("revision", revision)));

        // The other version-54 schema already allowed continuous listening but lacked the playback evidence.
        await ExecuteAsync(cs, RestoreSchemaFiftyThreeSql + EsphomeVoiceStore.ListeningModeSql + """
            UPDATE harness_schema_version SET version=54;
            UPDATE esphome_voice_devices SET continuous_listening=true, require_agent_name=true WHERE id=@device;
            """, ("device", device));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT continuous_listening AND require_agent_name AND NOT needs_private_conversation
                AND revision=@revision AND end_silence_ms=2000
            FROM esphome_voice_devices WHERE id=@device
            """, ("device", device), ("revision", revision)));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                AND attname='voice_unstarted_outbox_id' AND NOT attisdropped)
            """));

        await ExecuteAsync(cs, RestoreSchemaFiftyTwoSql + RestoreSchemaFiftyTwoSql);
        Assert.Equal(52, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await AssertNoVoiceDeviceSchemaObjectsAsync(cs);
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    private static async Task AssertNoVoiceDeviceSchemaObjectsAsync(string connectionString)
    {
        Assert.False(await ScalarAsync<bool>(connectionString,
            "SELECT to_regclass('esphome_voice_devices') IS NOT NULL"));
        Assert.Equal(0L, await ScalarAsync<long>(connectionString, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='runs'::regclass AND NOT attisdropped AND attname LIKE 'esphome_voice_%'
            """));
        Assert.Equal(0L, await ScalarAsync<long>(connectionString, """
            SELECT count(*) FROM pg_proc WHERE pronamespace=current_schema()::regnamespace
                AND (proname LIKE '%esphome%' OR prosrc LIKE '%harness_esphome_%')
            """));
    }
}
