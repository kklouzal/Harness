using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 50 records both release identifiers and full model weight digests.</summary>
public sealed class SchemaVersionFiftyPostgreSqlTests
{
    internal const string RestoreSchemaFortyNineSql = SchemaVersionFiftyOnePostgreSqlTests.RestoreSchemaFiftySql + """
        DO $restore49$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid=to_regclass(format('%I.channel_voice_sidechat_scores', current_schema()))
                    AND conname='channel_voice_sidechat_scores_model_revision_digest_check') THEN
                DELETE FROM channel_voice_sidechat_scores WHERE char_length(model_revision)=64;
                ALTER TABLE channel_voice_sidechat_scores DROP CONSTRAINT channel_voice_sidechat_scores_model_revision_digest_check;
                ALTER TABLE channel_voice_sidechat_scores ADD CONSTRAINT channel_voice_sidechat_scores_model_revision_check
                    CHECK (model_revision ~ '^[0-9a-f]{40}$');
                UPDATE harness_schema_version SET version=49;
            END IF;
        END $restore49$;
        """;

    [PostgreSqlFact]
    public async Task WeightDigestMigrationPreservesReleaseAuditAndAdmissionOnRollback()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema50-{Guid.NewGuid():N}", "Sidechat digest migration");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql);
        var (account, release, digest) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var weights = new string('a', 64);
        await ExecuteAsync(cs, """
            INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state, enabled)
            VALUES (@account, @owner, 'Sidechat migration', 'cloak', '{}'::jsonb, 'authenticated', TRUE);
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                native_conversation_id, native_user_id, native_message_id, content, channel_mode, status, disposition_detail)
            VALUES (@release, @owner, @account, 'release', 'message', 'group', 'room', 'speaker', 'one', 'follow-up',
                       'voice', 'admitted', 'sidechat'),
                   (@digest, @owner, @account, 'digest', 'message', 'group', 'room', 'speaker', 'two', 'follow-up',
                       'voice', 'admitted', 'sidechat');
            INSERT INTO channel_voice_sidechat_scores (event_id, owner_user_id, turn_revision, source_mutation_revision,
                model_revision, decision, admits, responded, disposition_detail)
            VALUES (@release, @owner, 0, 0, @old_revision, 'question_shortcut', TRUE, TRUE, 'sidechat'),
                   (@digest, @owner, 0, 0, @weights, 'question_shortcut', TRUE, TRUE, 'sidechat');
            """, ("account", account), ("owner", owner.Id), ("release", release), ("digest", digest),
            ("old_revision", VoiceSidechatPolicy.ModelRevision), ("weights", weights));

        const string readRevision = "SELECT model_revision FROM channel_voice_sidechat_scores WHERE event_id=@id";
        const string insertDigest = """
            INSERT INTO channel_voice_sidechat_scores (event_id, owner_user_id, turn_revision, source_mutation_revision,
                model_revision, decision, admits, responded, disposition_detail)
            VALUES (@event, @owner, 0, 0, @weights, 'question_shortcut', TRUE, TRUE, 'sidechat');
            """;
        Assert.Equal(weights, await ScalarAsync<string>(cs, readRevision, ("id", digest)));
        var unsupportedWidth = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, """
            UPDATE channel_voice_sidechat_scores SET model_revision=@revision WHERE event_id=@id
            """, ("revision", new string('a', 63)), ("id", digest)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, unsupportedWidth.SqlState);

        await ExecuteAsync(cs, RestoreSchemaFortyNineSql);
        await ExecuteAsync(cs, RestoreSchemaFortyNineSql);
        Assert.Equal(49, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(VoiceSidechatPolicy.ModelRevision, await ScalarAsync<string>(cs, readRevision, ("id", release)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM channel_voice_sidechat_scores WHERE event_id=@id", ("id", digest)));
        Assert.Equal("sidechat", await ScalarAsync<string>(cs,
            "SELECT disposition_detail FROM channel_inbound_events WHERE id=@id", ("id", digest)));
        var oldWidth = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, insertDigest,
            ("event", digest), ("owner", owner.Id), ("weights", weights)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, oldWidth.SqlState);

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
        const string currentRevision = "SELECT model_revision FROM channel_sidechat_scores WHERE event_id=@id";
        Assert.Equal(VoiceSidechatPolicy.ModelRevision, await ScalarAsync<string>(cs, currentRevision, ("id", release)));
        await ExecuteAsync(cs, insertDigest.Replace("channel_voice_sidechat_scores", "channel_sidechat_scores", StringComparison.Ordinal)
            .Replace("'sidechat'", "'model'", StringComparison.Ordinal), ("event", digest), ("owner", owner.Id), ("weights", weights));
        Assert.Equal(weights, await ScalarAsync<string>(cs, currentRevision, ("id", digest)));
    }
}
