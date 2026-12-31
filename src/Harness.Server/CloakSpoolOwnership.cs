// One process-wide owner, supplied through DI. Cancellation requests never prove
// consumer completion; failed unlink retains the exact path and closes admission.
internal sealed class CloakSpoolOwnership(CloakAdapterSettings settings)
{
    internal const int MaximumOwners = 64;
    internal const int MaximumRejectedCleanupAccounts = 16; // At most one failed native WAV cleanup per admitted bridge account.
    private readonly object _gate = new();
    private readonly Dictionary<string, Lease> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _closedAccounts = [];
    private readonly Dictionary<Guid, string> _rejectedCleanup = [];
    internal int OwnerCount { get { lock (_gate) return _owners.Count; } }
    internal bool IsAccountClosed(Guid account) { lock (_gate) return _closedAccounts.Contains(account); }
    internal bool HasClosedAccounts { get { lock (_gate) return _closedAccounts.Count > 0; } }
    internal int RejectedCleanupCount { get { lock (_gate) return _rejectedCleanup.Count; } }

    internal Lease Reserve(Guid account, string path, string extension, string format)
    {
        path = Validate(AccountDirectory(account), path, extension, format);
        lock (_gate)
        {
            if (_closedAccounts.Contains(account) || _owners.Count >= MaximumOwners)
                throw new ChannelAuthenticationUnavailableException("Cloak server spool admission is closed or exhausted; no new consumer was admitted.");
            if (_owners.ContainsKey(path))
                throw new ChannelProtocolException("Cloak spool already has an owned consumer; duplicate admission was rejected.");
            var lease = new Lease(this, account, path);
            _owners.Add(path, lease);
            return lease;
        }
    }

    internal void CloseAccount(Guid account)
    {
        Lease[] owners;
        lock (_gate)
        {
            // Closed identities without owners are bounded by the host's 16 auth
            // suspensions; ordinary stop reopens only after confirmed settlement.
            _closedAccounts.Add(account);
            owners = _owners.Values.Where(item => item.Account == account).ToArray();
        }
        var failures = new List<Exception>();
        foreach (var owner in owners)
            try { owner.Cancellation.Cancel(); }
            catch (Exception exception) { failures.Add(exception); }
        if (failures.Count > 0)
            throw new AggregateException("Cloak spool admission closed, but consumer cancellation callbacks failed.", failures);
    }

    internal async Task JoinAccountAsync(Guid account, CancellationToken cancellationToken)
    {
        Lease[] owners;
        lock (_gate)
        {
            if (!_closedAccounts.Contains(account))
                throw new InvalidOperationException("Cloak spool admission must close before joining its consumers.");
            owners = _owners.Values.Where(item => item.Account == account).ToArray();
        }
        await Task.WhenAll(owners.Select(item => item.ConsumerCompletion.Task))
            .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        var failures = new List<Exception>();
        foreach (var owner in owners)
            try { Finish(owner); }
            catch (Exception exception) { failures.Add(exception); }
        if (failures.Count > 0)
            throw new AggregateException("Cloak server consumers settled, but owned spool cleanup remains held.", failures);
        // Host calls this only after its native writer/process has physically
        // joined. A rejected WAV can remain held even when all 64 server slots
        // are occupied, without pretending it had an admitted consumer.
        RetryRejectedCleanup(account);
        if (Directory.Exists(AccountDirectory(account))) SweepOrphans(account);
    }

    internal void ReopenAccount(Guid account)
    {
        lock (_gate)
        {
            if (_owners.Values.Any(item => item.Account == account) || _rejectedCleanup.ContainsKey(account))
                throw new ChannelAuthenticationUnavailableException("Cloak server spool cleanup remains held; account admission cannot reopen.");
            _closedAccounts.Remove(account);
        }
    }

