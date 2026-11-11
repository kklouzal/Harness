using System.Collections.Concurrent;
using System.Text;

/// <summary>
/// Cuts reply text into pieces that are safe to synthesize on their own, as the text arrives
/// (docs/channels.md#incremental-speech). A piece ends after sentence punctuation that is followed by white space and
/// not by a lower-case letter, or at a line break. A full stop inside a number, URL or file name (no space follows),
/// after a single letter or a known abbreviation, or after a list number at the start of a line is not an end, and
/// nothing inside a code fence or an inline code span is. A piece shorter than
/// <see cref="MinimumPieceCharacters"/> waits for the next one; one that reaches
/// <see cref="MaximumPieceCharacters"/> is cut at its last clause mark or space. Pieces with no letter or digit are
/// dropped (a speech provider has nothing to say for them and fails). Offsets count the characters fed since
/// <see cref="Reset"/>.
/// </summary>
internal sealed class VoiceSpeechSegmenter
{
    internal const int MinimumPieceCharacters = 24;
    internal const int MaximumPieceCharacters = 320;
    // The least unfinished text an overdue cut takes at a clause mark or a space.
    internal const int OverdueCharacters = 60;

    /// <summary>A piece and the offset just past it (and the white space after it) in the text fed.</summary>
    internal readonly record struct Piece(string Text, int End);

