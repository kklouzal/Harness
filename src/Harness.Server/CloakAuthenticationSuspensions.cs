// One bounded authentication owner per account. Failed physical cleanup retains
// suspension (but not an active verifier) so a later deliberate attempt can retry.
internal sealed class CloakAuthenticationSuspensions
{
    internal const int Capacity = 16;
    private sealed record Entry(Guid Identity, TaskCompletionSource Completion, bool Active);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _closed;

    internal Guid Reserve(Guid account)
    {
        lock (_gate)
        {
            if (_closed || _entries.TryGetValue(account, out var entry) && entry.Active
                || !_entries.ContainsKey(account) && _entries.Count >= Capacity)
                throw new ChannelAuthenticationUnavailableException(
                    "Cloak authentication admission is closed, busy, or exhausted; no verification was dispatched.");
            var identity = Guid.NewGuid();
            _entries[account] = new(identity,
                new(TaskCreationOptions.RunContinuationsAsynchronously), true);
            return identity;
        }
    }

    internal bool IsHeld(Guid account) { lock (_gate) return _entries.ContainsKey(account); }
    internal bool IsActive(Guid account) { lock (_gate) return _entries.TryGetValue(account, out var entry) && entry.Active; }
    internal void RequireActive(Guid account)
    {
        lock (_gate)
            if (!_entries.TryGetValue(account, out var entry) || !entry.Active)
                throw new ChannelAuthenticationUnavailableException(
                    "Cloak authentication requires its endpoint-owned suspension lease.");
    }

    internal void Finish(Guid account, Guid identity, bool cleanupConfirmed)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(account, out var entry) || entry.Identity != identity)
                throw new ChannelAuthenticationUnavailableException("Cloak authentication suspension identity is stale.");
            if (cleanupConfirmed) _entries.Remove(account);
            else _entries[account] = entry with { Active = false };
            entry.Completion.TrySetResult();
        }
    }

    internal Task CloseAdmissionAndJoinAsync()
    {
        lock (_gate)
        {
            _closed = true;
            return Task.WhenAll(_entries.Values.Where(entry => entry.Active)
                .Select(entry => entry.Completion.Task));
        }
    }
}
