namespace Harness.Server.Tests;

// Restores the schema-55 catalog from schema 56 (usage statistics), the first step of every older restore chain.
// review/usage-stats-20261207/rollback.sql is the same statement for the operator.
public static class ProviderCallSchemaRollback
{
    internal const string RestoreSchemaFiftyFiveSql = HeardPlaybackSchemaRollback.RestoreSchemaFiftySixSql + """
        DO $restore55$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 56 THEN RETURN; END IF;
            DROP TABLE provider_usage_hourly;
            DROP TABLE provider_calls;
            ALTER TABLE providers DROP CONSTRAINT providers_pricing_check,
                DROP COLUMN price_input_per_million, DROP COLUMN price_cached_input_per_million,
                DROP COLUMN price_cache_write_input_per_million, DROP COLUMN price_output_per_million;
            UPDATE harness_schema_version SET version=55;
        END $restore55$;
        """;
}