    private enum Mode { Streaming, Overdue, Final }

    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "mt", "ft", "inc", "ltd", "co", "corp", "gen", "col",
        "lt", "sgt", "capt", "rev", "hon", "fig", "approx", "dept", "est"
    };

    private readonly StringBuilder _pending = new();
    private int _start;
    private bool _fence;

    /// <summary>The offset of the first character not yet released.</summary>
    internal int Start => _start;

    internal void Append(string text, List<Piece> ready)
    {
        _pending.Append(text);
        Drain(ready, Mode.Streaming);
    }

    /// <summary>The text has ended: everything pending is released.</summary>
    internal void Flush(List<Piece> ready) => Drain(ready, Mode.Final);

    /// <summary>
    /// The maximum wait passed with nothing to speak: releases a finished sentence whatever its length (also one whose
    /// end the next character would otherwise confirm), else cuts <see cref="OverdueCharacters"/> or more of
    /// unfinished text at its last clause mark or space. False when nothing could be released.
    /// </summary>
    internal bool CutOverdue(List<Piece> ready)
    {
        var before = ready.Count;
        Drain(ready, Mode.Overdue);
        return ready.Count > before;
    }

    /// <summary>Drops the pending text; the next character fed is at <paramref name="start"/>.</summary>
    internal void Reset(int start)
    {
        _pending.Clear();
        _start = start;
        _fence = false;
    }

    private void Drain(List<Piece> ready, Mode mode)
    {
        while (_pending.Length > 0)
        {
            var text = _pending.ToString();
            var cut = FindCut(text, mode, out var fence);
            if (cut <= 0) return;
            _pending.Remove(0, cut);
            _start += cut;
            _fence = fence;
            var piece = text.AsSpan(0, cut).Trim();
            if (Speakable(piece)) ready.Add(new(piece.ToString(), _start));
            if (mode == Mode.Overdue) mode = Mode.Streaming;
        }
    }

    private static bool Speakable(ReadOnlySpan<char> piece)
    {
        foreach (var character in piece)
            if (char.IsLetterOrDigit(character)) return true;
        return false;
    }

    // Where the first piece of text ends (the index after it and its trailing white space); 0 when it does not end yet.
    private int FindCut(string text, Mode mode, out bool fence)
    {
        fence = _fence;
        var code = false;
        var speakable = false;
        var first = -1;
        int clause = -1, space = -1;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (first >= 0 && index - first >= MaximumPieceCharacters)
                return Forced(text, first, clause, space);
            if (char.IsWhiteSpace(character))
            {
                if (first < 0) continue;
                if (character == '\n')
                {
                    code = false;
                    // A line with nothing to say (a rule, stray markup) ends here whatever its length, and is dropped.
                    if (!fence && (mode == Mode.Overdue || !speakable || index - first >= MinimumPieceCharacters))
                        return SkipWhiteSpace(text, index);
                }
                space = index + 1;
                continue;
            }
            if (first < 0) first = index;
            speakable |= char.IsLetterOrDigit(character);
            if (character == '`')
            {
                var run = index;
                while (run < text.Length && text[run] == '`') run++;
                // A run at the very end may still grow into a fence.
                if (run == text.Length && mode == Mode.Streaming) return 0;
                if (run - index >= 3) fence = !fence;
                else if (!fence) code = !code;
                index = run - 1;
                continue;
            }
            if (fence || code) continue;
            if (character is '。' or '！' or '？')
            {
                var after = SkipClosers(text, index + 1);
                if (mode == Mode.Overdue || after - first >= MinimumPieceCharacters) return SkipWhiteSpace(text, after);
                index = after - 1;
                continue;
            }
            if (character is '.' or '!' or '?' or '…')
            {
                var after = index + 1;
                while (after < text.Length && text[after] is '.' or '!' or '?' or '…') after++;
                var single = character == '.' && after == index + 1;
                after = SkipClosers(text, after);
                if (after == text.Length)
                {
                    // The next character decides (a digit continues a number, a space may end the sentence).
                    if (mode == Mode.Streaming) return 0;
                    if (mode == Mode.Final || !single || !NotAnEnd(text, index, first)) return after;
                    return 0;
                }
                if (!char.IsWhiteSpace(text[after]) || single && NotAnEnd(text, index, first))
                {
                    index = after - 1;
                    continue;
                }
                var next = after;
                var lineBreak = false;
                while (next < text.Length && char.IsWhiteSpace(text[next])) lineBreak |= text[next++] == '\n';
                if (next == text.Length && !lineBreak && mode == Mode.Streaming) return 0;
                if (next < text.Length && !lineBreak && char.IsLower(text[next])
                    || mode != Mode.Overdue && after - first < MinimumPieceCharacters)
                {
                    index = after - 1;
                    continue;
                }
                return next;
            }
            if (character is ',' or ';' or ':' or '—' or '–' && index + 1 < text.Length && char.IsWhiteSpace(text[index + 1]))
                clause = index + 1;
        }
        if (mode == Mode.Final) return text.Length;
        if (mode == Mode.Overdue && first >= 0 && text.Length - first >= OverdueCharacters)
            return clause - first >= MinimumPieceCharacters ? clause : space - first >= MinimumPieceCharacters ? space : 0;
        return 0;
    }

    private static int Forced(string text, int first, int clause, int space)
    {
        if (clause - first >= MinimumPieceCharacters) return clause;
        if (space - first >= MinimumPieceCharacters) return space;
        var cut = first + MaximumPieceCharacters;
        return char.IsHighSurrogate(text[cut - 1]) && char.IsLowSurrogate(text[cut]) ? cut - 1 : cut;
    }

    private static int SkipWhiteSpace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        return index;
    }

    // Closing quotes, brackets and emphasis marks belong to the sentence they end.
    private static int SkipClosers(string text, int index)
    {
        while (index < text.Length && text[index] is '"' or '\'' or ')' or ']' or '”' or '’' or '»' or '*' or '_') index++;
        return index;
    }

    // A single full stop at index that does not end a sentence: after one letter (an initial, "e.g.", "U.S."), a known
    // abbreviation, or a number that starts its line (a list marker).
    private static bool NotAnEnd(string text, int index, int first)
    {
        var start = index;
        while (start > first && char.IsLetterOrDigit(text[start - 1])) start--;
        var word = text.AsSpan(start, index - start);
        if (word.Length == 0) return false;
        if (word.Length == 1 && char.IsLetter(word[0])) return true;
        if (word.IndexOfAnyExceptInRange('0', '9') < 0)
        {
            var before = start;
            while (before > first && text[before - 1] is ' ' or '\t') before--;
            return before == first || text[before - 1] == '\n';
        }
        return Abbreviations.Contains(word.ToString());
    }
}

/// <summary>What <see cref="AssistantDeltaBroadcaster"/> tells the voice side about a run's reply as it streams.</summary>
internal interface IAssistantSpeechTap
{
    void RunStarted(Guid ownerUserId, Guid conversationId, Guid runId);
    void Text(Guid runId, string text);
    /// <summary>A tool call of the current provider turn was accepted (saved); the turn's kept end follows.</summary>
    void ToolCall(Guid runId, string providerCallId);
    /// <summary>A provider turn's streamed text is settled: kept (saved as the run's output) or discarded.</summary>
    void TurnEnded(Guid runId, bool kept);
    void StreamEnded(Guid runId);
    void Changed(Guid ownerUserId, Guid conversationId);
}

/// <summary>
/// The replies of running runs as speech (docs/channels.md#incremental-speech): each run's streamed assistant text, cut
/// into pieces while it is written. A run whose first piece is ready asks the voice outbox worker to begin its delivery;
/// only a voice turn gets one, every other run is dropped at that point and costs nothing more. In memory only: after a
/// restart a begun delivery is finished from the stored messages.
/// </summary>
internal sealed class ChannelVoiceLiveReplies : IAssistantSpeechTap
{
    private readonly ConcurrentDictionary<Guid, ChannelVoiceLiveReply> _replies = new();
    private readonly ConcurrentQueue<ChannelVoiceLiveReply> _begin = new();
    private readonly ChannelVoiceOutboxWakeSignal _wake;

