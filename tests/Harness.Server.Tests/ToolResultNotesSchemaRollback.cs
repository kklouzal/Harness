namespace Harness.Server.Tests;

// Restores the schema-59 catalog from schema 60 (notes on tool results).
public static class ToolResultNotesSchemaRollback
{
    internal const string RestoreSchemaFiftyNineSql = ChatMoveSchemaRollback.RestoreSchemaSixtySql + """

        DO $restore59$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 60 THEN RETURN; END IF;
            DROP TABLE tool_result_notes;
            UPDATE harness_schema_version SET version=59;
        END $restore59$;
        """;
}
