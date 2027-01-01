using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Channels;

/// <summary>
/// The tool calls a provider is writing now, for the people watching: which tool, and its arguments as far as they are.
/// Nothing here is executed, stored or sent to a model; the accepted call replaces it. A viewer reads what it has not seen
/// yet, so one that is slow, or that comes late, gets fewer and larger pieces and no queue grows for it. Of long arguments
/// only the beginning and the end are kept.
/// </summary>
internal sealed class LiveToolCalls(Guid conversationId)
{
    internal const int MaxCalls = 32;
    // What names a call (a path, a command) stands at its beginning; what is being written stands at its end.
    internal const int HeadCharacters = 2_048;
    // At least this much of the end is kept, and less than twice as much.
    internal const int TailCharacters = 16_384;
    internal const string Kept = "kept";
    internal const string Dropped = "dropped";

    private readonly Lock gate = new();
    private readonly List<Call> calls = [];
    private readonly List<Viewer> viewers = [];
    private long numbers;

    /// <summary>
    /// The next piece of one call. <see cref="Number"/> names the call among the conversation's live calls. <see cref="Offset"/>
    /// is where <see cref="Text"/> begins in its arguments: beyond the end of the last piece, what lies between is not kept any
    /// more. <see cref="Ended"/>: "kept" when the call is recorded and the conversation's next state has it; "dropped" when it
    /// came to nothing.
    /// </summary>
    internal sealed record Piece(
        Guid ConversationId, Guid RunId, [property: JsonPropertyName("call")] long Number, string? ProviderCallId, string Name,
        long Offset, string Text, string? Ended = null);

    internal void Write(Guid runId, HarnessToolCallDelta delta)
    {
        lock (gate)
        {
            var call = calls.Find(open => open.Index == delta.Index);
            if (delta.Dropped)
            {
                if (call is not null) End(call, Dropped);
                return;
            }
            if (call is null)
            {
                if (calls.Count >= MaxCalls) return;
                calls.Add(call = new(++numbers, runId, delta.Index));
            }
            call.ProviderCallId ??= delta.CallId;
            call.Name ??= delta.Name;
            call.Append(delta.Text);
            if (call.Name is not null) Wake();
        }
    }

    /// <summary>The call is recorded.</summary>
    internal void End(string providerCallId)
    {
        lock (gate)
            if (calls.Find(open => open.ProviderCallId == providerCallId) is { } call) End(call, Kept);
    }

    internal void EndAll(bool kept)
    {
        lock (gate)
            while (calls.Count != 0) End(calls[^1], kept ? Kept : Dropped);
    }

    private void End(Call call, string how)
    {
        call.Ended = how;
        calls.Remove(call);
        Wake();
    }

    private void Wake()
    {
        foreach (var viewer in viewers) viewer.Available.Writer.TryWrite(true);
    }

    internal Viewer Watch()
    {
        var viewer = new Viewer(this);
        lock (gate)
        {
            viewers.Add(viewer);
            if (calls.Count != 0) viewer.Available.Writer.TryWrite(true);
        }
        return viewer;
    }

    internal void Leave(Viewer viewer)
    {
        lock (gate) viewers.Remove(viewer);
        viewer.Available.Writer.TryComplete();
    }

    internal sealed class Viewer(LiveToolCalls owner)
    {
        // How much of each call it has, and whether it knows the call's ID.
        private readonly Dictionary<Call, (long Seen, bool Identified)> known = [];

        internal Channel<bool> Available { get; } = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, AllowSynchronousContinuations = false });

        /// <summary>Completes when there can be something to read, and at once when a read left something.</summary>
        internal Task<bool> WaitAsync(CancellationToken cancellationToken) => Available.Reader.WaitToReadAsync(cancellationToken).AsTask();

        /// <summary>The end of a call this viewer knows, which it reads before anything new.</summary>
        internal bool TryReadEnd(out Piece piece)
        {
            lock (owner.gate)
                foreach (var (call, at) in known)
                {
                    if (call.Ended is null) continue;
                    known.Remove(call);
                    piece = new(owner.ConversationId, call.RunId, call.Number, call.ProviderCallId, call.Name!, at.Seen, "", call.Ended);
                    return true;
                }
            piece = null!;
            return false;
        }

        internal bool TryRead(out Piece piece)
        {
            lock (owner.gate)
            {
                if (TryReadEnd(out piece)) return true;
                foreach (var call in owner.calls)
                {
                    if (call.Name is null) continue;
                    var identified = call.ProviderCallId is not null;
                    if (known.TryGetValue(call, out var at) && at == (call.Length, identified)) continue;
                    var (offset, text) = call.After(at.Seen);
                    known[call] = (offset + text.Length, identified);
                    piece = new(owner.ConversationId, call.RunId, call.Number, call.ProviderCallId, call.Name, offset, text);
                    return true;
                }
                // Cleared under the gate that sets it, so what comes next wakes the viewer again.
                Available.Reader.TryRead(out _);
                piece = null!;
                return false;
            }
        }
    }

    private Guid ConversationId => conversationId;

    private sealed class Call(long number, Guid runId, int index)
    {
        private readonly StringBuilder head = new();
        private readonly StringBuilder tail = new();
        private bool headFull;
        // Where the tail begins in the arguments: at the head's end until something was left out between them.
        private long tailStart;

        internal long Number => number;
        internal Guid RunId => runId;
        internal int Index => index;
        internal string? ProviderCallId { get; set; }
        internal string? Name { get; set; }
        internal string? Ended { get; set; }
        internal long Length => tailStart + tail.Length;

        internal void Append(string text)
        {
            if (text.Length == 0) return;
            if (!headFull)
            {
                var take = Math.Min(text.Length, HeadCharacters - head.Length);
                headFull = take < text.Length;
                // A pair of surrogates is one character and stays together.
                if (headFull && take != 0 && char.IsHighSurrogate(text[take - 1])) take--;
                head.Append(text, 0, take);
                tailStart = head.Length;
                text = text[take..];
            }
            tail.Append(text);
            if (tail.Length < 2 * TailCharacters) return;
            var cut = WholeFrom(tail.Length - TailCharacters);
            tail.Remove(0, cut);
            tailStart += cut;
        }

        /// <summary>What a viewer that has seen this many characters gets next: from there, or from where the kept end begins.</summary>
        internal (long Offset, string Text) After(long seen)
        {
            if (seen < head.Length)
            {
                var rest = head.ToString((int)seen, head.Length - (int)seen);
                return (seen, tailStart == head.Length ? rest + tail : rest);
            }
            var from = (int)Math.Max(0, seen - tailStart);
            return (tailStart + from, tail.ToString(from, tail.Length - from));
        }

        // The arguments are JSON: the kept end does not begin inside an escape or between two surrogates.
        private int WholeFrom(int position)
        {
            for (var back = 1; back <= 5 && back <= position; back++)
                if (tail[position - back] == '\\' && Escapes(position - back))
                    return Math.Clamp(position - back + (tail[position - back + 1] == 'u' ? 6 : 2), position, tail.Length);
            return char.IsLowSurrogate(tail[position]) ? position + 1 : position;
        }

        // Whether the backslash starts an escape: one after an odd number of others is itself escaped.
        private bool Escapes(int backslash)
        {
            var before = 0;
            while (before < backslash && tail[backslash - 1 - before] == '\\') before++;
            return before % 2 == 0;
        }
    }
}
