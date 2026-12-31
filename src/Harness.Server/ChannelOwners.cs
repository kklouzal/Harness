using Npgsql;

/// <summary>
/// The owners channel workers visit, derived from bindings through the routing projection and from the receipts
/// of work already admitted (spec 10.2), so an owner whose last binding just closed still settles it. Only active
/// Administrators can have channel work started; other accounts cost a worker's pass nothing.
/// </summary>
internal static class ChannelOwners
{
    // The receipts question is the first owner at or after this one in the index, not an EXISTS: nearly every receipt belongs
    // to one owner, so PostgreSQL expects an EXISTS to match at once and reads the whole table for an owner who has none.
    private const string HasChannelStateSql = """
        (EXISTS (SELECT 1 FROM channel_routes route WHERE route.owner_user_id=u.id)
         OR (SELECT receipt.owner_user_id FROM channel_event_receipts receipt
             WHERE receipt.owner_user_id>=u.id ORDER BY receipt.owner_user_id LIMIT 1)=u.id)
        """;

    internal const string AllWithChannelStateSql = $"SELECT u.id FROM users u WHERE {HasChannelStateSql} ORDER BY u.id;";

    internal static Task<IReadOnlyList<Guid>> ActiveAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, $"""
            SELECT u.id FROM users u
            WHERE u.state='active' AND u.role='Administrator' AND {HasChannelStateSql}
            ORDER BY u.id;
            """, null, cancellationToken);

    /// <summary>Owners who cannot start channel work but may hold some to settle (spec 8.3): no work starts for them.</summary>
    internal static Task<IReadOnlyList<Guid>> IneligibleAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, $"""
            SELECT u.id FROM users u
            WHERE NOT (u.state='active' AND u.role='Administrator') AND {HasChannelStateSql}
            ORDER BY u.id;
            """, null, cancellationToken);

    /// <summary>Every owner with channel state, in any account state, for settlement only.</summary>
    internal static Task<IReadOnlyList<Guid>> AllWithChannelStateAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, AllWithChannelStateSql, null, cancellationToken);

    /// <summary>Owners with a route on one connection, in any state: what a connection-level fact must reach.</summary>
    internal static Task<IReadOnlyList<Guid>> OfConnectionAsync(string connectionString, Guid account, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, """
            SELECT DISTINCT owner_user_id FROM channel_routes WHERE account_id=@account ORDER BY owner_user_id;
            """, account, cancellationToken);

    /// <summary>Read live each time: only an active Administrator holds channel authority (spec 10.1).</summary>
    internal static async Task<bool> IsEligibleAsync(string connectionString, Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT state='active' AND role='Administrator' FROM users WHERE id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<IReadOnlyList<Guid>> ReadAsync(string connectionString, string sql, Guid? account, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        if (account is { } id) command.Parameters.AddWithValue("account", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var owners = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }

    /// <summary>The first item any active owner has, trying each owner at most once.</summary>
    internal static async Task<T?> ClaimAsync<T>(this OwnerRotation rotation, string connectionString, Func<Guid, Task<T?>> claim, CancellationToken cancellationToken)
        where T : class =>
        await rotation.ClaimAsync(await ActiveAsync(connectionString, cancellationToken), claim);

    /// <summary>The same over owners the caller already read for this pass.</summary>
    internal static async Task<T?> ClaimAsync<T>(this OwnerRotation rotation, IReadOnlyList<Guid> owners, Func<Guid, Task<T?>> claim)
        where T : class
    {
        foreach (var owner in rotation.Order(owners))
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
