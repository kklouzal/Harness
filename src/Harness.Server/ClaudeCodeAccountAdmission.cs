internal sealed class ClaudeCodeAccountAdmission(ClaudeCodeAuthenticationJournal? journal = null)
{
    internal const int ReaderCapacity = 64;
    private readonly SemaphoreSlim _turnstile = new(1, 1);
    private readonly SemaphoreSlim _readers = new(ReaderCapacity, ReaderCapacity);
    private int _quarantined;
    private long _generation;
    private int _scopeState;
    private readonly object _journalGate = new();

    internal bool IsQuarantined => Volatile.Read(ref _quarantined) != 0;
    internal long Generation => Interlocked.Read(ref _generation);
    internal void Quarantine() => Volatile.Write(ref _quarantined, 1);

    // The journal is the one record across Pod replacement and across the Pods sharing this home (spec 9.2.3, 13.1): a sign-in runs in
    // its own Pod, so it is read on every admission, never remembered. That is how a running worker learns a new generation: one small
    // read beside a CLI launch, with no message to lose. A process that cannot read it knows nothing about what a prior writer did, so
    // that blocks use like an unresolved outcome does, and recovery needs an operator. While this process owns a login, its own state stands.
    private void Load()
    {
        if (journal is null) return;
        lock (_journalGate)
        {
            if (Volatile.Read(ref _scopeState) == (int)AuthenticationScopeState.Pending) return;
            var state = journal.Load();
            Interlocked.Exchange(ref _generation, state.Generation);
            // A process that ended mid-login left its outcome unknown: pending and unresolved are the same fact here.
            Volatile.Write(ref _scopeState, (int)(state.Ready ? AuthenticationScopeState.Ready : AuthenticationScopeState.Unresolved));
        }
    }

    /// <summary>The generation, or null while the outcome of a sign-in is unresolved. Launches nothing.</summary>
    internal long? KnownGeneration
    {
        get
        {
            try
            {
                Load();
                return !IsQuarantined && Volatile.Read(ref _scopeState) == (int)AuthenticationScopeState.Ready ? Generation : null;
            }
            catch (ProviderUnavailableException) { return null; }
        }
    }

    internal long RequireAvailableGeneration()
    {
        ThrowIfQuarantined();
        Load();
        if (Volatile.Read(ref _scopeState) != (int)AuthenticationScopeState.Ready)
            throw new ProviderUnavailableException("Claude native authentication scope is unresolved; complete reauthentication before resuming execution.");
        return Generation;
    }

    // Under the exclusive lease, in a worker that will not run the login itself. An account already unresolved stays so, with nothing to undo.
    internal long? FenceExternalSignIn()
    {
        ThrowIfQuarantined();
        Load();
        if (Volatile.Read(ref _scopeState) != (int)AuthenticationScopeState.Ready) return null;
        var generation = Generation;
        journal?.Publish(generation, ready: false);
        Volatile.Write(ref _scopeState, (int)AuthenticationScopeState.Unresolved);
        return generation;
    }

    // Only for a sign-in that never launched, and only over the exact mark that fence wrote.
    internal void ReleaseExternalSignInFence(long generation)
    {
        ThrowIfQuarantined();
        Load();
        if (Volatile.Read(ref _scopeState) != (int)AuthenticationScopeState.Unresolved || Generation != generation) return;
        journal?.Publish(generation, ready: true);
        Volatile.Write(ref _scopeState, (int)AuthenticationScopeState.Ready);
    }

    // These transitions occur under the exclusive managed-login lease. A native
    // login may publish credentials before its final exit result is observable,
    // so the durable marker precedes the launch, and a failure to write it refuses the login.
    internal void BeginManagedLogin()
    {
        ThrowIfQuarantined();
        Load();
        journal?.Publish(Generation, ready: false);
        Volatile.Write(ref _scopeState, (int)AuthenticationScopeState.Pending);
    }

    // The durable record already says not ready, which is what this adds. Failing to rewrite it changes nothing.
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
        journal?.Publish(Generation + 1, ready: true);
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
