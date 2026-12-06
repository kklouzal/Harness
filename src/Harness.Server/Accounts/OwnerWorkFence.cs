/// <summary>
/// Cancels an owner's work that no run or job row reaches: background provider calls, compaction, media and diagnostics in
/// this process. Each such piece of work enters here with its own token and leaves when finished. A fence only cancels what
/// is live; starting anything new is refused by the current account state that every admission reads.
/// </summary>
internal sealed class OwnerWorkFence(IConfiguration configuration)
{
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, HashSet<OwnedCancellationSignal>> _live = [];
    private readonly Dictionary<Guid, TaskCompletionSource> _idle = [];

    internal Scope Enter(Guid owner, CancellationToken cancellationToken)
    {
        var source = new OwnedCancellationSignal(cancellationToken);
        lock (_gate)
        {
            if (!_live.TryGetValue(owner, out var sources)) _live[owner] = sources = [];
            sources.Add(source);
        }
        return new Scope(this, owner, source);
    }

    /// <summary>
    /// Enters, then reads the account's state, for work chosen from an earlier read of who is active. Entering first is what
    /// makes one read enough: a disablement committed before it is seen here, and one committed after it cancels only after
    /// its commit, so it finds this scope live. An account that cannot run work is refused as its fence would have cancelled
    /// it, before any provider or data work.
    /// </summary>
    internal async Task<Scope> EnterActiveAsync(Guid owner, CancellationToken cancellationToken)
    {
        var scope = Enter(owner, cancellationToken);
        try
        {
            bool active;
            try { active = await AccountDirectory.IsActiveAsync(_connectionString, owner, scope.Token); }
            catch (OperationCanceledException) when (scope.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // The fence cancelled it during the read: the same refusal, one moment later.
                throw new OwnerWorkRefusedException();
            }
            if (!active) throw new OwnerWorkRefusedException();
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    internal int Cancel(Guid owner)
    {
        OwnedCancellationSignal[] sources;
        lock (_gate)
        {
            if (!_live.TryGetValue(owner, out var live)) return 0;
            sources = [.. live];
        }
        // Outside the lock: a cancellation callback may run arbitrary continuations, one of which may leave its scope.
        var failedSignals = 0;
        foreach (var source in sources)
        {
            try { source.Cancel(); }
            catch (AggregateException) { failedSignals++; }
        }
        return failedSignals;
    }

    /// <summary>Completes once none of this owner's work is live: what settlement waits for after cancelling it.</summary>
    internal Task WhenIdle(Guid owner)
    {
        lock (_gate)
        {
            if (!_live.ContainsKey(owner)) return Task.CompletedTask;
            if (!_idle.TryGetValue(owner, out var idle)) _idle[owner] = idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return idle.Task;
        }
    }

    private void Leave(Guid owner, OwnedCancellationSignal source)
    {
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            if (_live.TryGetValue(owner, out var live) && live.Remove(source) && live.Count == 0)
            {
                _live.Remove(owner);
                _idle.Remove(owner, out idle);
            }
        }
        source.Dispose();
        idle?.TrySetResult();
    }

    internal sealed class Scope(OwnerWorkFence fence, Guid owner, OwnedCancellationSignal source) : IDisposable
    {
        private int _disposed;
        internal CancellationToken Token { get; } = source.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) fence.Leave(owner, source);
        }
    }
}

/// <summary>
/// <see cref="OwnerWorkFence.EnterActiveAsync"/> found the account unable to run work, before anything ran. A cancellation, so a
/// caller that does not care is unchanged, and a distinct one, so a caller that does can tell it from a timeout or shutdown.
/// </summary>
internal sealed class OwnerWorkRefusedException() : OperationCanceledException("This account can no longer run work.");
