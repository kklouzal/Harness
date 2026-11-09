using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 6 (review/whole-audit-20261106/audiogen.md): the music and sound-effect generation defaults. A schema-5 database
/// migrates in place, keeps its defaults, and ends with the catalog a fresh schema-6 database has; the new defaults name
/// shared providers only and never appear on a private row.
/// </summary>
public sealed class SchemaVersionSixPostgreSqlTests
{
    // Everything schema 6 added, taken away again.
    internal const string RestoreSchemaFiveSql = SchemaVersionSevenPostgreSqlTests.RestoreSchemaSixSql + """
        UPDATE harness_schema_version SET version = 5;
        ALTER TABLE provider_defaults DROP CONSTRAINT provider_defaults_private_no_audio,
            DROP COLUMN default_music_generation_provider_id, DROP COLUMN default_sound_effect_generation_provider_id;
        DO $restore$ BEGIN
            EXECUTE regexp_replace(pg_get_functiondef('harness_validate_provider_defaults'::regproc),
                ',\s*NEW\.default_music_generation_provider_id,\s*NEW\.default_sound_effect_generation_provider_id', '');
        END $restore$;

        """;

    [PostgreSqlFact]
    public async Task SchemaFiveMigratesInPlaceAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema6-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema6-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaFiveSql);
        Assert.False(await ScalarAsync<bool>(cs,
            "SELECT prosrc LIKE '%music_generation%' FROM pg_proc WHERE oid='harness_validate_provider_defaults'::regproc"));
        Assert.False(await ScalarAsync<bool>(cs, """
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='provider_defaults'::regclass
                AND attname='default_music_generation_provider_id' AND NOT attisdropped)
            """));
        var provider = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
            VALUES (@id, 'Images', 'automatic1111', 'http://images.invalid/', 'last-generation', 60, TRUE, 50);
            UPDATE provider_defaults SET default_image_generation_provider_id=@id WHERE owner_user_id IS NULL;
            """, ("id", provider));
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 5 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(provider, await ScalarAsync<Guid>(cs, "SELECT default_image_generation_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT default_music_generation_provider_id IS NULL AND default_sound_effect_generation_provider_id IS NULL
            FROM provider_defaults WHERE owner_user_id IS NULL
            """));
        // A shared provider may be either default; a missing one may not, and a private row holds neither.
        await ExecuteAsync(cs, """
            UPDATE provider_defaults SET default_music_generation_provider_id=@id, default_sound_effect_generation_provider_id=@id
            WHERE owner_user_id IS NULL
            """, ("id", provider));
        var missing = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
            "UPDATE provider_defaults SET default_sound_effect_generation_provider_id=gen_random_uuid() WHERE owner_user_id IS NULL"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, missing.SqlState);
        var privateRow = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, """
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id, default_music_generation_provider_id)
            VALUES (@owner, @chat, @id)
            """, ("owner", owner), ("chat", provider), ("id", provider)));
        Assert.Equal("provider_defaults_private_no_audio", privateRow.ConstraintName);
        await ExecuteAsync(cs, """
            UPDATE provider_defaults SET default_music_generation_provider_id=NULL, default_sound_effect_generation_provider_id=NULL
            WHERE owner_user_id IS NULL
            """);

        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
