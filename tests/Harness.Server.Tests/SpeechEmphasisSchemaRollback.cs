namespace Harness.Server.Tests;

// Restores the schema-57 catalog from schema 58 (voice transcript emphasis markup), after schema 59's step.
public static class SpeechEmphasisSchemaRollback
{
    internal const string RestoreSchemaFiftySevenSql = TaskLedgerSchemaRollback.RestoreSchemaFiftyEightSql + """
        DO $restore57$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 58 THEN RETURN; END IF;
            DROP TRIGGER channel_inbound_events_clear_stale_content_markup ON channel_inbound_events;
            DROP FUNCTION harness_clear_stale_content_markup();
            ALTER TABLE channel_inbound_events DROP COLUMN content_markup;
            UPDATE harness_schema_version SET version=57;
        END $restore57$;
        """;
}
