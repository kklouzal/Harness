namespace Harness.Server.Tests;

// Restores the schema-56 catalog from schema 57 (when each voice reply was heard to stop), after schema 58's step.
public static class HeardPlaybackSchemaRollback
{
    internal const string RestoreSchemaFiftySixSql = SpeechEmphasisSchemaRollback.RestoreSchemaFiftySevenSql + """
        DO $restore56$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 57 THEN RETURN; END IF;
            ALTER TABLE channel_voice_outbox DROP COLUMN audio_ended_at, DROP COLUMN heard_content;
            UPDATE harness_schema_version SET version=56;
        END $restore56$;
        """;
}
