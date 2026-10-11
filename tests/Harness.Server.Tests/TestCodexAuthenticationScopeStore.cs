namespace Harness.Server.Tests;

internal sealed class TestCodexAuthenticationScopeStore : ICodexAuthenticationScopeStore
{
    private readonly object _gate = new();
    private long _generation;
    private Guid? _pending;
    private Guid? _active;
    private int _users;
    public async Task<long> ReadGenerationAsync(CancellationToken cancellationToken = default)
    {
        await using var lease = await AcquireUseAsync(cancellationToken);
        return lease.Generation;
    }
    public Task<CodexAuthenticationUseLease> AcquireUseAsync(CancellationToken cancellationToken = default) =>
        Acquire(inspection: false, cancellationToken);
    public Task<CodexAuthenticationInspectionLease> AcquireInspectionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _users++;
            return Task.FromResult(new CodexAuthenticationInspectionLease(_pending is null ? _generation : null, () =>
            {
                lock (_gate) _users--;
                return ValueTask.CompletedTask;
            }));
        }
    }
    private Task<CodexAuthenticationUseLease> Acquire(bool inspection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!inspection && _pending is not null) throw new CodexAppServerProtocolException("Test account scope is unresolved.");
            _users++;
            return Task.FromResult(new CodexAuthenticationUseLease(_generation, () =>
            {
                lock (_gate) _users--;
                return ValueTask.CompletedTask;
            }));
        }
    }
    public Task<CodexAuthenticationAttempt> BeginLoginAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_users != 0 || _active is not null) throw new CodexLoginCapacityException();
            var attempt = new CodexAuthenticationAttempt(Guid.NewGuid(), _pending);
            _pending = _active = attempt.Id;
            return Task.FromResult(attempt);
        }
    }
    public Task CompleteLoginAsync(CodexAuthenticationAttempt attempt, CodexAuthenticationOutcome outcome)
    {
        lock (_gate)
        {
            if (_active != attempt.Id) throw new InvalidOperationException("Test transaction is no longer owned.");
            if (outcome == CodexAuthenticationOutcome.Succeeded) { _generation++; _pending = null; }
            else if (outcome == CodexAuthenticationOutcome.Unchanged) _pending = attempt.PreviousPending;
            _active = null;
            return Task.CompletedTask;
        }
    }
}
