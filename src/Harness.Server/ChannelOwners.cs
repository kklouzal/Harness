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

    /// <summary>The first item any active owner has, trying each owner at most once.</summary>
    internal static async Task<T?> ClaimAsync<T>(this OwnerRotation rotation, string connectionString, Func<Guid, Task<T?>> claim, CancellationToken cancellationToken)
        where T : class
    {
        foreach (var owner in rotation.Order(await ActiveAsync(connectionString, cancellationToken)))
            if (await claim(owner) is { } item)
            {
                rotation.Served(owner);
                return item;
            }
        return null;
    }

    /// <summary>The active owners for one scanning pass, a different one first each time.</summary>
    internal static async Task<IReadOnlyList<Guid>> ScanAsync(this OwnerRotation rotation, string connectionString, CancellationToken cancellationToken)
    {
        var owners = rotation.Order(await ActiveAsync(connectionString, cancellationToken));
        if (owners.Length > 0) rotation.Served(owners[0]);
        return owners;
    }
}
