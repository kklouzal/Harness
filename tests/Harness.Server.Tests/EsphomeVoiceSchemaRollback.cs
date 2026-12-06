using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Test fixtures for restoring historical catalogs. These do not settle live voice work.
public sealed class EsphomeVoiceSchemaRollback
{
    internal const string RestoreSchemaFortyEightSql = """
        DO $restore48$ DECLARE current_ddl text; restored_ddl text; BEGIN
            IF (SELECT version FROM harness_schema_version) <> 49 THEN RETURN; END IF;

            -- Replace the appended voice clauses without dropping the functions' grants or fixed search paths.
            current_ddl := replace(pg_get_functiondef('harness_activation_live(uuid)'::regprocedure), E'\r\n', E'\n');
            restored_ddl := replace(current_ddl,
                E'\n        OR NOT harness_esphome_voice_current(authority.owner_user_id, authority.esphome_voice_device_id, authority.esphome_voice_revision)', '');
            IF restored_ddl = current_ddl THEN RAISE EXCEPTION 'Missing schema-49 activation authority clause'; END IF;
            EXECUTE restored_ddl;

            current_ddl := replace(pg_get_functiondef('harness_owners_with_goal_evidence()'::regprocedure), E'\r\n', E'\n');
            restored_ddl := replace(current_ddl,
                E'\nAND NOT EXISTS (\n    SELECT 1 FROM runs voice_origin WHERE voice_origin.id=harness_esphome_wake_origin(wake.kind, wake.source_id, wake.owner_user_id)\n      AND (voice_origin.status=''cancelled'' OR NOT harness_esphome_voice_current(voice_origin.owner_user_id,\n          voice_origin.esphome_voice_device_id, voice_origin.esphome_voice_revision)))', '');
            IF restored_ddl = current_ddl THEN RAISE EXCEPTION 'Missing schema-49 voice wake clause'; END IF;
            EXECUTE restored_ddl;

            DROP FUNCTION harness_owners_with_unsettled_esphome_voice(boolean);
            DROP FUNCTION harness_owners_with_enabled_esphome_voice();
            DROP FUNCTION harness_esphome_wake_origin(text, uuid, uuid);
            DROP FUNCTION harness_esphome_run_origin(uuid, uuid);
            DROP FUNCTION harness_esphome_voice_current(uuid, uuid, uuid);
            DROP INDEX runs_esphome_voice_unsettled_idx;
            UPDATE harness_schema_version SET version=48;
        END $restore48$;
        """;

    internal const string RestoreSchemaFortySevenSql = """
        DO $restore47$ DECLARE current_ddl text; restored_ddl text; BEGIN
            IF (SELECT version FROM harness_schema_version) <> 48 THEN RETURN; END IF;

            current_ddl := replace(pg_get_functiondef('harness_owners_with_active_memory()'::regprocedure), E'\r\n', E'\n');
            restored_ddl := replace(current_ddl,
                E'\n        OR EXISTS (SELECT 1 FROM esphome_voice_devices voice WHERE voice.owner_user_id=account.id AND voice.enabled AND voice.active_memory))', ')');
            IF restored_ddl = current_ddl THEN RAISE EXCEPTION 'Missing schema-48 active memory owner clause'; END IF;
            EXECUTE restored_ddl;

            ALTER TABLE runs DROP COLUMN esphome_voice_device_id, DROP COLUMN esphome_voice_revision,
                DROP COLUMN esphome_voice_active_memory, DROP COLUMN esphome_voice_active_memory_summarize;
            DROP TABLE esphome_voice_devices;
            UPDATE harness_schema_version SET version=47;
        END $restore47$;
        """;

    [PostgreSqlFact]
    public async Task VoiceSchemaRollbacksRestoreTheirPredecessorsAndRoundTrip()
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

        await ExecuteAsync(cs, RestoreSchemaFortyEightSql + RestoreSchemaFortyEightSql);
        Assert.Equal(48, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await AssertOnlyVoiceSchemaObjectsAsync(cs, expectedDeviceTable: true);

        await ExecuteAsync(cs, RestoreSchemaFortySevenSql + RestoreSchemaFortySevenSql);
        Assert.Equal(47, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await AssertOnlyVoiceSchemaObjectsAsync(cs, expectedDeviceTable: false);
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    private static async Task AssertOnlyVoiceSchemaObjectsAsync(string connectionString, bool expectedDeviceTable)
    {
        Assert.Equal(expectedDeviceTable, await ScalarAsync<bool>(connectionString,
            "SELECT to_regclass('esphome_voice_devices') IS NOT NULL"));
        Assert.Equal(expectedDeviceTable ? 4L : 0L, await ScalarAsync<long>(connectionString, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='runs'::regclass AND NOT attisdropped AND attname LIKE 'esphome_voice_%'
            """));
        Assert.Equal(0L, await ScalarAsync<long>(connectionString, """
            SELECT count(*) FROM pg_proc WHERE pronamespace=current_schema()::regnamespace
                AND (proname LIKE '%esphome%' OR prosrc LIKE '%harness_esphome_%')
            """));
    }
}
