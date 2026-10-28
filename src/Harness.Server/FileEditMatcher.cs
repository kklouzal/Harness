using System.Collections;
using System.Text;

// Locates file_edit's old_text. The exact ordinal match is tried first; only when it finds
// nothing are progressively looser views tried, each including the previous one's
// normalization:
//   line_endings         CRLF and LF compare equal;
//   typographic          also curly quotes, Unicode dashes/minus, NBSP and other Unicode
//                        spaces compare as their ASCII forms, and '…' as "...";
//   trailing_whitespace  also spaces/tabs at the end of each line are ignored.
// Every tier must find exactly one match. An ambiguous tier ends the search: a looser tier
// could only find more candidates, so it never picks one. A view match is mapped back to
// exact offsets in the original text, so bytes outside the match (BOM, other line endings,
// the final newline) are never rewritten. docs/execution.md states the contract.
internal static class FileEditMatcher
{
    internal enum Tier
    {
        Exact,
        LineEndings,
        Typographic,
        TrailingWhitespace
    }

    internal enum Outcome
    {
        Unique,
        Ambiguous,
        Missing
    }

    internal const int MaxCountedMatches = 100;
    internal const int MaxListedLines = 5;

    // Start/End are original offsets for Unique. Count (capped at MaxCountedMatches) and
    // Lines (1-based, at most MaxListedLines) describe the candidates at Tier for Ambiguous.
    // Listed counts the candidates the Lines entries account for.
    internal sealed record Match(
        Outcome Outcome,
        Tier Tier,
        int Start,
        int End,
        int Count,
        IReadOnlyList<int> Lines,
        int Listed);

    internal static string Name(Tier tier) => tier switch
    {
        Tier.Exact => "exact",
        Tier.LineEndings => "line_endings",
        Tier.Typographic => "typographic",
        _ => "trailing_whitespace"
    };

    internal static string Description(Tier tier) => tier switch
    {
        Tier.Exact => "exactly",
        Tier.LineEndings => "when CRLF and LF line endings are treated as equal",
        Tier.Typographic => "when line endings and typographic quotes, dashes, spaces and ellipses are normalized",
        _ => "when line endings, typographic characters and trailing whitespace are ignored"
    };

    internal static Match Find(string text, string oldText, CancellationToken cancellationToken = default)
    {
        var exact = Candidates(text, oldText, null, false, cancellationToken);
        if (exact.Count == 1)
            return new(Outcome.Unique, Tier.Exact, exact.First, exact.First + oldText.Length, 1, exact.Lines, 1);
        if (exact.Count > 1) return new(Outcome.Ambiguous, Tier.Exact, 0, 0, exact.Count, exact.Lines, exact.Listed);

        foreach (var tier in new[] { Tier.LineEndings, Tier.Typographic, Tier.TrailingWhitespace })
        {
            // A tier whose normalization changes neither text repeats the previous tier's empty
            // search, so its views (up to three copies of a 16 MiB file) are never built.
            if (!Affects(text, tier) && !Affects(oldText, tier)) continue;
            var textView = View.Create(text, tier);
            var oldView = View.Create(oldText, tier);
            if (oldView.Text.Length == 0) continue;

            // When old_text's last line lost trailing whitespace, the match must end a line too:
            // otherwise "foo  " could replace the "foo" in "foo bar".
            var endAtLineEnd = tier == Tier.TrailingWhitespace
                && oldText.Length > 0 && IsHorizontalSpace(View.MapTypographic(oldText[^1]));
            var found = Candidates(textView.Text, oldView.Text, textView, endAtLineEnd, cancellationToken);
            if (found.Count > 1) return new(Outcome.Ambiguous, tier, 0, 0, found.Count, found.Lines, found.Listed);
            if (found.Count == 0) continue;
            var (start, end) = textView.MapToOriginal(text, found.First, found.First + oldView.Text.Length);
            if (endAtLineEnd)
                while (end < text.Length && IsHorizontalSpace(View.MapTypographic(text[end]))) end++;
            return new(Outcome.Unique, tier, start, end, 1, found.Lines, 1);
        }
        return new(Outcome.Missing, Tier.Exact, 0, 0, 0, [], 0);
    }

    // new_text for a match: as given, except that when the matched lines use one line ending
    // and old_text used the other (or both), new_text's line breaks take the file's ending.
    internal static string Replacement(string text, Match match, string oldText, string newText)
    {
        if (match.Tier == Tier.Exact) return newText;
        var region = Style(text.AsSpan(match.Start, match.End - match.Start));
        if (region is not (LineStyle.Lf or LineStyle.CrLf) || Style(oldText) is LineStyle.None || Style(oldText) == region)
            return newText;
        var lf = newText.Replace("\r\n", "\n", StringComparison.Ordinal);
        return region == LineStyle.CrLf ? lf.Replace("\n", "\r\n", StringComparison.Ordinal) : lf;
    }