    public ChannelVoiceLiveReplies(ChannelVoiceOutboxWakeSignal wake, AssistantDeltaBroadcaster broadcaster)
    {
        _wake = wake;
        broadcaster.SpeechTap = this;
    }

    public void RunStarted(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        // A resumed run (after a provider outage) keeps the reply it already began.
        if (_replies.TryGetValue(runId, out var existing))
        {
            existing.Resumed();
            return;
        }
        _replies[runId] = new(ownerUserId, conversationId, runId);
    }

    public void Text(Guid runId, string text)
    {
        if (_replies.TryGetValue(runId, out var reply) && reply.Append(text)) RequestBegin(reply);
    }

    public void ToolCall(Guid runId, string providerCallId)
    {
        if (_replies.TryGetValue(runId, out var reply)) reply.ToolCall(providerCallId);
    }

    public void TurnEnded(Guid runId, bool kept)
    {
        if (_replies.TryGetValue(runId, out var reply) && reply.EndTurn(kept)) RequestBegin(reply);
    }

    public void StreamEnded(Guid runId)
    {
        if (!_replies.TryGetValue(runId, out var reply)) return;
        // No delivery began: the terminal projection speaks a finished run's reply, and a paused run starts over.
        if (!reply.EndStream()) _replies.TryRemove(new(runId, reply));
    }

    public void Changed(Guid ownerUserId, Guid conversationId)
    {
        foreach (var reply in _replies.Values)
            if (reply.ConversationId == conversationId && reply.OwnerUserId == ownerUserId) reply.Changed();
    }

    private void RequestBegin(ChannelVoiceLiveReply reply)
    {
        _begin.Enqueue(reply);
        _wake.Signal();
    }

    /// <summary>The runs whose first piece is ready and whose delivery has not been decided.</summary>
    internal IReadOnlyList<ChannelVoiceLiveReply> TakeBeginRequests()
    {
        var requests = new List<ChannelVoiceLiveReply>();
        while (_begin.TryDequeue(out var reply)) requests.Add(reply);
        return requests;
    }

    /// <summary>The run is not a voice turn (or ended, or was replaced) before its delivery began: forget it.</summary>
    internal void Drop(ChannelVoiceLiveReply reply)
    {
        reply.Close();
        _replies.TryRemove(new(reply.RunId, reply));
    }

    /// <summary>The runs this process can deliver while they are still running.</summary>
    internal Guid[] BegunRuns() => _replies.Values.Where(reply => reply.Begun).Select(reply => reply.RunId).ToArray();

    /// <summary>The stream of a claimed delivery's run, when this process holds it; the delivery then owns it.</summary>
    internal ChannelVoiceLiveReply? Find(Guid? runId) =>
        runId is { } id && _replies.TryGetValue(id, out var reply) && reply.Attach() ? reply : null;

    // How long a begun reply whose stream has ended may wait for its delivery to be claimed.
    private static readonly TimeSpan UnclaimedLifetime = TimeSpan.FromHours(2);

    /// <summary>
    /// Forgets begun replies whose row was never claimed here long after their stream ended (the row was settled
    /// elsewhere, such as a route that closed): if such a row is claimed after all, it is spoken from the stored reply.
    /// </summary>
    internal void Sweep()
    {
        foreach (var reply in _replies.Values)
            if (reply.Unclaimed(UnclaimedLifetime)) Drop(reply);
    }
}

/// <summary>
/// One run's reply as speech. The run's thread feeds it (<see cref="Append"/>, <see cref="EndTurn"/>,
/// <see cref="EndStream"/>); the delivery reads it (<see cref="TryTake"/>, <see cref="WaitAsync"/>). It holds at most
/// the spoken limit of released text plus the current provider turn's text.
/// </summary>
internal sealed class ChannelVoiceLiveReply(Guid ownerUserId, Guid conversationId, Guid runId)
{
    /// <summary>
    /// A piece of text to speak, or the point where a provider turn called tools (their provider call ids): the clips
    /// those calls make play there, before any later text.
    /// </summary>
    internal readonly record struct Item(string? Text, string[]? Calls = null);

