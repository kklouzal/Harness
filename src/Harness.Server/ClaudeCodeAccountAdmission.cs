internal sealed class ClaudeCodeAccountAdmission
{
    internal const int ReaderCapacity = 64;
    private readonly SemaphoreSlim _turnstile = new(1, 1);
    private readonly SemaphoreSlim _readers = new(ReaderCapacity, ReaderCapacity);
    private int _quarantined;
    private long _generation;
    private int _scopeState;

    internal bool IsQuarantined => Volatile.Read(ref _quarantined) != 0;
    internal long Generation => Interlocked.Read(ref _generation);
    internal void Quarantine() => Volatile.Write(ref _quarantined, 1);

    internal long RequireAvailableGeneration()
    {
        ThrowIfQuarantined();
        if (Volatile.Read(ref _scopeState) != (int)AuthenticationScopeState.Ready)
            throw new ProviderUnavailableException("Claude native authentication scope is unresolved; complete reauthentication before resuming execution.");
        return Generation;
    }

    // These transitions occur under the exclusive managed-login lease. A native
    // login may publish credentials before its final exit result is observable.
    internal void BeginManagedLogin()
    {
        ThrowIfQuarantined();
        Volatile.Write(ref _scopeState, (int)AuthenticationScopeState.Pending);
    }

    internal void LeaveManagedLoginUnresolved() =>
        Volatile.Write(ref _scopeState, (int)AuthenticationScopeState.Unresolved);

    // Caller owns the exclusive login lease and has verified native exit/status.
    // Exhaustion poisons continuation identity rather than reusing an old epoch.
    internal void CompleteManagedLogin()
    {
        if (Volatile.Read(ref _scopeState) != (int)AuthenticationScopeState.Pending)
            throw new ProviderProtocolException("Claude managed authentication success has no owned pending scope.");
        if (Generation == long.MaxValue)
        {
            Quarantine();
            throw new ProviderUnavailableException("Claude native account generation is exhausted.");
        }
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _scopeState, (int)AuthenticationScopeState.Ready);
    }

    // Concurrent native inference/catalog processes retain their own permits
    // through actual child/IO settlement. An admitted writer holds the turnstile
    // while waiting for existing readers, excluding every subsequent reader.
    internal async Task<IDisposable> AcquireSharedAsync(CancellationToken cancellationToken)
    {
        ThrowIfQuarantined();
        await _turnstile.WaitAsync(cancellationToken);
        var acquired = false;
        try
        {
            ThrowIfQuarantined();
            await _readers.WaitAsync(cancellationToken);
            acquired = true;
            ThrowIfQuarantined();
            return new Lease(this, 1, false);
        }
        catch
        {
            if (acquired) _readers.Release();
            throw;
        }
        finally { _turnstile.Release(); }
    }

    internal async Task<IDisposable> AcquireExclusiveAsync(CancellationToken cancellationToken)
    {
        ThrowIfQuarantined();
        await _turnstile.WaitAsync(cancellationToken);
        var acquired = 0;
        try
        {
            for (; acquired < ReaderCapacity; acquired++)
            {
                ThrowIfQuarantined();
                await _readers.WaitAsync(cancellationToken);
            }
            ThrowIfQuarantined();
            return new Lease(this, acquired, true);
        }
        catch
        {
            if (acquired != 0) _readers.Release(acquired);
            _turnstile.Release();
            throw;
        }
    }

    private void ThrowIfQuarantined()
    {
        if (IsQuarantined)
            throw new ProviderUnavailableException("Claude native account cleanup is unsettled; replacement operations are blocked.");
    }

    private sealed class Lease(ClaudeCodeAccountAdmission admission, int count, bool writer) : IDisposable
    {
        private int _count = count;
        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _count, 0);
            if (owned == 0) return;
            admission._readers.Release(owned);
            if (writer) admission._turnstile.Release();
        }
    }

    private enum AuthenticationScopeState { Ready, Pending, Unresolved }
}