    // Exact ordinal, non-overlapping occurrences from the start, as replace_all replaces them.
    internal static int CountExactOccurrences(string text, string oldText)
    {
        var count = 0;
        var offset = 0;
        while (offset <= text.Length - oldText.Length)
        {
            var at = text.IndexOf(oldText, offset, StringComparison.Ordinal);
            if (at < 0) break;
            count++;
            offset = at + oldText.Length;
        }
        return count;
    }

    private enum LineStyle
    {
        None,
        Lf,
        CrLf,
        Mixed
    }

    private static LineStyle Style(ReadOnlySpan<char> value)
    {
        var crlf = 0;
        var lf = 0;
        for (var index = value.IndexOf('\n'); index >= 0;)
        {
            if (index > 0 && value[index - 1] == '\r') crlf++;
            else lf++;
            var next = value[(index + 1)..].IndexOf('\n');
            index = next < 0 ? -1 : index + 1 + next;
        }
        return (crlf, lf) switch
        {
            (0, 0) => LineStyle.None,
            (_, 0) => LineStyle.CrLf,
            (0, _) => LineStyle.Lf,
            _ => LineStyle.Mixed
        };
    }

    private readonly record struct CandidateSet(int Count, int First, IReadOnlyList<int> Lines, int Listed);

    // Overlapping candidates, as an exact unique match requires: "aa" occurs twice in "aaa".
    // A match that must end a line is searched with its line break (and once at the end of the
    // text), so IndexOf never returns a candidate that is then rejected for its end: rejecting
    // candidates one by one costs O(text × old_text) work that the match cap does not bound.
    private static CandidateSet Candidates(string text, string needle, View? view, bool endAtLineEnd,
        CancellationToken cancellationToken)
    {
        if (view is not null) return ViewCandidates(text, needle, view, endAtLineEnd, cancellationToken);
        var count = 0;
        var listed = 0;
        var first = -1;
        var lines = new List<int>(MaxListedLines);
        var line = 1;
        var lineOffset = 0;
        var offset = 0;
        var search = endAtLineEnd ? needle + "\n" : needle;
        var atEnd = endAtLineEnd && text.EndsWith(needle, StringComparison.Ordinal) ? text.Length - needle.Length : -1;
        while (count < MaxCountedMatches && offset <= text.Length - needle.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var at = offset <= text.Length - search.Length ? text.IndexOf(search, offset, StringComparison.Ordinal) : -1;
            if (at < 0)
            {
                // The only remaining candidate of a line-ending match is the one ending the text.
                if (atEnd < offset) break;
                at = atEnd;
            }
            offset = at + 1;
            var end = at + needle.Length;
            if (view is not null && !view.IsBoundary(at, end)) continue;
            count++;
            if (first < 0) first = at;
            if (lines.Count < MaxListedLines)
            {
                line += text.AsSpan(lineOffset, at - lineOffset).Count('\n');
                lineOffset = at;
                if (lines.Count == 0 || lines[^1] != line) lines.Add(line);
                listed = count;
            }
        }
        return new(count, first, lines, listed);
    }

    // A view match must start and end on group boundaries, so an occurrence of the needle can be
    // rejected; when nearly every position is an occurrence (a run of "…" against a run of "."),
    // re-searching after each rejection costs O(text × needle). Knuth-Morris-Pratt enumerates
    // every occurrence, overlapping ones included, in O(text + needle) instead.
    private static CandidateSet ViewCandidates(string text, string needle, View view, bool endAtLineEnd,
        CancellationToken cancellationToken)
    {
        var count = 0;
        var listed = 0;
        var first = -1;
        var lines = new List<int>(MaxListedLines);
        var line = 1;
        var lineOffset = 0;
        var failure = new int[needle.Length];
        for (int index = 1, matched = 0; index < needle.Length; index++)
        {
            while (matched > 0 && needle[index] != needle[matched]) matched = failure[matched - 1];
            if (needle[index] == needle[matched]) matched++;
            failure[index] = matched;
        }
        for (int index = 0, matched = 0; index < text.Length && count < MaxCountedMatches; index++)
        {
            if ((index & 0xffff) == 0) cancellationToken.ThrowIfCancellationRequested();
            while (matched > 0 && text[index] != needle[matched]) matched = failure[matched - 1];
            if (text[index] == needle[matched]) matched++;
            if (matched < needle.Length) continue;
            matched = failure[matched - 1];
            var end = index + 1;
            var at = end - needle.Length;
            if (endAtLineEnd && end < text.Length && text[end] != '\n' || !view.IsBoundary(at, end)) continue;
            count++;
            if (first < 0) first = at;
            if (lines.Count < MaxListedLines)
            {
                line += text.AsSpan(lineOffset, at - lineOffset).Count('\n');
                lineOffset = at;
                if (lines.Count == 0 || lines[^1] != line) lines.Add(line);
                listed = count;
            }
        }
        return new(count, first, lines, listed);
    }

