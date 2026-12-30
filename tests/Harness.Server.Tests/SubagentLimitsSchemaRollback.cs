namespace Harness.Server.Tests;

// The undo statements of one part of schema 63 for SchemaSixtyTwoRestore (automatic subagent activity limits), with the
// row schema 62 seeded.
public static class SubagentLimitsSchemaRollback
{
    internal const string Steps = """

            ALTER TABLE subagent_settings DROP CONSTRAINT subagent_settings_active_children_check, DROP CONSTRAINT subagent_settings_team_active_check;
            ALTER TABLE subagent_settings ALTER COLUMN active_children_per_agent SET DEFAULT 4, ALTER COLUMN active_members_per_team SET DEFAULT 8;
            UPDATE subagent_settings SET active_children_per_agent=4, active_members_per_team=8, revision=0;
            ALTER TABLE subagent_settings
                ADD CONSTRAINT subagent_settings_active_children_check CHECK (active_children_per_agent BETWEEN 1 AND 16),
                ADD CONSTRAINT subagent_settings_team_active_check CHECK (active_members_per_team BETWEEN 1 AND 64);
        """;
}
