namespace Harness.Server.Tests;

internal sealed class StaticRuntimeSettingsAccessor(
    int reservedCompletionTokens,
    int foregroundExecTimeoutSeconds = RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds,
    int backgroundExecTimeoutSeconds = RuntimeSettingsDefaults.DefaultBackgroundExecTimeoutSeconds,
    int interactiveSessionLimit = RuntimeSettingsDefaults.DefaultInteractiveSessionLimit,
    int archiveSummaryTargetCharacters = RuntimeSettingsDefaults.DefaultArchiveSummaryTargetCharacters,
    int recentSummaryTargetCharacters = RuntimeSettingsDefaults.DefaultRecentSummaryTargetCharacters)
    : IRuntimeSettingsAccessor
{
    public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new RuntimeSettings(
            reservedCompletionTokens,
            foregroundExecTimeoutSeconds,
            backgroundExecTimeoutSeconds,
            interactiveSessionLimit,
            archiveSummaryTargetCharacters,
            recentSummaryTargetCharacters,
            0));
}