    internal static bool IsHorizontalSpace(char value) => value is ' ' or '\t';

    private static readonly System.Buffers.SearchValues<char> TypographicCharacters = System.Buffers.SearchValues.Create(
        "\u2018\u2019\u201A\u201B\u201C\u201D\u201E\u201F\u2010\u2011\u2012\u2013\u2014\u2015\u2212" +
        "\u00A0\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u202F\u205F\u3000\u2026");

    // Whether the tier's own normalization changes value (each tier includes the previous ones,
    // whose effects were already searched).
    private static bool Affects(string value, Tier tier)
    {
        switch (tier)
        {
            case Tier.LineEndings:
                return value.Contains("\r\n", StringComparison.Ordinal);
            case Tier.Typographic:
                return value.AsSpan().IndexOfAny(TypographicCharacters) >= 0;
            default:
                if (value.Length > 0 && IsHorizontalSpace(View.MapTypographic(value[^1]))) return true;
                for (var newline = value.IndexOf('\n'); newline >= 0; newline = value.IndexOf('\n', newline + 1))
                {
                    if (newline == 0) continue;
                    var before = newline - 1;
                    if (value[before] == '\r' && before > 0) before--;
                    if (IsHorizontalSpace(View.MapTypographic(value[before]))) return true;
                }
                return false;
        }
    }

    // A normalized copy of a text. Each original group (one character, or CRLF) yields zero,
    // one or three view characters; Continuations marks view positions inside a group's
    // output, which a match may not start or end within.
    private sealed class View
    {
        private readonly Tier _tier;
        private readonly BitArray? _continuations;

        private View(string text, Tier tier, BitArray? continuations)
        {
            Text = text;
            _tier = tier;
            _continuations = continuations;
        }

        internal string Text { get; }

        internal static View Create(string text, Tier tier)
        {
            var builder = new StringBuilder(text.Length);
            BitArray? continuations = null;
            var walker = new Walker(text, tier);
            while (walker.MoveNext())
            {
                if (walker.Count == 3)
                {
                    continuations ??= new BitArray(text.Length * 3 + 1);
                    continuations[builder.Length + 1] = true;
                    continuations[builder.Length + 2] = true;
                }
                builder.Append(walker.Character, walker.Count);
            }
            return new(builder.ToString(), tier, continuations);
        }

        internal bool IsBoundary(int start, int end) =>
            _continuations is null || (!_continuations[start] && (end >= Text.Length || !_continuations[end]));

        internal (int Start, int End) MapToOriginal(string original, int start, int end)
        {
            var walker = new Walker(original, _tier);
            var position = 0;
            var originalStart = -1;
            while (walker.MoveNext())
            {
                if (walker.Count == 0) continue;
                if (originalStart < 0 && position == start) originalStart = walker.Start;
                position += walker.Count;
                if (position == end) return (originalStart, walker.End);
            }
            throw new InvalidOperationException("A view match did not map to original text.");
        }

        internal static char MapTypographic(char value) => value switch
        {
            '‘' or '’' or '‚' or '‛' => '\'',
            '“' or '”' or '„' or '‟' => '"',
            '‐' or '‑' or '‒' or '–' or '—' or '―' or '−' => '-',
            ' ' or (>= ' ' and <= ' ') or ' ' or ' ' or '　' => ' ',
            _ => value
        };

        private ref struct Walker(string text, Tier tier)
        {
            private int _index;
            // Characters before this index are known not to start a trailing whitespace run.
            private int _plainUntil;

            internal int Start { get; private set; }
            internal int End { get; private set; }
            internal char Character { get; private set; }
            internal int Count { get; private set; }

            internal bool MoveNext()
            {
                if (_index >= text.Length) return false;
                Start = _index;
                var value = text[_index];
                if (value == '\r' && _index + 1 < text.Length && text[_index + 1] == '\n')
                    return Emit('\n', 1, 2);
                var mapped = tier >= Tier.Typographic ? MapTypographic(value) : value;
                if (tier >= Tier.TrailingWhitespace && _index >= _plainUntil && IsHorizontalSpace(mapped))
                {
                    var run = _index;
                    while (run < text.Length && IsHorizontalSpace(MapTypographic(text[run]))) run++;
                    if (run == text.Length || text[run] == '\n'
                        || (text[run] == '\r' && run + 1 < text.Length && text[run + 1] == '\n'))
                        return Emit(' ', 0, run - _index);
                    _plainUntil = run;
                }
                if (tier >= Tier.Typographic && value == '…') return Emit('.', 3, 1);
                return Emit(mapped, 1, 1);
            }

            private bool Emit(char character, int count, int length)
            {
                Character = character;
                Count = count;
                End = _index + length;
                _index = End;
                return true;
            }
        }
    }
}
