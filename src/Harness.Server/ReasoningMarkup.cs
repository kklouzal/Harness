using System.Buffers;
using System.Text;
using System.Text.Json;

// Gemma 4 control-token text, handled for llama.cpp and vLLM. TensorFold owns this
// itself: it returns clean replies and treats request text as ordinary text, so its
// requests and replies skip all of this. Some fine-tunes write these tokens as plain
// content (wrong or empty channel names, unclosed channels), and a server that
// splits reasoning on the literal text "<|channel>thought" then returns the raw
// markup as the reply. Harness acts only on these exact strings, so clean
// provider output never changes. See docs/providers.md#leaked-reasoning-and-control-token-markup.
//
// The Gemma tool-call tokens (<|tool_call>, <|tool>, <|tool_response>, <|"|>
// and their closers) are deliberately excluded: they bracket call payloads, so
// removing them would turn a call the server failed to parse into garbled prose.
internal static class GemmaControlTokens
{
    internal const string ChannelOpen = "<|channel>";
    internal const string ChannelClose = "<channel|>";
    internal const string TurnOpen = "<|turn>";
    internal const string TurnClose = "<turn|>";
    internal const string Think = "<|think|>";
    private const char ZeroWidthSpace = '​';
    private static readonly string[] Tokens = [ChannelOpen, ChannelClose, TurnOpen, TurnClose, Think];
    private static readonly SearchValues<string> TokenSearch = SearchValues.Create(Tokens, StringComparison.Ordinal);

    // Every token starts with '<' and contains no other '<', so occurrences never
    // overlap and a partial match can only begin at a '<'.
    internal static string? Match(ReadOnlySpan<char> candidate)
    {
        foreach (var token in Tokens)
            if (candidate.SequenceEqual(token)) return token;
        return null;
    }

    internal static bool IsProperPrefix(ReadOnlySpan<char> candidate)
    {
        foreach (var token in Tokens)
            if (token.Length > candidate.Length && token.AsSpan().StartsWith(candidate)) return true;
        return false;
    }

