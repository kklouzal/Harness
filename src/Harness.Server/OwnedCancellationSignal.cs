// Coordinators own registration membership; this object owns the CTS lifetime.
// Cancel invokes arbitrary synchronous callbacks without either ownership lock.
// Removing a registration or shutting down can retire the signal during those
// callbacks, but CTS.Dispose must wait until every concurrent Cancel has returned.
internal sealed class OwnedCancellationSignal : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _source = new();
    private readonly CancellationTokenRegistration _lifetimeRegistration;
    private readonly CancellationTokenRegistration _callerRegistration;
    private int _cancellers;
    private bool _retired;

    internal OwnedCancellationSignal(CancellationToken lifetime = default, CancellationToken caller = default)
    {
        _lifetimeRegistration = lifetime.Register(
            static state => ((OwnedCancellationSignal)state!).Cancel(), this);
        _callerRegistration = caller.Register(
            static state => ((OwnedCancellationSignal)state!).Cancel(), this);
    }

    // The owning coordinator holds its membership lock while creating the link,
    // before it can remove/retire this entry. No caller may use Token after removal.
    internal CancellationToken Token => _source.Token;

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_retired) return;
            _cancellers++;
        }
        try
        {
            _source.Cancel();
        }
        finally
        {
            bool dispose;
            lock (_gate)
            {
                _cancellers--;
                dispose = _retired && _cancellers == 0;
            }
            if (dispose) DisposeResources();
        }
    }

    public void Dispose()
    {
        bool dispose;
        lock (_gate)
        {
            if (_retired) return;
            _retired = true;
            dispose = _cancellers == 0;
        }
        if (dispose) DisposeResources();
    }

    private void DisposeResources()
    {
        // No ownership gate is held. If a parent callback is currently entering
        // Cancel it observes retirement; an already-pinned callback completes
        // before reaching here. Self-disposal from that callback is supported.
        _lifetimeRegistration.Dispose();
        _callerRegistration.Dispose();
        _source.Dispose();
    }
}
