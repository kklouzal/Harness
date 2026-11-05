/// <summary>
/// Fair visiting order for a worker's scan of owners. Each pass starts after the owner last visited,
/// so neither a busy owner nor one whose work keeps failing can hold the others back. The list comes
/// from <see cref="AccountDirectory"/> ordered by id; an owner who has since left it restarts the order.
/// </summary>
internal sealed class OwnerVisitRotation
{
    private readonly Lock _gate = new();
    private Guid? _last;

    internal IReadOnlyList<Guid> Order(IReadOnlyList<Guid> owners)
    {
        lock (_gate)
        {
            var start = _last is { } last ? IndexOf(owners, last) + 1 : 0;
            if (start == 0 || start == owners.Count) return owners;
            return [.. owners.Skip(start), .. owners.Take(start)];
        }
    }

    internal void Visited(Guid owner)
    {
        lock (_gate) _last = owner;
    }

    /// <summary>
    /// The first claim any active owner yields, one owner's transaction at a time. The owner is
    /// recorded before its claim runs, so one who fails is passed over on the next pass.
    /// </summary>
    internal async Task<T?> ClaimFirstAsync<T>(
        string connectionString, Func<Guid, CancellationToken, Task<T?>> claim, CancellationToken cancellationToken)
        where T : class
    {
        foreach (var owner in Order(await AccountDirectory.ActiveOwnersAsync(connectionString, cancellationToken)))
        {
            Visited(owner);
            if (await claim(owner, cancellationToken) is { } claimed) return claimed;
        }
        return null;
    }

    /// <summary>
    /// Claims up to <paramref name="limit"/> items across active owners: an equal share each, then
    /// another round among owners who filled theirs, so an idle pass costs one claim per owner.
    /// </summary>
    internal async Task<IReadOnlyList<T>> ClaimUpToAsync<T>(
        string connectionString, int limit, Func<Guid, int, CancellationToken, Task<IReadOnlyList<T>>> claim,
        CancellationToken cancellationToken)
    {
        var owners = Order(await AccountDirectory.ActiveOwnersAsync(connectionString, cancellationToken));
        var claimed = new List<T>();
        var share = Math.Max(1, limit / Math.Max(1, owners.Count));
        while (owners.Count > 0 && claimed.Count < limit)
        {
            var filled = new List<Guid>();
            foreach (var owner in owners)
            {
                var take = Math.Min(share, limit - claimed.Count);
                if (take == 0) break;
                Visited(owner);
                var batch = await claim(owner, take, cancellationToken);
                claimed.AddRange(batch);
                if (batch.Count == take) filled.Add(owner);
            }
            owners = filled;
        }
        return claimed;
    }

    private static int IndexOf(IReadOnlyList<Guid> owners, Guid owner)
    {
        for (var index = 0; index < owners.Count; index++)
            if (owners[index] == owner) return index;
        return -1;
    }
}
