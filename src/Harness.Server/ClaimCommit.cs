using Npgsql;

/// <summary>
/// Commits a claim: the transaction that marks a run or a background job running for the worker that then executes it. When
/// the connection breaks during the commit, PostgreSQL may still have committed it, and only the next server start ends a
/// running row without an executor. So the row itself then decides: the claim took effect and its caller executes it, or it
/// did not and the row is still queued. A database error that leaves a claim through here has claimed nothing.
/// </summary>
internal static class ClaimCommit
{
    /// <summary>How often a claimed row may be found still locked, a second apart.</summary>
    private const int MaxLockedReads = 30;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <param name="claimedSql">Whether the claim of row <c>@id</c> took effect, read <c>FOR NO KEY UPDATE NOWAIT</c>: the
    /// claim's own transaction may still be ending on the server, and holds the row's lock until its outcome is final.</param>
    internal static async Task CommitAsync(string connectionString, OwnerTransaction claim, string claimedSql, Guid id,
        CancellationToken cancellationToken)
    {
        try { await claim.CommitAsync(cancellationToken); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            if (!await TookEffectAsync(connectionString, claim, claimedSql, id, exception, cancellationToken)) throw;
        }
    }

    private static async Task<bool> TookEffectAsync(string connectionString, OwnerTransaction claim, string claimedSql, Guid id,
        Exception commitFailure, CancellationToken cancellationToken)
    {
        for (var locked = 0; ;)
        {
            try
            {
                await claim.DisposeAsync(); // Once: its connection must not keep the row locked.
                await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
                await using var command = new NpgsqlCommand(claimedSql, ownerDb.Connection, ownerDb.Transaction);
                command.Parameters.AddWithValue("id", id);
                return await command.ExecuteScalarAsync(cancellationToken) is true; // No row: deleted, so nothing is left to execute.
            }
            // The database is away for as long as it takes; a row that stays locked is held by a session PostgreSQL has not
            // noticed is gone, which can take hours. That ends the worker and the server, whose next start recovers.
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                if (++locked >= MaxLockedReads)
                    throw new InvalidOperationException($"Whether the claim of {id} was committed could not be read back.", commitFailure);
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException) { }
            await Task.Delay(RetryDelay, cancellationToken);
        }
    }
}
