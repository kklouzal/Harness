using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Test fixtures for restoring historical catalogs. These do not settle live voice work.
public sealed class EsphomeVoiceSchemaRollback
{
    internal const string RestoreSchemaFiftyThreeSql = """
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
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = upgraded.ConnectionString;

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
