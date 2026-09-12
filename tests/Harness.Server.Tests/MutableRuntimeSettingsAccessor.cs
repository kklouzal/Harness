namespace Harness.Server.Tests;

internal sealed class MutableRuntimeSettingsAccessor : IRuntimeSettingsAccessor
{
    private RuntimeSettings value = new(4096, 900, 3600, 3, 4096, 8192, 0);
    internal RuntimeSettings Value
    {
        get => Volatile.Read(ref value);
        set => Volatile.Write(ref this.value, value);
    }
    public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Value);
    }
}
