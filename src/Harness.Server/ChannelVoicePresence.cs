/// <summary>A voice room as one native account sees it (the account's state namespace tells a re-created identity apart).</summary>
internal readonly record struct ChannelVoiceRoom(Guid AccountId, Guid StateNamespace, string ScopeId, string ConversationId);

/// <summary>Who was in a voice room at a given time, as far as this process observed it (docs/channels.md "Audience roster").</summary>
internal interface IChannelVoicePresence
{
    /// <summary>
    /// The native user ids in <paramref name="room"/> at <paramref name="at"/> (the bot itself included, as the bridge
    /// reports the roster), or null when this process does not know: it was not observing the room's roster then (not
    /// connected or not listening, the bridge down, the server started later) or <paramref name="at"/> is older than
    /// what the timeline keeps.
    /// </summary>
    IReadOnlySet<string>? PresentAt(ChannelVoiceRoom room, DateTime at);
}

/// <summary>
/// The rooms' presence over the last <see cref="Retention"/>, kept from the roster the bridge sends on every change
/// (<c>voice_context</c>, accepted by <see cref="ChannelVoiceContextStore.Observe"/>): who joined and left when, and when
/// the roster was being observed at all. Process-local and bounded: at most <see cref="MaxRooms"/> rooms, and per room
/// at most <see cref="MaxIntervals"/> ended stays and <see cref="MaxSegments"/> observed spans; anything older or dropped
/// for room makes earlier times unknown, never guessed. Times are this process's clock at the roster's arrival.
/// </summary>
internal sealed class ChannelVoicePresenceTimeline(TimeProvider clock) : IChannelVoicePresence
{
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(2);
    internal const int MaxRooms = 64;
    internal const int MaxIntervals = 4_096;
    internal const int MaxSegments = 256;

    private readonly Lock _gate = new();
    private readonly Dictionary<ChannelVoiceRoom, Room> _rooms = [];
    private readonly Dictionary<Guid, ChannelVoiceRoom> _observing = [];

    /// <summary>The account's room roster as of now (replaces whatever room the account observed before).</summary>
    internal void Observe(ChannelVoiceRoom room, IEnumerable<string> present)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            if (_observing.TryGetValue(room.AccountId, out var prior) && prior != room) Close(prior, now);
            if (!_rooms.TryGetValue(room, out var state))
            {
                if (_rooms.Count >= MaxRooms) Evict();
                _rooms.Add(room, state = new());
            }
            _observing[room.AccountId] = room;
            state.LastChange = now;
            if (state.Segments.Count == 0 || state.Segments[^1].Until is not null)
            {
                state.Segments.Add((now, null));
                state.Present.Clear();
            }
            var ids = present.ToHashSet(StringComparer.Ordinal);
            foreach (var (id, since) in state.Present.ToArray())
                if (!ids.Contains(id))
                {
                    state.Present.Remove(id);
                    state.Ended.Add((id, since, now));
                }
            foreach (var id in ids) state.Present.TryAdd(id, now);
            Prune(state, now);
        }
    }

    /// <summary>The account's roster is no longer observed from now on (left, not listening, retired or stopped).</summary>
    internal void Lose(Guid accountId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_gate)
            if (_observing.TryGetValue(accountId, out var room)) Close(room, now);
    }

    public IReadOnlySet<string>? PresentAt(ChannelVoiceRoom room, DateTime at)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            if (!_rooms.TryGetValue(room, out var state)) return null;
            Prune(state, now);
            if (at < state.Floor || !state.Segments.Any(segment => segment.From <= at && (segment.Until is not { } until || at < until)))
                return null;
            var present = new HashSet<string>(StringComparer.Ordinal);
            if (state.Segments[^1].Until is null)
                foreach (var (id, since) in state.Present)
                    if (since <= at) present.Add(id);
            foreach (var (id, from, until) in state.Ended)
                if (from <= at && at < until) present.Add(id);
            return present;
        }
    }

    private void Close(ChannelVoiceRoom room, DateTime now)
    {
        _observing.Remove(room.AccountId);
        if (!_rooms.TryGetValue(room, out var state) || state.Segments.Count == 0 || state.Segments[^1].Until is not null) return;
        foreach (var (id, since) in state.Present) state.Ended.Add((id, since, now));
        state.Present.Clear();
        state.Segments[^1] = (state.Segments[^1].From, now);
        state.LastChange = now;
        Prune(state, now);
    }

    // The room observed least recently goes first; a room being observed now is kept (at most one per account).
    private void Evict()
    {
        var observed = _observing.Values.ToHashSet();
        var oldest = _rooms.Where(pair => !observed.Contains(pair.Key)).OrderBy(pair => pair.Value.LastChange).Select(pair => pair.Key)
            .Cast<ChannelVoiceRoom?>().FirstOrDefault();
        if (oldest is { } room) _rooms.Remove(room);
    }

    // Ended stays and spans older than the retention go; overflow drops the oldest and raises the floor past them.
    private static void Prune(Room state, DateTime now)
    {
        // Clamped: every valid clock value is accepted, DateTime.MinValue's day included.
        var cutoff = now.Ticks > Retention.Ticks ? now - Retention : DateTime.MinValue;
        if (state.Floor < cutoff) state.Floor = cutoff;
        state.Ended.RemoveAll(stay => stay.Until <= state.Floor);
        state.Segments.RemoveAll(segment => segment.Until is { } until && until <= state.Floor);
        if (state.Ended.Count > MaxIntervals)
        {
            state.Ended.Sort((a, b) => a.Until.CompareTo(b.Until));
            var drop = state.Ended.Count - MaxIntervals;
            state.Floor = state.Ended[drop - 1].Until;
            state.Ended.RemoveRange(0, drop);
        }
        if (state.Segments.Count > MaxSegments)
        {
            var drop = state.Segments.Count - MaxSegments;
            state.Floor = Max(state.Floor, state.Segments[drop - 1].Until!.Value);
            state.Segments.RemoveRange(0, drop);
        }
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private sealed class Room
    {
        internal readonly Dictionary<string, DateTime> Present = new(StringComparer.Ordinal);
        internal readonly List<(string Id, DateTime From, DateTime Until)> Ended = [];
        // Observed spans, oldest first; only the last can be open (Until null).
        internal readonly List<(DateTime From, DateTime? Until)> Segments = [];
        internal DateTime Floor = DateTime.MinValue;
        internal DateTime LastChange;
    }
}
