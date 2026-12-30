namespace Harness.Server.Tests;

// Restores the schema-62 catalog from schema 63 (skills of up to 64 KiB, and the form a skill was sent in). Only for a
// database that holds neither a larger skill nor two forms of one delivery.
public static class LargeSkillSchemaRollback
{
    internal const string RestoreSchemaSixtyTwoSql = """
        DO $restore62$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 63 THEN RETURN; END IF;
            ALTER TABLE skill_revisions DROP CONSTRAINT skill_revisions_body_check;
            ALTER TABLE skill_revisions ADD CONSTRAINT skill_revisions_body_check CHECK(octet_length(body) BETWEEN 1 AND 8192);
            ALTER TABLE skill_context_deliveries DROP CONSTRAINT skill_context_deliveries_pkey;
            ALTER TABLE skill_context_deliveries DROP COLUMN form;
            ALTER TABLE skill_context_deliveries ADD CONSTRAINT skill_context_deliveries_pkey PRIMARY KEY(scope_id,window_key,skill_id,revision);
            ALTER TABLE skill_context_deliveries DROP CONSTRAINT skill_context_deliveries_delivery_order_check;
            ALTER TABLE skill_context_deliveries ADD CONSTRAINT skill_context_deliveries_delivery_order_check CHECK(delivery_order BETWEEN 0 AND 11);
            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
