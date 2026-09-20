using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeSettingsTests
{
    [Fact]
    public void DefaultsAllowThreeConcurrentInteractiveSessions()
    {
        Assert.Equal(3, new RuntimeSettingsDefaults(4096).InteractiveSessionLimit);
    }

    [Fact]
    public void ValidationUsesBoundedWholeTokenDomain()
    {
        RuntimeSettingsStore.ValidateReservedCompletionTokens(1);
        RuntimeSettingsStore.ValidateReservedCompletionTokens(131_072);
        Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSettingsStore.ValidateReservedCompletionTokens(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSettingsStore.ValidateReservedCompletionTokens(131_073));
    }

    [Fact]
    public void ExecTimeoutValidationUsesSafeForegroundAndBackgroundBounds()
    {
        RuntimeSettingsStore.ValidateForegroundExecTimeoutSeconds(1);
        RuntimeSettingsStore.ValidateForegroundExecTimeoutSeconds(86_400);
        RuntimeSettingsStore.ValidateBackgroundExecTimeoutSeconds(1);
        RuntimeSettingsStore.ValidateBackgroundExecTimeoutSeconds(604_800);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuntimeSettingsStore.ValidateForegroundExecTimeoutSeconds(86_401));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuntimeSettingsStore.ValidateBackgroundExecTimeoutSeconds(604_801));
    }

    [Fact]
    public void InteractiveSessionValidationUsesTheConfiguredPerRunBounds()
    {
        RuntimeSettingsStore.ValidateInteractiveSessionLimit(1);
        RuntimeSettingsStore.ValidateInteractiveSessionLimit(8);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuntimeSettingsStore.ValidateInteractiveSessionLimit(0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuntimeSettingsStore.ValidateInteractiveSessionLimit(9));
    }

    [Fact]
    public void SummaryTargetValidationUsesTheDurableCharacterBounds()
    {
        RuntimeSettingsStore.ValidateSummaryTargetCharacters(512);
        RuntimeSettingsStore.ValidateSummaryTargetCharacters(32_768);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuntimeSettingsStore.ValidateSummaryTargetCharacters(511));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RuntimeSettingsStore.ValidateSummaryTargetCharacters(32_769));
    }

    [Fact]
    public void GoalLedgerBudgetHasBoundedTokenDomainAndDefault()
    {
        Assert.Equal(16384, new RuntimeSettings(4096, 900, 3600, 3, 4096, 8192, 0).GoalLedgerMaxTokens);
        RuntimeSettingsStore.ValidateGoalLedgerMaxTokens(1);
        RuntimeSettingsStore.ValidateGoalLedgerMaxTokens(131072);
        Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSettingsStore.ValidateGoalLedgerMaxTokens(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSettingsStore.ValidateGoalLedgerMaxTokens(131073));
    }

    [Fact]
    public void BackgroundPromptReuseDefaultsOnAndCanBeDisabledPerWorkload()
    {
        var settings = new RuntimeSettings(4096, 900, 3600, 3, 4096, 8192, 0);
        foreach (var workload in Enum.GetValues<HarnessBackgroundPromptWorkload>())
            Assert.Equal(HarnessPromptCaching.PreferReuse, RuntimePromptCaching.For(settings, workload));

        settings = settings with
        {
            GoalLedgerPromptCaching = false,
            CompactionPromptCaching = false,
            MemoryPromptCaching = false,
            SkillLearningPromptCaching = false
        };
        foreach (var workload in Enum.GetValues<HarnessBackgroundPromptWorkload>())
            Assert.Equal(HarnessPromptCaching.NoReuse, RuntimePromptCaching.For(settings, workload));
    }

    [PostgreSqlFact]
    public async Task SettingsRoundTripPersistsAndRejectsStaleRevision()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        await EnsureSchema(connectionString);
        var configuration = PostgresTestSupport.Configuration(connectionString, "settings-test", "Settings Test");
        var store = new RuntimeSettingsStore(configuration, new RuntimeSettingsDefaults(4096));
        var original = await store.GetAsync();
        var value = original.ReservedCompletionTokens == 2048 ? 2049 : 2048;
        var updated = await store.UpdateAsync(value, 1200, 7200, 5, 2048, 4096, 12000, original.Revision);
        Assert.NotNull(updated);
        var persisted = await store.GetAsync();
        Assert.Equal(value, persisted.ReservedCompletionTokens);
        Assert.Equal(12000, persisted.GoalLedgerMaxTokens);
        Assert.Equal(1200, persisted.ForegroundExecTimeoutSeconds);
        Assert.Equal(7200, persisted.BackgroundExecTimeoutSeconds);
        Assert.Equal(5, persisted.InteractiveSessionLimit);
        Assert.Equal(2048, persisted.ArchiveSummaryTargetCharacters);
        Assert.Equal(4096, persisted.RecentSummaryTargetCharacters);
        Assert.Null(await store.UpdateAsync(value + 1, 1201, 7201, 4, 4096, 8192, 14000, original.Revision));
        Assert.NotNull(await store.UpdateAsync(
            original.ReservedCompletionTokens,
            original.ForegroundExecTimeoutSeconds,
            original.BackgroundExecTimeoutSeconds,
            original.InteractiveSessionLimit,
            original.ArchiveSummaryTargetCharacters,
            original.RecentSummaryTargetCharacters,
            original.GoalLedgerMaxTokens,
            updated!.Revision));
    }

    private static async Task EnsureSchema(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS runtime_settings (
                singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
                reserved_completion_tokens integer NOT NULL CHECK (reserved_completion_tokens BETWEEN 1 AND 131072),
                foreground_exec_timeout_seconds integer NOT NULL DEFAULT 900
                    CHECK (foreground_exec_timeout_seconds BETWEEN 1 AND 86400),
                background_exec_timeout_seconds integer NOT NULL DEFAULT 3600
                    CHECK (background_exec_timeout_seconds BETWEEN 1 AND 604800),
                interactive_session_limit integer NOT NULL DEFAULT 3
                    CHECK (interactive_session_limit BETWEEN 1 AND 8),
                archive_summary_target_characters integer NOT NULL DEFAULT 4096
                    CHECK (archive_summary_target_characters BETWEEN 512 AND 32768),
                recent_summary_target_characters integer NOT NULL DEFAULT 8192
                    CHECK (recent_summary_target_characters BETWEEN 512 AND 32768),
                revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
                updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
            );
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_mode text
                CHECK (goal_ledger_mode IN ('disabled', 'shadow', 'activeCanary', 'active'));
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_enable_thinking boolean NOT NULL DEFAULT FALSE;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS compaction_enable_thinking boolean NOT NULL DEFAULT FALSE;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_prompt_caching boolean NOT NULL DEFAULT TRUE;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS compaction_prompt_caching boolean NOT NULL DEFAULT TRUE;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS memory_prompt_caching boolean NOT NULL DEFAULT TRUE;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS skill_learning_prompt_caching boolean NOT NULL DEFAULT TRUE;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_max_tokens integer NOT NULL DEFAULT 16384 CHECK (goal_ledger_max_tokens BETWEEN 1 AND 131072);
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS foreground_exec_timeout_seconds integer NOT NULL DEFAULT 900;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS background_exec_timeout_seconds integer NOT NULL DEFAULT 3600;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS interactive_session_limit integer NOT NULL DEFAULT 3;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS archive_summary_target_characters integer NOT NULL DEFAULT 4096;
            ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS recent_summary_target_characters integer NOT NULL DEFAULT 8192;
            """, connection);
        await command.ExecuteNonQueryAsync();
    }
}
