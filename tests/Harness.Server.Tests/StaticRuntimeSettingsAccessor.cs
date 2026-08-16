namespace Harness.Server.Tests;

internal sealed class StaticRuntimeSettingsAccessor(int reservedCompletionTokens) : IRuntimeSettingsAccessor
{
    public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new RuntimeSettings(reservedCompletionTokens, 0));
}
