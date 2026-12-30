using System.Collections.Concurrent;

/// <summary>
/// Who has a device's desktop, by run, so that the agents of one conversation (its main agent and its subagents) take turns
/// at it. A device gives its desktop to one run, which keeps it while it works; without this a subagent would be refused for as
/// long as its parent's run, or another subagent's, goes on. An agent that needs a desktop another one of its conversation
/// has waits until that one has not used it for <see cref="NodeToolOptions.DesktopTurnIdle"/>, and then takes it over. Another
/// conversation's agent never waits: it gets desktop_busy at once, as before. Held in this process, as the device's
/// connection and every run's session are.
/// </summary>
internal sealed class DesktopTurns(TimeProvider time)
{
    /// <summary>A run that can hold desktops, and the conversation at the root of its team.</summary>
    internal interface IHolder
    {
        Guid Team { get; }

        /// <summary>Whether the run records this desktop now: letting go of it would end the recording.</summary>
        bool Records(Guid device);

        /// <summary>
        /// Lets go of the desktop on the device, for another agent of the same conversation. Never fails: a release the device
        /// does not get ends with its lease.
        /// </summary>
        Task YieldAsync(Guid device);
    }

    private sealed class Desk
    {
        internal IHolder? Holder;
        internal int InUse;
        internal long LastUsed;
        internal bool Yielding;
        internal readonly List<IHolder> Waiting = [];
    }

    private readonly ConcurrentDictionary<Guid, Desk> _desks = new();

    /// <summary>
    /// Makes <paramref name="holder"/> the user of the desktop for one call, which ends when the result is disposed. False when
    /// another agent of its conversation still used it after <paramref name="wait"/>. With another conversation's run on the
    /// desktop the call goes on, and the device answers it.
    /// </summary>
    internal async Task<(bool Free, IDisposable? Use)> TakeAsync(Guid device, IHolder holder, TimeSpan idle, TimeSpan wait, TimeSpan poll,
        CancellationToken cancellationToken)
    {
        var desk = _desks.GetOrAdd(device, static _ => new Desk());
        var started = time.GetTimestamp();
        var queued = false;
        try
        {
            while (true)
            {
                IHolder? leaving;
                lock (desk)
                {
                    leaving = null;
                    if (!desk.Yielding)
                    {
                        if (desk.Holder == holder) return (true, Begin(desk, holder));
                        if (desk.Holder is { } other && other.Team != holder.Team) return (true, null);
                        // First come, first served among those that wait.
                        if (desk.Waiting.Count == 0 || desk.Waiting[0] == holder)
                        {
                            if (desk.Holder is not { } current) return (true, Begin(desk, holder));
                            if (desk.InUse == 0 && !current.Records(device) && time.GetElapsedTime(desk.LastUsed) >= idle)
                            {
                                desk.Yielding = true;
                                leaving = current;
                            }
                        }
                    }
                    if (leaving is null && !queued)
                    {
                        desk.Waiting.Add(holder);
                        queued = true;
                    }
                }
                if (leaving is not null)
                {
                    try { await leaving.YieldAsync(device); }
                    catch
                    {
                        lock (desk) desk.Yielding = false;
                        throw;
                    }
                    lock (desk)
                    {
                        desk.Yielding = false;
                        return (true, Begin(desk, holder));
                    }
                }
                if (time.GetElapsedTime(started) >= wait) return (false, null);
                await Task.Delay(poll, time, cancellationToken);
            }
        }
        finally
        {
            if (queued) lock (desk) desk.Waiting.Remove(holder);
        }
    }

    /// <summary>The device did not give the run its desktop.</summary>
    internal void Leave(Guid device, IHolder holder)
    {
        if (_desks.TryGetValue(device, out var desk)) Leave(desk, holder);
    }

    /// <summary>The run ended.</summary>
    internal void Leave(IHolder holder)
    {
        foreach (var desk in _desks.Values) Leave(desk, holder);
    }

    private static void Leave(Desk desk, IHolder holder)
    {
        lock (desk)
            if (desk.Holder == holder) desk.Holder = null;
    }

    private Use Begin(Desk desk, IHolder holder)
    {
        if (desk.Holder != holder) desk.InUse = 0;
        desk.Holder = holder;
        desk.InUse++;
        return new Use(this, desk, holder);
    }

    private sealed class Use(DesktopTurns turns, Desk desk, IHolder holder) : IDisposable
    {
        public void Dispose()
        {
            lock (desk)
            {
                // Its run ended or let go before the call did, and another one can have the desktop by now.
                if (desk.Holder != holder) return;
                desk.InUse--;
                desk.LastUsed = turns.Now;
            }
        }
    }

    private long Now => time.GetTimestamp();
}
