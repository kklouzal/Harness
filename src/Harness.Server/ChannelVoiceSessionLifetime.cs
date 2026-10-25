// This owner contains cancellation state only, never retained participant or
// transcript graphs. Queue tokens can identify an old lifetime without keeping
// its history alive. The store creates/registers it while holding its gate.
internal sealed class ChannelVoiceSessionLifetime
{
    private CancellationTokenSource? _source;
    private int _references = 1; // Indexed context owner, held through Cancel.
    private int _retired;

    internal ChannelVoiceSessionRegistration Register(CancellationTokenSource request)
    {
        // Only the current indexed context can call this. Retirement first
        // removes that context under the same store gate, then cancels outside.
        var source = _source ??= new CancellationTokenSource();
        return new(this, source.Token, request);
    }

    internal void AddReference() => Interlocked.Increment(ref _references);

    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0) _source?.Dispose();
    }

    internal void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) != 0) return;
        try { _source?.Cancel(); }
        finally { Release(); }
    }
}

internal sealed class ChannelVoiceSessionRegistration : IAsyncDisposable
{
    private ChannelVoiceSessionLifetime? _owner;
    private readonly CancellationTokenRegistration _registration;
    private readonly CancellationTokenSource _request;
    private Task? _cancellation;

    internal ChannelVoiceSessionRegistration(ChannelVoiceSessionLifetime owner,
        CancellationToken token, CancellationTokenSource request)
    {
        _owner = owner;
        _request = request;
        owner.AddReference();
        try
        {
            _registration = token.Register(static state => ((ChannelVoiceSessionRegistration)state!).CancelRequest(), this);
        }
        catch { _owner = null; owner.Release(); throw; }
    }

    private void CancelRequest()
    {
        // .NET 10 CancelAsync sets IsCancellationRequested synchronously but
        // runs request/provider callbacks asynchronously. Native status updates
        // can therefore retire a context while holding a host control gate
        // without executing foreign callbacks there. The registration owns and
        // joins the returned task before the request source or WAV can retire.
        _cancellation = _request.CancelAsync();
    }

    internal bool BelongsTo(ChannelVoiceSessionLifetime owner) => ReferenceEquals(Volatile.Read(ref _owner), owner);

    // Called only under the store gate after verifying this exact owner is
    // still indexed. Its private source cannot be canceling in that state.
    internal void Accept()
    {
        var owner = Volatile.Read(ref _owner)
            ?? throw new InvalidOperationException("Voice session registration is already retired.");
        if (!_registration.Unregister())
            throw new InvalidOperationException("Current voice session cancellation could not be unregistered.");
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _owner, null, owner), owner))
            throw new InvalidOperationException("Voice session registration changed during acceptance.");
        owner.Release();
    }

    public async ValueTask DisposeAsync()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null) return;
        // Dispose joins an executing callback. Owner retirement retains its
        // independent reference until Cancel returns, including self-disposal.
        try
        {
            _registration.Dispose();
            if (_cancellation is { } cancellation) await cancellation.ConfigureAwait(false);
        }
        finally { owner.Release(); }
    }
}