    // A5: the text without any literal token, removed to a fixed point (a token that a removal joins
    // together is removed too). Unchanged text is returned as the same instance.
    internal static string Remove(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var round = 0; round < 64 && ContainsToken(text); round++)
        {
            var result = new StringBuilder(text.Length);
            var copied = 0;
            for (var found = text.AsSpan().IndexOfAny(TokenSearch); found >= 0;
                 found = text.AsSpan(copied).IndexOfAny(TokenSearch))
            {
                var index = copied + found;
                result.Append(text, copied, index - copied);
                copied = index + Tokens.First(token => text.AsSpan(index).StartsWith(token)).Length;
            }
            text = result.Append(text, copied, text.Length - copied).ToString();
        }
        return text;
    }

    // The length of a suffix that could still become a token once more text arrives (only a suffix
    // starting at the last '<' can).
    internal static int PartialSuffixLength(string text)
    {
        var start = text.LastIndexOf('<');
        return start >= 0 && IsProperPrefix(text.AsSpan(start)) ? text.Length - start : 0;
    }

    // Text without a literal token is left unchanged by B1 and by rules A1-A3:
    // a token that a removal joins together needs a removal first.
    internal static bool ContainsToken(ReadOnlySpan<char> text) => text.IndexOfAny(TokenSearch) >= 0;

    // B1: makes literal control-token text inert for a server that tokenizes
    // message text with special-token parsing. A zero-width space after '<'
    // keeps the text visible to the model but never encodes as the control
    // token. Only the exact strings change, and the result contains none of
    // them, so the transformation is idempotent. Unchanged text is returned as
    // the same instance.
    internal static string Neutralize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        StringBuilder? result = null;
        var copied = 0;
        for (var found = text.AsSpan().IndexOfAny(TokenSearch); found >= 0; found = text.AsSpan(copied).IndexOfAny(TokenSearch))
        {
            var index = copied + found;
            result ??= new StringBuilder(text.Length + 8);
            result.Append(text, copied, index + 1 - copied).Append(ZeroWidthSpace);
            copied = index + 1;
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    // B1 for tool-call arguments. Template-applying servers decode the JSON before
    // rendering it, so a token spelled with JSON escapes ("\u003c|turn>") would
    // decode to live control-token text. The literal pass covers every unescaped
    // string (a '<' in valid JSON is always inside one); a string literal with an
    // escape whose decoded value still holds a token is re-encoded, neutralized.
    // Every other character is kept, so this is idempotent and returns unchanged
    // text as the same instance. Text the server cannot parse is rendered raw,
    // where the literal pass already applies.
    internal static string NeutralizeJson(string json)
    {
        var text = Neutralize(json);
        if (!text.Contains("\\u", StringComparison.Ordinal)) return text;
        StringBuilder? result = null;
        var copied = 0;
        for (var start = text.IndexOf('"'); start >= 0; start = text.IndexOf('"', start + 1))
        {
            var end = start + 1;
            // Only a \u escape can decode to a token character: the other escapes
            // yield one of " \ / \b \f \n \r \t, which no token contains, so without
            // \u every decoded token was already literal text, neutralized above.
            var unicodeEscape = false;
            for (; end < text.Length && text[end] != '"'; end++)
                if (text[end] == '\\')
                {
                    if (end + 1 < text.Length && text[end + 1] == 'u') unicodeEscape = true;
                    end++;
                }
            if (end >= text.Length) break;
            if (unicodeEscape && Decode(text.AsSpan(start, end + 1 - start)) is { } value
                && Neutralize(value) is var neutral && !ReferenceEquals(neutral, value))
            {
                result ??= new StringBuilder(text.Length + 8);
                result.Append(text, copied, start - copied).Append(ModelInputJson.Serialize(neutral));
                copied = end + 1;
            }
            start = end;
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();

        static string? Decode(ReadOnlySpan<char> literal)
        {
            try
            {
                return JsonSerializer.Deserialize<string>(literal);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

}

// A: normalizes assistant content from an OpenAI-compatible provider. Content is
// fed incrementally (streamed deltas) or whole (non-streaming replies and replayed
// history); both run the same state machine, so they agree exactly.
//
//   A1  <|channel>NAME\n…<channel|> in content: the body moves to reasoning. NAME
//       is any first line of at most 32 non-whitespace characters, and is dropped.
//       A body that is only whitespace is dropped.
//   A2  A channel still open when the reply finishes: the opener and a completed
//       NAME line are removed and the rest stays content (it is the reply). An
//       interrupted stream (cancellation, failure, output limit) keeps it as
//       reasoning instead, which is how it streamed live.
//   A3  Any other control token left in content is removed. A token that a
//       removal joins together is a token too (the result is a fixed point).
//   A4  Exactly one line that is only "</think>" (outside fences, with no
//       "<think>" before it) when the response carries reasoning: the text before
//       it is reasoning and the text after it the reply. This runs on the
//       finished content, so the live stream is not corrected retroactively.
//
// No rule applies inside a fenced code block or to a token written directly
// after a backtick (`<|channel>` as inline code). After a removal at the very
// start of the reply, its leading blank lines are dropped.
//
//   A5  Provider reasoning loses its literal control tokens too (to a fixed point;
//       a partial token at a delta's end is held until the next one), and reasoning
//       that is only whitespace afterwards is none. A fine-tune that writes a second
//       "<|channel>" inside its thought channel otherwise shows it in the reasoning.
//
// Streaming holds back only what could still become a marker or be dropped: a
// suffix that is a prefix of a token, an open channel's name line (at most 33
// characters), a partial "<channel|>" inside a channel, and whitespace that may
// still be trimmed (a channel's leading whitespace, and spaces on a leading line
// after a removal at the start). The raw content limit bounds all of it.
// Everything else is published as it arrives, one coalesced delta per kind for
// each provider delta.
internal sealed class ReasoningMarkupNormalizer
{
    internal const string ThinkEnd = "</think>";
    private const string ThinkStart = "<think>";
    private const int MaxChannelNameLength = 32;
    // Nested partial tokens are resolved to a fixed point up to this depth; deeper
    // adversarial nesting is released as literal text.
    private const int MaxPartialDepth = 16;

    internal readonly record struct Emission(bool Reasoning, string Text);
    internal readonly record struct Result(string Content, string? Reasoning);

    private readonly int maxReasoningBytes;
    private readonly Func<Exception> reasoningLimitExceeded;
    private readonly StringBuilder content = new();
    private readonly StringBuilder reasoning = new();
    private int reasoningBytes;
    // A5: provider reasoning that could still become a control token.
    private string reasoningPending = "";
    // The provider sent reasoning, even if A5 left none of it: A4 keys on that, not on the text.
    private bool providerReasoning;

    // Content: partial tokens awaiting their next surviving character.
    private readonly StringBuilder pending = new();
    private readonly List<int> partialStarts = [];
    private char lastOutput;
    private bool trimLeading;
    private readonly StringBuilder leadingWhitespace = new();
    private FenceTracker fence;
    private bool openersAreStray;

    // An open channel in content.
    private bool inChannel;
    private bool headerOpen;
    private readonly StringBuilder header = new();
    private readonly StringBuilder body = new();
    private int bodyEmitStart = -1;
    private string bodySeparator = "";
    private int closerMatched;

    private List<Emission>? sink;
    private readonly StringBuilder segment = new();
    private bool segmentReasoning;
    private Result? result;
    // The server already separated reasoning and removed markup: text passes through
    // unchanged, and only the reasoning limit and whitespace-only reasoning rule apply.
    private readonly bool serverOwnsMarkup;

    internal ReasoningMarkupNormalizer(int maxReasoningBytes, Func<Exception> reasoningLimitExceeded,
        bool serverOwnsMarkup = false)
    {
        this.serverOwnsMarkup = serverOwnsMarkup;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReasoningBytes);
        this.maxReasoningBytes = maxReasoningBytes;
        this.reasoningLimitExceeded = reasoningLimitExceeded;
    }

    // Raw content or reasoning text has been received (before normalization).
    internal bool ReceivedOutput { get; private set; }

    // Whole-text normalization, used for non-streaming replies (reasoningPresent:
    // the provider sent reasoning) and for replayed assistant history.
    internal static Result Normalize(string content, bool reasoningPresent)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!GemmaControlTokens.ContainsToken(content))
            // Only A4 can apply; this is what the state machine computes for such text.
            return reasoningPresent && TrySplitThinkEnd(content, out var before, out var after)
                ? new(after, before.Length == 0 ? null : before)
                : new(content, null);
        var normalizer = new ReasoningMarkupNormalizer(int.MaxValue,
            () => new InvalidOperationException("Unbounded normalization exceeded its reasoning budget."));
        normalizer.AppendContent(content, null);
        return normalizer.Complete(null, reasoningPresent);
    }

    // B2: the visible text of an assistant history message. Recovered reasoning is
    // discarded; replayed reasoning follows the provider's own replay policy. The
    // stored message is unchanged. Replay has no reliable record of whether the
    // original response carried reasoning, so A4 applies on its structural
    // signature alone; a reply normalized at response time is unchanged here.
    internal static string ForReplay(string content) => Normalize(content, reasoningPresent: true).Content;

    internal void AppendReasoning(string value, List<Emission>? emissions)
    {
        ThrowIfCompleted();
        if (value.Length == 0) return;
        ReceivedOutput = true;
        providerReasoning = true;
        Begin(emissions);
        var bytes = Encoding.UTF8.GetByteCount(value);
        if (bytes > maxReasoningBytes - reasoningBytes) throw reasoningLimitExceeded();
        reasoningBytes += bytes;
        if (serverOwnsMarkup)
        {
            reasoning.Append(value);
            Emit(true, value);
            End();
            return;
        }
        var text = GemmaControlTokens.Remove(reasoningPending + value);
        var held = GemmaControlTokens.PartialSuffixLength(text);
        reasoningPending = text[^held..];
        var ready = text[..^held];
        if (ready.Length != 0)
        {
            reasoning.Append(ready);
            Emit(true, ready);
        }
        End();
    }

    // A5: a held partial token that never completed is literal reasoning.
    private void FlushReasoning(bool emit)
    {
        if (reasoningPending.Length == 0) return;
        reasoning.Append(reasoningPending);
        if (emit) Emit(true, reasoningPending);
        reasoningPending = "";
    }

    internal void AppendContent(string value, List<Emission>? emissions)
    {
        ThrowIfCompleted();
        if (value.Length == 0) return;
        ReceivedOutput = true;
        Begin(emissions);
        if (serverOwnsMarkup)
        {
            content.Append(value);
            Emit(false, value);
            End();
            return;
        }
        foreach (var character in value)
        {
            if (inChannel) FeedChannel(character);
            else FeedContent(character);
        }
        End();
    }

    // The reply finished normally (finish_reason stop or tool_calls). Held text is
    // released to emissions; A2 and A4 apply.
    internal Result Complete(List<Emission>? emissions, bool reasoningPresent = false)
    {
        if (result is { } completed) return completed;
        Begin(emissions);
        FlushReasoning(emit: true);
        if (inChannel)
        {
            // A2. An unfinished name line is not a name; held closer text is literal.
            var rest = new StringBuilder(header.Length + body.Length + closerMatched);
            rest.Append(headerOpen ? header : body).Append(GemmaControlTokens.ChannelClose, 0, closerMatched);
            CloseChannelState();
            if (ContentEmpty) trimLeading = true;
            openersAreStray = true;
            foreach (var character in rest.ToString()) FeedContent(character);
        }
        FlushPending();
        End();
        return Finish(reasoningPresent);
    }

    // The stream stopped before a normal finish. Nothing is emitted: an open
    // channel's body is kept as reasoning (it already streamed as reasoning), a
    // partial name or closer is dropped and held content is released.
    internal Result Interrupted()
    {
        if (result is { } completed) return completed;
        Begin(null);
        FlushReasoning(emit: false);
        if (inChannel)
        {
            CommitBody();
            CloseChannelState();
        }
        FlushPending();
        End();
        return Finish(false);
    }

    private Result Finish(bool reasoningPresent)
    {
        var text = content.ToString();
        if (!serverOwnsMarkup && (reasoningPresent || providerReasoning || reasoning.Length != 0)
            && TrySplitThinkEnd(text, out var before, out var after)
            && Encoding.UTF8.GetByteCount(before) + 2 <= maxReasoningBytes - reasoningBytes)
        {
            if (before.Length != 0)
            {
                if (reasoning.Length != 0) reasoning.Append("\n\n");
                reasoning.Append(before);
            }
            text = after;
        }
        // A5: reasoning that is only whitespace (for example once its stray tokens are gone) is none.
        var reasoningText = reasoning.ToString();
        var final = new Result(text, string.IsNullOrWhiteSpace(reasoningText) ? null : reasoningText);
        result = final;
        return final;
    }

    private void ThrowIfCompleted()
    {
        if (result is not null) throw new InvalidOperationException("The provider reply was already finished.");
    }

    private bool ContentEmpty => content.Length == 0 && pending.Length == 0;

    private void FeedContent(char character)
    {
        if (fence.InFence)
        {
            Output(character);
            return;
        }
        if (partialStarts.Count != 0)
        {
            var top = partialStarts[^1];
            pending.Append(character);
            var candidate = pending.ToString(top, pending.Length - top);
            if (GemmaControlTokens.Match(candidate) is { } token)
            {
                pending.Length = top;
                partialStarts.RemoveAt(partialStarts.Count - 1);
                OnToken(token, pending.Length != 0 ? pending[^1] : lastOutput);
                return;
            }
            if (GemmaControlTokens.IsProperPrefix(candidate)) return;
            pending.Length--;
            if (character == '<')
            {
                Push();
                return;
            }
            FlushPending();
            Output(character);
            return;
        }
        if (character == '<') Push();
        else Output(character);
    }

    private void Push()
    {
        if (partialStarts.Count == MaxPartialDepth)
        {
            // Release the oldest partial as literal text.
            var end = partialStarts[1];
            var released = pending.ToString(0, end);
            pending.Remove(0, end);
            partialStarts.RemoveAt(0);
            for (var index = 0; index < partialStarts.Count; index++) partialStarts[index] -= end;
            foreach (var character in released) Output(character);
        }
        partialStarts.Add(pending.Length);
        pending.Append('<');
    }

    private void FlushPending()
    {
        if (pending.Length == 0) return;
        var released = pending.ToString();
        pending.Clear();
        partialStarts.Clear();
        foreach (var character in released) Output(character);
    }

    private void OnToken(string token, char previous)
    {
        if (previous == '`')
        {
            // Inline code such as `<|channel>` names the token; it is not markup.
            FlushPending();
            foreach (var character in token) Output(character);
            return;
        }
        if (ContentEmpty) trimLeading = true;
        if (token == GemmaControlTokens.ChannelOpen && !openersAreStray)
        {
            inChannel = true;
            headerOpen = true;
        }
        // Otherwise A3: the token is removed.
    }

    private void Output(char character)
    {
        if (trimLeading)
        {
            if (character == '\n')
            {
                leadingWhitespace.Clear();
                return;
            }
            if (char.IsWhiteSpace(character))
            {
                leadingWhitespace.Append(character);
                return;
            }
            trimLeading = false;
            foreach (var whitespace in leadingWhitespace.ToString()) Commit(whitespace);
            leadingWhitespace.Clear();
        }
        Commit(character);
    }

    private void Commit(char character)
    {
        content.Append(character);
        Emit(false, character);
        fence.Observe(character);
        lastOutput = character;
    }

    private void FeedChannel(char character)
    {
        var close = GemmaControlTokens.ChannelClose;
        if (character == close[closerMatched])
        {
            if (++closerMatched == close.Length)
            {
                closerMatched = 0;
                CommitBody();
                CloseChannelState();
                if (ContentEmpty) trimLeading = true;
            }
            return;
        }
        if (closerMatched != 0)
        {
            var held = closerMatched;
            closerMatched = 0;
            for (var index = 0; index < held; index++) ChannelCharacter(close[index]);
        }
        // "<channel|>" contains '<' only first, so a mismatch restarts only at '<'.
        if (character == '<') closerMatched = 1;
        else ChannelCharacter(character);
    }

    private void ChannelCharacter(char character)
    {
        if (headerOpen)
        {
            if (character == '\n')
            {
                headerOpen = false;
                header.Clear();
                return;
            }
            if (character != '\r' && char.IsWhiteSpace(character) || header.Length == MaxChannelNameLength)
            {
                // Not a name: the first line is part of the body.
                headerOpen = false;
                var text = header.ToString();
                header.Clear();
                foreach (var item in text) BodyCharacter(item);
                BodyCharacter(character);
                return;
            }
            header.Append(character);
            return;
        }
        BodyCharacter(character);
    }

    private void BodyCharacter(char character)
    {
        if (bodyEmitStart < 0)
        {
            if (char.IsWhiteSpace(character))
            {
                body.Append(character);
                return;
            }
            bodySeparator = reasoning.Length != 0 ? "\n\n" : "";
            ChargeReasoning(bodySeparator.Length);
            bodyEmitStart = body.Length;
            Emit(true, bodySeparator);
        }
        // Input text is valid UTF-16, so a high surrogate is always followed by its pair.
        ChargeReasoning(character switch
        {
            < (char)0x80 => 1,
            < (char)0x800 => 2,
            _ when char.IsHighSurrogate(character) => 4,
            _ when char.IsLowSurrogate(character) => 0,
            _ => 3
        });
        body.Append(character);
        Emit(true, character);
    }

    private void ChargeReasoning(int bytes)
    {
        if (bytes > maxReasoningBytes - reasoningBytes) throw reasoningLimitExceeded();
        reasoningBytes += bytes;
    }

    private void CommitBody()
    {
        if (bodyEmitStart >= 0)
            reasoning.Append(bodySeparator).Append(body, bodyEmitStart, body.Length - bodyEmitStart);
    }

    private void CloseChannelState()
    {
        inChannel = false;
        headerOpen = false;
        header.Clear();
        body.Clear();
        bodyEmitStart = -1;
        bodySeparator = "";
        closerMatched = 0;
    }

    private void Begin(List<Emission>? emissions)
    {
        sink = emissions;
        segment.Clear();
    }

    private void Emit(bool isReasoning, char character)
    {
        if (sink is null) return;
        if (segment.Length != 0 && segmentReasoning != isReasoning) FlushSegment();
        segmentReasoning = isReasoning;
        segment.Append(character);
    }

    private void Emit(bool isReasoning, string text)
    {
        if (sink is null || text.Length == 0) return;
        if (segment.Length != 0 && segmentReasoning != isReasoning) FlushSegment();
        segmentReasoning = isReasoning;
        segment.Append(text);
    }

    private void FlushSegment()
    {
        if (segment.Length == 0) return;
        sink!.Add(new(segmentReasoning, segment.ToString()));
        segment.Clear();
    }

    private void End()
    {
        if (sink is not null) FlushSegment();
        sink = null;
    }

    // A4 on finished content: exactly one line that is only "</think>" outside
    // fences, with no "<think>" before it. "before" is trimmed at its end; "after"
    // loses only its leading blank lines, so its first line keeps its indentation.
    private static bool TrySplitThinkEnd(string text, out string before, out string after)
    {
        before = after = "";
        if (!text.Contains(ThinkEnd, StringComparison.Ordinal)) return false;
        var tracker = default(FenceTracker);
        var openerSeen = false;
        int found = -1, foundNext = -1;
        for (var lineStart = 0; lineStart <= text.Length;)
        {
            var newline = text.IndexOf('\n', lineStart);
            var lineEnd = newline < 0 ? text.Length : newline;
            var line = text.AsSpan(lineStart, lineEnd - lineStart);
            if (!tracker.InFence)
            {
                if (line.Trim().SequenceEqual(ThinkEnd))
                {
                    if (found >= 0 || openerSeen) return false;
                    found = lineStart;
                    foundNext = newline < 0 ? text.Length : newline + 1;
                }
                else if (found < 0 && line.Contains(ThinkStart, StringComparison.Ordinal)) openerSeen = true;
            }
            foreach (var character in line) tracker.Observe(character);
            if (newline < 0) break;
            tracker.Observe('\n');
            lineStart = newline + 1;
        }
        if (found < 0) return false;
        before = text[..found].TrimEnd();
        var start = foundNext;
        for (var index = foundNext; index < text.Length && char.IsWhiteSpace(text[index]); index++)
            if (text[index] == '\n') start = index + 1;
        after = text[start..];
        return true;
    }

    // CommonMark-style fenced code blocks, observed one output character at a time:
    // up to three spaces, then three or more backticks or tildes open a fence (the
    // rest of that line is its info string); a line of at least as many of the same
    // character, then only whitespace, closes it.
    private struct FenceTracker
    {
        private enum Phase : byte { Indent, Run, Rest, Plain }

        private bool inFence;
        private char fenceCharacter;
        private int fenceLength;
        private Phase phase;
        private int indent;
        private char runCharacter;
        private int runLength;
        private bool openingLine;
        private bool closeCandidate;

        internal readonly bool InFence => inFence;

        internal void Observe(char character)
        {
            if (character == '\n')
            {
                if (inFence && !openingLine
                    && (phase == Phase.Run && runLength >= fenceLength || phase == Phase.Rest && closeCandidate))
                    inFence = false;
                phase = Phase.Indent;
                indent = 0;
                runLength = 0;
                openingLine = false;
                closeCandidate = false;
                return;
            }
            switch (phase)
            {
                case Phase.Indent:
                    if (character == ' ' && indent < 3) indent++;
                    else if (character is '`' or '~' && (!inFence || character == fenceCharacter))
                    {
                        runCharacter = character;
                        runLength = 1;
                        phase = Phase.Run;
                    }
                    else phase = Phase.Plain;
                    return;
                case Phase.Run:
                    if (character == runCharacter)
                    {
                        runLength++;
                        if (!inFence && runLength == 3)
                        {
                            inFence = true;
                            openingLine = true;
                            fenceCharacter = character;
                        }
                        if (openingLine) fenceLength = runLength;
                        return;
                    }
                    phase = Phase.Rest;
                    closeCandidate = inFence && !openingLine && runLength >= fenceLength
                        && char.IsWhiteSpace(character);
                    return;
                case Phase.Rest:
                    if (closeCandidate && !char.IsWhiteSpace(character)) closeCandidate = false;
                    return;
                default:
                    return;
            }
        }
    }
}
