using System.Data;
using Npgsql;

/// <summary>
/// One PostgreSQL transaction carrying a transaction-local owner, the only way application code
/// reaches private tables (docs/architecture.md#private-data). Row-level security reads the owner
/// through <c>harness.owner_user_id</c>, so a statement outside such a transaction sees no private
/// row. Commands may be given <see cref="Transaction"/> or not: Npgsql runs every command on the
/// connection inside it. The setting ends with the transaction, so it cannot leak through the pool.
/// A caller may end the scope early, before slow work, but only once the scopes of its readers have ended: Npgsql gives a
/// connection's reader object to the next request that takes the connection, so an `await using` that disposes it again
/// later reads that request's replies.
/// </summary>
internal sealed class OwnerTransaction : IAsyncDisposable
{
    private readonly bool _commitOnDispose;
    private bool _finished;
    private bool _disposed;

    internal OwnerTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId, bool commitOnDispose)
    {
        Connection = connection;
        Transaction = transaction;
        OwnerUserId = ownerUserId;
        _commitOnDispose = commitOnDispose;
    }

    internal NpgsqlConnection Connection { get; }
    internal NpgsqlTransaction Transaction { get; }
    internal Guid OwnerUserId { get; }

    /// <summary>
    /// The statements that follow run in the instance context, which writes shared configuration rows and sees no
    /// private row, until <see cref="UseOwnerContextAsync"/>. Row-level security lets only this context write a shared
    /// row (spec 8.2), so an Administrator's change to shared configuration that must be atomic with the owner's own
    /// rows switches here; the caller has already authorized it.
    /// </summary>
    internal Task UseInstanceContextAsync(CancellationToken cancellationToken) => ApplyAsync("", cancellationToken);

    /// <summary>Returns the transaction to its owner's context.</summary>
    internal Task UseOwnerContextAsync(CancellationToken cancellationToken) => ApplyAsync(OwnerUserId.ToString("D"), cancellationToken);

    /// <summary>The owner's context, and with <paramref name="genericPlans"/> generic plans, in the same round trip.</summary>
    internal Task StartAsync(bool genericPlans, CancellationToken cancellationToken) =>
        ApplyAsync(OwnerUserId.ToString("D"), cancellationToken, genericPlans);

    private async Task ApplyAsync(string owner, CancellationToken cancellationToken, bool genericPlans = false)
    {
        await using var command = new NpgsqlCommand(genericPlans
            ? "SELECT set_config('harness.owner_user_id', @owner, TRUE), set_config('plan_cache_mode', 'force_generic_plan', TRUE)"
            : "SELECT set_config('harness.owner_user_id', @owner, TRUE)", Connection, Transaction);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task CommitAsync(CancellationToken cancellationToken)
    {
        await Transaction.CommitAsync(cancellationToken);
        _finished = true;
    }

    public async ValueTask DisposeAsync()
    {
        // Once only. A caller may end the scope early, before slow work, and still hold it in an `await using`. By the second
        // call the connection is back in the pool, and Npgsql reuses the transaction object for whichever request takes it
        // next: disposing it again would end that request's transaction.
        if (_disposed) return;
        _disposed = true;
        // The caller ended the transaction and closed the connection itself (before slow work). Both are finished, and the
        // transaction object may already serve another request on the pooled connection: committing or disposing it would end
        // that request's transaction.
        if (Connection.State == ConnectionState.Closed)
        {
            await Connection.DisposeAsync();
            return;
        }
        try
        {
            // An aborted transaction's COMMIT is a rollback. A scope opened for statements that would
            // otherwise have committed one by one keeps their effects when a later step throws.
            if (!_finished && _commitOnDispose)
                await Transaction.CommitAsync(CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            // A broken connection reports Closed and returned above, so this is only a connection that broke between that
            // check and this commit. Nothing else uses it meanwhile, so only another thread can break it: Npgsql's keepalive
            // timer, when the connection string sets Keepalive (the shipped ones do not). The break ended the transaction,
            // and a failure already propagating stays the one callers see, filtered on NpgsqlException.
        }
        finally
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}

internal static class OwnerDb
{
    // Test suites log in as the schema owner to seed fixtures, so application code assumes the restricted
    // role the way production logs in as it. Unset in production, where the login role is already restricted.
    internal static string? TestAssumedRole { get; set; }

    internal static string Resolve(string connectionString) =>
        TestAssumedRole is null || connectionString.Contains("Options=", StringComparison.OrdinalIgnoreCase)
            ? connectionString
            : $"{connectionString};Options=-c role={TestAssumedRole}";

    /// <summary>
    /// A transaction for <paramref name="ownerUserId"/> that rolls back unless committed. Use this for
    /// any operation with its own atomicity.
    /// </summary>
    internal static Task<OwnerTransaction> BeginAsync(
        string connectionString, Guid ownerUserId, CancellationToken cancellationToken,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) =>
        OpenAsync(connectionString, ownerUserId, commitOnDispose: false, isolationLevel, cancellationToken);

    /// <summary>
    /// A scope for reads and for independent statements. It commits when disposed, because each
    /// statement it replaces committed by itself; it needs no <see cref="OwnerTransaction.CommitAsync"/>.
    /// </summary>
    internal static Task<OwnerTransaction> ScopeAsync(
        string connectionString, Guid ownerUserId, CancellationToken cancellationToken,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) =>
        OpenAsync(connectionString, ownerUserId, commitOnDispose: true, isolationLevel, cancellationToken);

    /// <summary>
    /// A <see cref="ScopeAsync"/> for one statement that a worker's idle pass reads for each owner and whose planning costs
    /// several times its execution. The caller prepares it, and this scope runs it on its generic plan, so a pooled
    /// connection plans it once for every owner: PostgreSQL's own choice (plan_cache_mode auto) keeps planning it again
    /// for an owner with few rows. The setting covers every statement in the scope,
    /// so it holds that one statement only.
    /// </summary>
    internal static Task<OwnerTransaction> GenericPlanScopeAsync(string connectionString, Guid ownerUserId, CancellationToken cancellationToken) =>
        OpenAsync(connectionString, ownerUserId, commitOnDispose: true, IsolationLevel.ReadCommitted, cancellationToken, genericPlans: true);

    private static async Task<OwnerTransaction> OpenAsync(
        string connectionString, Guid ownerUserId, bool commitOnDispose, IsolationLevel isolationLevel, CancellationToken cancellationToken,
        bool genericPlans = false)
    {
        if (ownerUserId == Guid.Empty)
            throw new InvalidOperationException("A private database operation requires an owner.");
        var connection = new NpgsqlConnection(Resolve(connectionString));
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        return await BeginOnAsync(connection, ownerUserId, commitOnDispose, isolationLevel, cancellationToken, genericPlans);
    }

    /// <summary>
    /// An owner transaction on a connection already opened through <see cref="SystemDb"/>, for a hot path whose
    /// non-content lookup decides the owner: one pooled connection instead of two. The transaction takes the
    /// connection and disposes it. Rolls back unless committed.
    /// </summary>
    internal static Task<OwnerTransaction> BeginOnAsync(NpgsqlConnection connection, Guid ownerUserId, CancellationToken cancellationToken) =>
        ownerUserId == Guid.Empty
            ? throw new InvalidOperationException("A private database operation requires an owner.")
            : BeginOnAsync(connection, ownerUserId, commitOnDispose: false, IsolationLevel.ReadCommitted, cancellationToken);

    private static async Task<OwnerTransaction> BeginOnAsync(
        NpgsqlConnection connection, Guid ownerUserId, bool commitOnDispose, IsolationLevel isolationLevel, CancellationToken cancellationToken,
        bool genericPlans = false)
    {
        try
        {
            var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
            var scope = new OwnerTransaction(connection, transaction, ownerUserId, commitOnDispose);
            await scope.StartAsync(genericPlans, cancellationToken);
            return scope;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

/// <summary>
/// The deliberate non-content path: account lookup before login, session validation, instance
/// configuration and routing metadata (spec 8.2). It sets no owner, so row-level security still
/// denies every private table on this connection.
/// </summary>
internal static class SystemDb
{
    internal static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(OwnerDb.Resolve(connectionString));
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

internal static class HarnessInstance
{
    /// <summary>The one instance UUID. No account selects or owns it.</summary>
    internal static async Task<Guid> ReadIdAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        return await ReadIdAsync(connection, cancellationToken);
    }

    /// <summary>The same, on a <see cref="SystemDb"/> connection the caller goes on using.</summary>
    internal static async Task<Guid> ReadIdAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT instance_id FROM harness_instance", connection);
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("The Harness instance record is missing."));
    }
}

/// <summary>
/// Account enumeration for system work: schedulers visit each owner, then claim due work in that owner's
/// transaction, so no query reads across owners. The directory holds identity and state, no content.
/// </summary>
internal static class AccountDirectory
{
    /// <summary>Owners whose work may start: only active accounts.</summary>
    internal static Task<IReadOnlyList<Guid>> ActiveOwnersAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM users WHERE state = 'active' ORDER BY id", cancellationToken);

    /// <summary>
    /// Active owners with queued runs, queued background jobs or undelivered wakes: one statement through a narrow
    /// definer function (SystemProjections), so an idle claim poll does not open a transaction per account. The list is
    /// a snapshot like <see cref="ActiveOwnersAsync"/>; each claim still holds its owner's account row, and work made
    /// after it is found by the producer's signal or the next pass.
    /// </summary>
    internal static Task<IReadOnlyList<Guid>> OwnersWithQueuedRunsAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_queued_runs() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithQueuedExecJobsAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_queued_exec_jobs() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithPendingWakesAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_pending_wakes() AS id ORDER BY id", cancellationToken);

    /// <summary>
    /// The same for the memory-index and subagent workers: active owners with index jobs that are not quarantined, and
    /// owners in any state with an unreported subagent or a job notice in a subagent's conversation. Each is a superset of the owners whose pass finds work.
    /// </summary>
    internal static Task<IReadOnlyList<Guid>> OwnersWithMemoryIndexJobsAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_memory_index_jobs() AS id ORDER BY id", cancellationToken);

    /// <summary>Active owners with queued Wiki passage work, and active owners with an agent that has active memory on.</summary>
    internal static Task<IReadOnlyList<Guid>> OwnersWithWikiPassageJobsAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_wiki_passage_jobs() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithActiveMemoryAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_active_memory() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithSubagentWorkAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_subagent_work() AS id ORDER BY id", cancellationToken);

    /// <summary>
    /// The same for slower workers: active owners with a project on remote storage, with upstream work that is due, and with
    /// an ended scheduled run whose delivery is undecided.
    /// </summary>
    internal static Task<IReadOnlyList<Guid>> OwnersWithRemoteProjectsAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_remote_projects() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithDueUpstreamWorkAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_due_upstream_work() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithUndecidedCronRunsAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_undecided_cron_runs() AS id ORDER BY id", cancellationToken);

    /// <summary>Owners in any state with a scheduled job, or only the active ones, whose jobs may start.</summary>
    internal static Task<IReadOnlyList<Guid>> OwnersWithCronJobsAsync(string connectionString, bool active, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, active
            ? "SELECT u.id FROM harness_owners_with_cron_jobs() AS job(id) JOIN users u ON u.id=job.id WHERE u.state='active' ORDER BY u.id"
            : "SELECT id FROM harness_owners_with_cron_jobs() AS id ORDER BY id", cancellationToken);

    internal static Task<IReadOnlyList<Guid>> OwnersWithEnabledEsphomeVoiceAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM harness_owners_with_enabled_esphome_voice() AS id ORDER BY id", cancellationToken);

    /// <summary>Every owner in any state, for settlement, retention and deletion maintenance only.</summary>
    internal static Task<IReadOnlyList<Guid>> AllOwnersAsync(string connectionString, CancellationToken cancellationToken) =>
        ReadAsync(connectionString, "SELECT id FROM users ORDER BY id", cancellationToken);

    internal static async Task<bool> IsActiveAsync(string connectionString, Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT state = 'active' FROM users WHERE id = @owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Whether the account is active, holding its row FOR KEY SHARE until the caller's transaction ends, as run and job claims do
    /// (ledger ML2). Work chosen from <see cref="ActiveOwnersAsync"/> creates nothing on that snapshot alone: a disablement either
    /// waits for this transaction and then finds what it made, or committed first and this answers false.
    /// </summary>
    internal static async Task<bool> HoldActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id = @owner AND state = 'active' FOR KEY SHARE", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal static async Task<IReadOnlyList<string>> NetworkAllowlistAsync(string connectionString, Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT ARRAY(SELECT host(c) || '/' || masklen(c) FROM unnest(network_allowlist) AS c) FROM users WHERE id = @owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) as string[] ?? [];
    }

    internal static async Task<IReadOnlyList<Guid>> ReadAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var owners = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }
}

/// <summary>
/// One pass of a worker that polls each active owner once: the owners with possibly due work, whom it then
/// visits, and how long to wait when it finds nothing to do. An idle pass costs one statement per owner.
/// </summary>
internal sealed record OwnerSchedule(IReadOnlyList<Guid> DueOwners, TimeSpan Delay)
{
    internal static TimeSpan DelayUntil(DateTime? next, DateTime utcNow, TimeSpan maximumDelay)
    {
        if (next is null) return maximumDelay;
        var delay = next.Value - utcNow;
        if (delay <= TimeSpan.Zero) return TimeSpan.Zero;
        return delay < maximumDelay ? delay : maximumDelay;
    }
}

/// <summary>
/// Where a worker's owner scan resumes: just past the owner it last served, wrapping, so one owner's
/// backlog cannot starve another. It is in-memory: a restart begins the rotation again, and the durable
/// rows stay the queue.
/// </summary>
internal sealed class OwnerRotation
{
    private readonly object _gate = new();
    private Guid? _lastServed;

    /// <summary>The owners, ordered as <see cref="AccountDirectory"/> returns them, in visiting order.</summary>
    internal Guid[] Order(IReadOnlyList<Guid> owners)
    {
        Guid? last;
        lock (_gate) last = _lastServed;
        var start = 0;
        if (last is { } served)
            while (start < owners.Count && owners[start].CompareTo(served) <= 0) start++;
        var ordered = new Guid[owners.Count];
        for (var offset = 0; offset < ordered.Length; offset++)
            ordered[offset] = owners[(start + offset) % ordered.Length];
        return ordered;
    }

    internal void Served(Guid owner)
    {
        lock (_gate) _lastServed = owner;
    }

    /// <summary>
    /// The first claim any active owner yields, one owner's transaction at a time. The owner is recorded
    /// before its claim runs, so one whose claim fails is passed over on the next pass.
    /// </summary>
    internal async Task<T?> ClaimFirstAsync<T>(
        string connectionString, Func<Guid, CancellationToken, Task<T?>> claim, CancellationToken cancellationToken)
        where T : class
    {
        foreach (var owner in Order(await AccountDirectory.ActiveOwnersAsync(connectionString, cancellationToken)))
        {
            Served(owner);
            if (await claim(owner, cancellationToken) is { } claimed) return claimed;
        }
        return null;
    }

    /// <summary>
    /// Claims up to <paramref name="limit"/> items across <paramref name="candidates"/>, the active owners who may have some:
    /// an equal share each, then another round among owners who filled theirs, so a pass costs one claim per owner.
    /// </summary>
    internal async Task<IReadOnlyList<T>> ClaimUpToAsync<T>(
        IReadOnlyList<Guid> candidates, int limit, Func<Guid, int, CancellationToken, Task<IReadOnlyList<T>>> claim,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> owners = Order(candidates);
        var claimed = new List<T>();
        var share = Math.Max(1, limit / Math.Max(1, owners.Count));
        while (owners.Count > 0 && claimed.Count < limit)
        {
            var filled = new List<Guid>();
            foreach (var owner in owners)
            {
                var take = Math.Min(share, limit - claimed.Count);
                if (take == 0) break;
                Served(owner);
                var batch = await claim(owner, take, cancellationToken);
                claimed.AddRange(batch);
                if (batch.Count == take) filled.Add(owner);
            }
            owners = filled;
        }
        return claimed;
    }
}
