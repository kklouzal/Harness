// The server runs one RunWorker instance. Database terminal state can precede
// provider callbacks and foreground cleanup; keep those conversations out of
// claims until their execution lease is disposed. Detached jobs own their lifetime.
internal sealed class RunExecutionSettlement
{
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly HashSet<Guid> _conversations = [];

    internal async Task<Execution?> ClaimAsync(
        string connectionString, Action released, CancellationToken cancellationToken = default)
    {
        // Serialize only selection and registration, never active execution or cleanup.
        await _claimGate.WaitAsync(cancellationToken);
        try
        {
            Guid[] excluded;
            lock (_conversations)
                excluded = [.. _conversations];
            var claim = await RunWorker.ClaimAsync(connectionString, cancellationToken, excluded);
            if (claim is null)
                return null;
            lock (_conversations)
                _conversations.Add(claim.ConversationId);
            return new Execution(this, claim, released);
        }
        finally
        {
            _claimGate.Release();
        }
    }

    internal sealed class Execution(
        RunExecutionSettlement owner, RunWorker.RunClaim claim, Action released) : IDisposable
    {
        private int _disposed;
        private bool _cleanupFailed;
        internal RunWorker.RunClaim Claim { get; } = claim;

        // Only successful startup close_all clears this quarantine by constructing
        // a fresh worker. Releasing it on a timeout could overlap live processes.
        internal void RetainAfterCleanupFailure() => _cleanupFailed = true;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_cleanupFailed)
                return;
            lock (owner._conversations)
                owner._conversations.Remove(Claim.ConversationId);
            released();
        }
    }
}
