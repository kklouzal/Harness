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

    // The settings row is instance-wide, so the round trip runs in a schema of its own, built and seeded by the one
    // migration path rather than a copy of the table that drifts from it.
    [PostgreSqlFact]
    public async Task SettingsRoundTripPersistsAndRejectsStaleRevision()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, "settings-test", "Settings Test");
        await TestDatabase.EnsureMigratedAsync(configuration);
        var store = new RuntimeSettingsStore(configuration);
        var original = await store.GetAsync();
        var value = original.ReservedCompletionTokens == 2048 ? 2049 : 2048;
        var updated = await store.UpdateAsync(value, 1200, 7200, 5, 2048, 4096, 12000, original.Revision,
            deviceCaptureRetentionDays: 30);
        Assert.NotNull(updated);
        var persisted = await store.GetAsync();
        Assert.Equal(value, persisted.ReservedCompletionTokens);
        Assert.Equal(12000, persisted.GoalLedgerMaxTokens);
        Assert.Equal(1200, persisted.ForegroundExecTimeoutSeconds);
        Assert.Equal(7200, persisted.BackgroundExecTimeoutSeconds);
        Assert.Equal(5, persisted.InteractiveSessionLimit);
        Assert.Equal(2048, persisted.ArchiveSummaryTargetCharacters);
        Assert.Equal(4096, persisted.RecentSummaryTargetCharacters);
        Assert.Equal(30, persisted.DeviceCaptureRetentionDays);
        Assert.Equal(original.Revision + 1, persisted.Revision);
        Assert.Null(await store.UpdateAsync(value + 1, 1201, 7201, 4, 4096, 8192, 14000, original.Revision));
        Assert.Equal(persisted, await store.GetAsync());
    }
}