    internal void DeleteUnowned(Guid account, string path, string extension, string format)
    {
        path = Validate(AccountDirectory(account), path, extension, format);
        lock (_gate)
        {
            if (_owners.ContainsKey(path))
                throw new ChannelProtocolException("Cloak cannot unlink a spool retained by another live consumer.");
            if (_rejectedCleanup.TryGetValue(account, out var held) && held != path
                || !_rejectedCleanup.ContainsKey(account) && _rejectedCleanup.Count >= MaximumRejectedCleanupAccounts)
                throw new ChannelAuthenticationUnavailableException("Cloak rejected-spool cleanup admission is held or exhausted; its native owner must settle before another target is admitted.");
            _rejectedCleanup[account] = path; // Reserve uncertainty before the fallible unlink.
            try { File.Delete(path); _rejectedCleanup.Remove(account); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _closedAccounts.Add(account);
                throw new CloakSpoolCleanupException("Cloak rejected WAV cleanup failed; its exact target remains owned and account admission is closed.", exception);
            }
        }
    }

    // Bounded startup IO shares the admission gate: no snapshot-to-unlink race.
    internal void SweepOrphans(Guid account)
    {
        lock (_gate)
        {
            var directory = AccountDirectory(account);
            var visited = 0;
            var failures = new List<Exception>();
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++visited > 1024)
                    throw new ChannelAuthenticationUnavailableException("Cloak orphan inspection exceeded its 1024-entry budget; startup is blocked.");
                var extension = Path.GetExtension(path);
                if (extension is not (".audio" or ".wav" or ".attachment" or ".outbound")) continue;
                var owned = Validate(directory, path, extension, extension is ".wav" or ".attachment" ? "D" : "N");
                if (_owners.ContainsKey(owned) || _rejectedCleanup.Values.Contains(owned, StringComparer.Ordinal)) continue;
                try { File.Delete(owned); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failures.Add(exception); }
            }
            if (failures.Count > 0)
                throw new ChannelAuthenticationUnavailableException("Cloak orphan cleanup is unconfirmed; startup is blocked.", new AggregateException(failures));
        }
    }

    private string AccountDirectory(Guid account) => Path.GetFullPath(Path.Combine(settings.MediaRootPath, account.ToString("N")));

    private void RetryRejectedCleanup(Guid account)
    {
        lock (_gate)
        {
            if (!_rejectedCleanup.TryGetValue(account, out var path)) return;
            try { File.Delete(path); _rejectedCleanup.Remove(account); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { throw new CloakSpoolCleanupException("Cloak rejected WAV cleanup remains held; account admission cannot reopen.", exception); }
        }
    }

    private void Finish(Lease lease)
    {
        var released = false;
        try
        {
            lock (_gate)
            {
                if (!_owners.TryGetValue(lease.Path, out var current) || !ReferenceEquals(current, lease)) return;
                try { File.Delete(lease.Path); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _closedAccounts.Add(lease.Account);
                    throw new ChannelProtocolException("Cloak owned server spool cleanup failed; its exact path remains retained.", exception);
                }
                _owners.Remove(lease.Path);
                released = true;
            }
        }
        finally
        {
            // A consumer must call only after its file/native uses have joined.
            // This signal remains distinct from successful artifact retirement.
            lease.ConsumerCompletion.TrySetResult();
            if (released) lease.Cancellation.Dispose();
        }
    }

    internal sealed class Lease
    {
        private readonly CloakSpoolOwnership _owner;
        internal Lease(CloakSpoolOwnership owner, Guid account, string path)
        {
            _owner = owner; Account = account; Path = path; Token = Cancellation.Token;
        }
        internal Guid Account { get; }
        internal string Path { get; }
        internal CancellationToken Token { get; }
        internal OwnedCancellationSignal Cancellation { get; } = new();
        internal TaskCompletionSource ConsumerCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Finish() => _owner.Finish(this);
    }

    internal static string Validate(string accountDirectory, string path, string extension, string guidFormat)
    {
        if (path.Length > 4096 || !TextBounds.IsPersistable(path))
            throw new ChannelProtocolException("Cloak generated spool path is invalid.");
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), Path.GetFullPath(accountDirectory), StringComparison.Ordinal)
            || Path.GetExtension(fullPath) != extension
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(fullPath), guidFormat, out _))
            throw new ChannelProtocolException("Cloak cleanup rejected a path outside its exact generated account ownership.");
        return fullPath;
    }
}

internal sealed class CloakSpoolCleanupException(string message, Exception inner) : IOException(message, inner);
