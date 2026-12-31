namespace Harness.Server.Tests;

// Restores the schema-64 catalog from schema 65: the page history knows no wording cleanup. The cleaned page texts stay; each
// page's earlier text is in its history.
public static class SchemaSixtyFourRestore
{
    internal const string Sql = ConversationBranchSchemaRollback.Sql + """
        DO $restore64$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 65 THEN RETURN; END IF;
            UPDATE agent_memory_wiki_page_history SET cause='unrecorded' WHERE cause='wording';
            ALTER TABLE agent_memory_wiki_page_history DROP CONSTRAINT agent_memory_wiki_page_history_cause_check;
            ALTER TABLE agent_memory_wiki_page_history ADD CONSTRAINT agent_memory_wiki_page_history_cause_check
                CHECK (cause IN ('curation', 'change_review', 'consolidation', 'restore', 'unrecorded'));
            UPDATE harness_schema_version SET version=64;
        END $restore64$;

        """;
}
