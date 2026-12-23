internal sealed class LlamaCppRequestSlotResolver(
    OpenAiCompatibleContextService contextService,
    TimeProvider? timeProvider = null)
{
    internal const int MaximumEntries = 256;
    internal static readonly TimeSpan TopologyLifetime = TimeSpan.FromMinutes(5);

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<TopologyIdentity, CacheEntry> entries = [];
    private readonly LinkedList<TopologyIdentity> order = [];

    internal async Task<int?> ResolveSlotAsync(
        ProviderConfig provider,
        HarnessProviderRequestLane lane,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!Enum.IsDefined(lane))
            throw new ArgumentOutOfRangeException(nameof(lane));

        // Exactly two slots keep background work off the conversation's cached prefix. Pinned to two of more, runs would leave
        // the others idle: there llama.cpp chooses among its free slots, by longest shared prefix.
        if (await GetTotalSlotsAsync(provider, cancellationToken) != 2) return null;
        return lane switch
        {
            HarnessProviderRequestLane.ForegroundConversation => 0,
            HarnessProviderRequestLane.BackgroundMaintenance => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(lane))
        };
    }

    internal async Task<int> GetTotalSlotsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var identity = TopologyIdentity.From(provider);
        CacheEntry entry;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            // A discovery that failed after its only waiter cancelled was never
            // evicted by that waiter; it is not a cached answer for the next one.
            if (entries.TryGetValue(identity, out var existing)
                && now < existing.ExpiresAt
                && !(existing.Value.IsValueCreated
                     && existing.Value.Value is { IsCompleted: true, IsCompletedSuccessfully: false }))
            {
                order.Remove(existing.OrderNode);
                order.AddLast(existing.OrderNode);
                entry = existing;
            }
            else
            {
                if (existing is not null)
                {
                    entries.Remove(identity);
                    order.Remove(existing.OrderNode);
                }

                var node = order.AddLast(identity);
                entry = new(
                    new Lazy<Task<int>>(
                        () => contextService.GetLlamaTotalSlotsAsync(provider, CancellationToken.None),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                    now + TopologyLifetime,
                    node);
                entries.Add(identity, entry);
                while (entries.Count > MaximumEntries)
                {
                    var oldest = order.First!;
                    order.RemoveFirst();
                    entries.Remove(oldest.Value);
                }
            }
        }

        try
        {
            return await entry.Value.Value.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Discovery is shared. A cancelled waiter must not discard a bounded
            // request that another foreground/background caller can reuse.
            throw;
        }
        catch
        {
            lock (gate)
            {
                if (entries.TryGetValue(identity, out var current)
                    && ReferenceEquals(current, entry))
                {
                    entries.Remove(identity);
                    order.Remove(entry.OrderNode);
                }
            }
            throw;
        }
    }

    private sealed record CacheEntry(
        Lazy<Task<int>> Value,
        DateTimeOffset ExpiresAt,
        LinkedListNode<TopologyIdentity> OrderNode);

    private readonly record struct TopologyIdentity(Guid ProviderId, string BaseUrl)
    {
        internal static TopologyIdentity From(ProviderConfig provider) =>
            new(provider.Id, provider.RequireBaseUrl().AbsoluteUri);
    }
}
