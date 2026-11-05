using Npgsql;

/// <summary>
/// The owners channel workers visit. Every channel row references a connection (channel_accounts), and
/// today each connection row has one owner, so only active owners of a connection can have channel work;
/// other accounts cost a worker's pass nothing. This is the one place that derives worker owners from
/// the connection row. When connections become global (spec 10.2) it derives them from bindings instead,
/// and <see cref="ChannelAccountContext.OwnerUserId"/> stops supplying an inbound event's owner.
/// </summary>
internal static class ChannelOwners
{
    internal static async Task<IReadOnlyList<Guid>> ActiveAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT u.id FROM users u
            WHERE u.state='active'
              AND EXISTS (SELECT 1 FROM channel_accounts a WHERE a.owner_user_id=u.id)
            ORDER BY u.id;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var owners = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }
}

/// <summary>
/// Round-robin order over sorted owners. A claiming worker takes one item per claim and starts its next
/// claim after the owner it just served, so one owner's backlog delays another by at most one item. A
/// scanning worker marks the first owner it visited, so a different owner goes first on each pass.
/// </summary>
internal sealed class ChannelOwnerRotation
{
    private readonly Lock _gate = new();
    private Guid? _last;

    internal IReadOnlyList<Guid> Order(IReadOnlyList<Guid> sortedOwners)
    {
        Guid? last;
        lock (_gate) last = _last;
        if (last is not { } after) return sortedOwners;
        var start = 0;
        while (start < sortedOwners.Count && sortedOwners[start].CompareTo(after) <= 0) start++;
        if (start == 0 || start == sortedOwners.Count) return sortedOwners;
        return [.. sortedOwners.Skip(start), .. sortedOwners.Take(start)];
    }

    internal void Served(Guid owner)
    {
        lock (_gate) _last = owner;
    }

    /// <summary>The first item any active owner has, trying each owner at most once.</summary>
    internal async Task<T?> ClaimAsync<T>(string connectionString, Func<Guid, Task<T?>> claim, CancellationToken cancellationToken)
        where T : class
    {
        foreach (var owner in Order(await ChannelOwners.ActiveAsync(connectionString, cancellationToken)))
            if (await claim(owner) is { } item)
            {
                Served(owner);
                return item;
            }
        return null;
    }

    /// <summary>The active owners for one scanning pass, a different one first each time.</summary>
    internal async Task<IReadOnlyList<Guid>> ScanAsync(string connectionString, CancellationToken cancellationToken)
    {
        var owners = Order(await ChannelOwners.ActiveAsync(connectionString, cancellationToken));
        if (owners.Count > 0) Served(owners[0]);
        return owners;
    }
}
