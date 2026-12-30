namespace Harness.Server.Tests;

// The undo statements of one part of schema 63 for SchemaSixtyTwoRestore (running commands moved to the background).
public static class MovedCommandSchemaRollback
{
    internal const string Steps = """

            ALTER TABLE exec_jobs DROP COLUMN moved;
            ALTER TABLE agents DROP COLUMN background_after_seconds;
        """;
}