    private readonly Lock _gate = new();
    private readonly VoiceSpeechSegmenter _segmenter = new();
    private readonly List<VoiceSpeechSegmenter.Piece> _pieces = [];
    private readonly Queue<Item> _ready = new();
    private readonly StringBuilder _turn = new();
    private readonly StringBuilder _spoken = new();
    // Offsets in the current provider turn's text where released pieces ended.
    private readonly List<int> _boundaries = [];
    private readonly List<string> _calls = [];
    private readonly SemaphoreSlim _signal = new(0, 1);
    // The text of a discarded or interrupted attempt at this provider turn, and how much of it the new attempt repeated.
    private string? _replay;
    private int _replayed;
    private int _budget = ChannelVoiceOutboxWorker.MaxSpokenResponseCharacters;
    private bool _held;
    private bool _beginRequested;
    private bool _begun;
    private bool _streamEnded;
    private long _streamEndedAt;
    private bool _attached;
    private bool _changed;
    private bool _closed;

    internal Guid OwnerUserId { get; } = ownerUserId;
    internal Guid ConversationId { get; } = conversationId;
    internal Guid RunId { get; } = runId;

    internal bool Begun { get { lock (_gate) return _begun; } }

    /// <summary>Everything released for speech so far, as one text (the delivery's record).</summary>
    internal string Spoken { get { lock (_gate) return _spoken.ToString(); } }

    /// <summary>The first released piece: the content a delivery begins with.</summary>
    internal string? FirstText { get { lock (_gate) return _ready.FirstOrDefault(item => item.Text is not null).Text; } }

    // True when this text completed the run's first piece: the caller asks for the delivery to begin.
    internal bool Append(string text)
    {
        lock (_gate)
        {
            if (_closed) return false;
            if (_replay is { } replay)
            {
                // A repeated attempt: skip what repeats the earlier one; from the first difference, speak again from
                // the last piece boundary before it (the earlier pieces were spoken and are the same).
                var same = 0;
                while (same < text.Length && _replayed + same < replay.Length && text[same] == replay[_replayed + same]) same++;
                _replayed += same;
                if (same == text.Length) return false;
                if (_replayed < replay.Length)
                {
                    _turn.Length = _replayed;
                    if (!_held || _replayed == 0)
                    {
                        var boundary = _boundaries.LastOrDefault(end => end <= _replayed);
                        _boundaries.RemoveAll(end => end > boundary);
                        _held = false;
                        _segmenter.Reset(boundary);
                        Feed(replay[boundary.._replayed]);
                    }
                }
                _replay = null;
                text = text[same..];
            }
            if (_turn.Length == 0 && !_held)
            {
                // A turn that starts like markup or a tool-call envelope is spoken only if the run keeps it.
                var start = text.AsSpan().TrimStart();
                if (start.Length == 0) return false;
                _held = start[0] is '<' or '{' || start.StartsWith("```");
            }
            _turn.Append(text);
            if (!_held) Feed(text);
            return RequestBegin();
        }
    }

    internal void ToolCall(string providerCallId)
    {
        // Bounded as a message's attachments are: more calls than that cannot all publish a clip.
        lock (_gate)
            if (!_closed && _calls.Count < 64) _calls.Add(providerCallId);
    }

    internal bool EndTurn(bool kept)
    {
        lock (_gate)
        {
            if (_closed) return false;
            if (!kept)
            {
                Repeatable();
                return false;
            }
            FinishTurn();
            if (_calls.Count > 0)
            {
                _ready.Enqueue(new(null, [.. _calls]));
                _calls.Clear();
                Signal();
            }
            return RequestBegin();
        }
    }

    // True when a delivery began (the caller keeps the reply for it).
    internal bool EndStream()
    {
        lock (_gate)
        {
            if (_closed) return false;
            _streamEnded = true;
            _streamEndedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            // The attempt may be repeated after a provider outage; a finished run flushes it (Finish).
            Repeatable();
            Signal();
            return _begun || _beginRequested;
        }
    }

    internal void Resumed()
    {
        lock (_gate) _streamEnded = false;
    }

    internal void Changed()
    {
        lock (_gate)
        {
            _changed = true;
            Signal();
        }
    }

    /// <summary>The delivery's row exists: the reply is this process's to speak.</summary>
    internal void MarkBegun()
    {
        lock (_gate) _begun = true;
    }

    // The claimed delivery takes the reply; false before the row exists.
    internal bool Attach()
    {
        lock (_gate)
        {
            if (_begun) _attached = true;
            return _begun;
        }
    }

