using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 51 attaches detected speech duration to the original voice inbox receipt.</summary>
public sealed class SchemaVersionFiftyOnePostgreSqlTests
{
    internal const string RestoreSchemaFiftySql = SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql + """
        DO $restore50$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                    AND attname='voice_speech_milliseconds' AND NOT attisdropped) THEN
                DROP TRIGGER channel_inbound_events_retire_voice_sidechat_score ON channel_inbound_events;
                ALTER TABLE channel_inbound_events DROP COLUMN voice_speech_milliseconds;
                CREATE TRIGGER channel_inbound_events_retire_voice_sidechat_score AFTER UPDATE ON channel_inbound_events
                    FOR EACH ROW WHEN (NEW.turn_revision IS DISTINCT FROM OLD.turn_revision
                        OR NEW.source_mutation_revision IS DISTINCT FROM OLD.source_mutation_revision
                        OR NEW.binding_id IS DISTINCT FROM OLD.binding_id
                        OR NEW.route_generation IS DISTINCT FROM OLD.route_generation
                        OR NEW.connection_generation IS DISTINCT FROM OLD.connection_generation
                        OR NEW.voice_others_speaking IS DISTINCT FROM OLD.voice_others_speaking
                        OR (NEW.disposition = 'message_deleted' AND NEW.disposition IS DISTINCT FROM OLD.disposition))
                    EXECUTE FUNCTION harness_retire_voice_sidechat_score();
                UPDATE harness_schema_version SET version=50;
            END IF;
        END $restore50$;
        """;

    [PostgreSqlFact]
    public async Task SpeechLengthMigrationRestoresItsSourceRetirementAndPreservesUnknown()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema51-{Guid.NewGuid():N}", "Detected speech migration");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        var freshCatalog = await CatalogAsync(cs);

        await ExecuteAsync(cs, RestoreSchemaFiftySql);
        await ExecuteAsync(cs, RestoreSchemaFiftySql);
        Assert.Equal(50, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        var (account, receipt) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state, enabled)
            VALUES (@account, @owner, 'Detected speech migration', 'cloak', '{}'::jsonb, 'authenticated', TRUE);
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                native_conversation_id, native_user_id, native_message_id, content, channel_mode, status)
            VALUES (@receipt, @owner, @account, 'voice:legacy', 'message', 'group', 'room', 'speaker',
                'voice:legacy', 'A historical utterance', 'voice', 'received');
            """, ("account", account), ("owner", owner.Id), ("receipt", receipt));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT voice_speech_milliseconds IS NULL FROM channel_inbound_events WHERE id=@id", ("id", receipt)));
    }
}
