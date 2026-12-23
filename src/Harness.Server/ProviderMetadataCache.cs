using System.Collections.Concurrent;

/// <summary>
/// The metadata an adapter read for prompt admission (the served context window), kept for a short time because every step of
/// every run asks for it. A changed provider setting or model is a different key, a failed call to the provider forgets the
/// entry, and a server that reports its window with each count corrects it at once (<see cref="Observed"/>).
/// </summary>
internal sealed class ProviderMetadataCache(TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private const int MaximumEntries = 256;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Key, (ProviderMetadata Metadata, long ReadAt)> _entries = new();

    internal async Task<ProviderMetadata> GetAsync(ProviderConfig provider,
        Func<ProviderConfig, CancellationToken, Task<ProviderMetadata>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Key.From(provider);
        if (_entries.TryGetValue(key, out var entry) && _clock.GetElapsedTime(entry.ReadAt) < Lifetime) return entry.Metadata;
        var metadata = await read(provider, cancellationToken);
        // The compatibility verdict is kept with the window it came with; a read without a window has nothing to keep.
        if (metadata.Capability.ContextMaximum > 0)
        {
            // One entry per configured model; old settings are the only surplus.
            if (_entries.Count >= MaximumEntries) _entries.Clear();
            _entries[key] = (metadata, _clock.GetTimestamp());
        }
        else _entries.TryRemove(key, out _);
        return metadata;
    }

    internal void Forget(ProviderConfig provider) => _entries.TryRemove(Key.From(provider), out _);

    /// <summary>A count's reply named the served window: metadata that says otherwise is out of date.</summary>
    internal void Observed(ProviderConfig provider, int contextMaximum)
    {
        if (_entries.TryGetValue(Key.From(provider), out var entry) && entry.Metadata.Capability.ContextMaximum != contextMaximum)
            Forget(provider);
    }

    private readonly record struct Key(Guid Id, string Type, string? BaseUrl, string Model, string ConfigurationJson)
    {
        internal static Key From(ProviderConfig provider) =>
            new(provider.Id, provider.Type, provider.BaseUrl?.AbsoluteUri, provider.Model, provider.ConfigurationJson);
    }
}