    internal bool Unclaimed(TimeSpan lifetime)
    {
        lock (_gate)
            return _begun && !_attached && _streamEnded
                && System.Diagnostics.Stopwatch.GetElapsedTime(_streamEndedAt) >= lifetime;
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _ready.Clear();
            _turn.Clear();
            _replay = null;
            Signal();
        }
    }

    internal bool StreamEnded { get { lock (_gate) return _streamEnded; } }

    /// <summary>Whether a tool result (or other durable change) arrived since the last call.</summary>
    internal bool TakeChanged()
    {
        lock (_gate)
        {
            var changed = _changed;
            _changed = false;
            return changed;
        }
    }

    internal bool TryPeek(out Item item)
    {
        lock (_gate) return _ready.TryPeek(out item);
    }

    internal bool TryTake(out Item item)
    {
        lock (_gate) return _ready.TryDequeue(out item);
    }

    /// <summary>The next text piece, when one is next in line and joining it keeps the segment within <paramref name="room"/>.</summary>
    internal bool TryTakeText(int room, out string text)
    {
        lock (_gate)
        {
            if (_ready.TryPeek(out var item) && item.Text is { } next && next.Length <= room)
            {
                _ready.Dequeue();
                text = next;
                return true;
            }
            text = "";
            return false;
        }
    }

    /// <summary>The run succeeded: its unfinished tail is spoken.</summary>
    internal void Finish()
    {
        lock (_gate)
        {
            if (_closed) return;
            // An attempt that was being repeated ended: only what the last attempt wrote is the reply.
            if (_replay is not null && _replayed > 0 && _replayed < _turn.Length)
            {
                var start = _segmenter.Start;
                _turn.Length = _replayed;
                if (!_held)
                {
                    _segmenter.Reset(start);
                    if (_replayed > start) Feed(_turn.ToString(start, _replayed - start));
                }
            }
            _replay = null;
            FinishTurn();
        }
    }

    /// <summary>The run failed or was cancelled: text that never reached a sentence end is not spoken.</summary>
    internal void DropTail()
    {
        lock (_gate)
        {
            _turn.Clear();
            _boundaries.Clear();
            _segmenter.Reset(0);
            _replay = null;
            _held = false;
        }
    }

    /// <summary>Adds a notice to speak last (a failed run's).</summary>
    internal void Add(string text)
    {
        lock (_gate)
        {
            if (_closed) return;
            _ready.Enqueue(new(text));
            _spoken.Append(_spoken.Length == 0 ? "" : " ").Append(text);
        }
    }

    /// <summary>The maximum wait passed with nothing to speak (<see cref="VoiceSpeechSegmenter.CutOverdue"/>).</summary>
    internal bool CutOverdue()
    {
        lock (_gate)
        {
            if (_closed || _held || _replay is not null) return false;
            var cut = _segmenter.CutOverdue(_pieces);
            Release();
            return cut;
        }
    }

    /// <summary>Until something changes for the delivery (a piece, a turn or stream end, a tool result), at most <paramref name="timeout"/>.</summary>
    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _signal.WaitAsync(timeout, cancellationToken);

    // The current turn's text may be streamed again (a regenerated or resumed attempt): what was spoken of it stays
    // spoken, and the next attempt is compared with it (Append).
    private void Repeatable()
    {
        _replay = _turn.Length > 0 ? _turn.ToString() : null;
        _replayed = 0;
    }

    private void FinishTurn()
    {
        if (_held)
        {
            _held = false;
            _segmenter.Reset(0);
            Feed(_turn.ToString());
        }
        _segmenter.Flush(_pieces);
        Release();
        _turn.Clear();
        _boundaries.Clear();
        _segmenter.Reset(0);
        _replay = null;
    }

    private void Feed(string text)
    {
        _segmenter.Append(text, _pieces);
        Release();
    }

    // Moves the segmenter's pieces to the delivery, within the run's spoken limit: the piece that would pass it is
    // replaced by the shortening notice and nothing after it is taken.
    private void Release()
    {
        foreach (var piece in _pieces)
        {
            _boundaries.Add(piece.End);
            if (_budget <= 0) continue;
            var text = piece.Text;
            if (text.Length > _budget - ChannelVoiceOutboxWorker.TruncationNotice.Length)
            {
                text = ChannelVoiceOutboxWorker.TruncationNotice.Trim();
                _budget = 0;
            }
            else _budget -= text.Length;
            _ready.Enqueue(new(text));
            _spoken.Append(_spoken.Length == 0 ? "" : " ").Append(text);
        }
        if (_pieces.Count > 0) Signal();
        _pieces.Clear();
    }

    private bool RequestBegin()
    {
        // A turn that only called tools has nothing to say yet.
        if (_beginRequested || !_ready.Any(item => item.Text is not null)) return false;
        return _beginRequested = true;
    }

    private void Signal()
    {
        if (_signal.CurrentCount == 0)
        {
            try { _signal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }
}
