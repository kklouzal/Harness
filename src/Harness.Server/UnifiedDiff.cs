using System.Globalization;
using System.Text;

// Bounded line diff for file_edit and replacing file_create results. Callers that know
// which spans changed pass them, so only the lines around each change are compared;
// otherwise the whole texts form one region. Within a region common leading/trailing lines
// are trimmed and the rest is compared with Myers' O(ND) algorithm, bounded by
// MaxMyersLines and MaxMyersDistance; a region beyond those bounds is reported as one
// replaced block, which is a correct but not necessarily minimal diff. Added/Removed count
// the lines of the diff produced, also when its text is truncated.
internal static class UnifiedDiff
{
    internal const int ContextLines = 3;
    internal const int MaxBytes = 8_192;
    internal const int MaxLineCharacters = 400;
    internal const int MaxMyersLines = 20_000;
    internal const int MaxMyersDistance = 512;
    private const int TruncationReserveBytes = 160;

    internal sealed record Result(string Text, int Added, int Removed, bool Truncated);

    // Old[OldStart, OldEnd) became New[NewStart, NewEnd). Sorted and disjoint on both sides;
    // text between consecutive changes is identical in Old and New.
    internal readonly record struct Change(int OldStart, int OldEnd, int NewStart, int NewEnd);

    // Follows sequential replacements on a text (in each step's current coordinates) so the
    // final diff compares only changed spans. It stops tracking after MaxTrackedReplacements;
    // Changes is then null and the whole texts are compared as one region.
    internal sealed class Tracker(int originalLength)
    {
        internal const int MaxTrackedReplacements = 10_000;

        private List<Piece>? _pieces = originalLength == 0 ? [] : [new(true, 0, originalLength)];
        private int _replacements;

        private readonly record struct Piece(bool Original, int Start, int Length);

        internal bool CanTrack(int replacements) =>
            _pieces is not null && _replacements + replacements <= MaxTrackedReplacements;

        internal void Abandon() => _pieces = null;

        // Sorted, disjoint replacements of [Start, End) by Length new characters.
        internal void Replace(IReadOnlyList<(int Start, int End, int Length)> replacements)
        {
            if (!CanTrack(replacements.Count))
            {
                Abandon();
                return;
            }
            _replacements += replacements.Count;
            var result = new List<Piece>(_pieces!.Count + 2 * replacements.Count);
            var next = 0;
            var inserted = false;
            var position = 0;
            foreach (var piece in _pieces)
            {
                var pieceEnd = position + piece.Length;
                var cursor = position;
                while (cursor < pieceEnd)
                {
                    if (next < replacements.Count && replacements[next].Start < pieceEnd)
                    {
                        var replacement = replacements[next];
                        if (replacement.Start > cursor)
                        {
                            Add(result, Slice(piece, cursor - position, replacement.Start - cursor));
                            cursor = replacement.Start;
                        }
                        if (!inserted)
                        {
                            Add(result, new(false, 0, replacement.Length));
                            inserted = true;
                        }
                        cursor = Math.Max(cursor, Math.Min(replacement.End, pieceEnd));
                        if (replacement.End > pieceEnd) break;
                        next++;
                        inserted = false;
                    }
                    else
                    {
                        Add(result, Slice(piece, cursor - position, pieceEnd - cursor));
                        cursor = pieceEnd;
                    }
                }
                position = pieceEnd;
            }
            _pieces = result;
        }

        internal IReadOnlyList<Change>? Changes()
        {
            if (_pieces is null) return null;
            var changes = new List<Change>();
            var original = 0;
            var current = 0;
            int? insertedFrom = null;
            foreach (var piece in _pieces)
            {
                if (piece.Original)
                {
                    if (piece.Start != original || insertedFrom is not null)
                        changes.Add(new(original, piece.Start, insertedFrom ?? current, current));
                    insertedFrom = null;
                    original = piece.Start + piece.Length;
                }
                else insertedFrom ??= current;
                current += piece.Length;
            }
            if (original != originalLength || insertedFrom is not null)
                changes.Add(new(original, originalLength, insertedFrom ?? current, current));
            return changes;
        }

        private static Piece Slice(Piece piece, int offset, int length) =>
            piece.Original ? new(true, piece.Start + offset, length) : new(false, 0, length);

        private static void Add(List<Piece> pieces, Piece piece)
        {
            if (piece.Length == 0) return;
            if (pieces.Count > 0)
            {
                var last = pieces[^1];
                if (!last.Original && !piece.Original)
                {
                    pieces[^1] = last with { Length = last.Length + piece.Length };
                    return;
                }
                if (last.Original && piece.Original && last.Start + last.Length == piece.Start)
                {
                    pieces[^1] = last with { Length = last.Length + piece.Length };
                    return;
                }
            }
            pieces.Add(piece);
        }
    }

    private enum Kind
    {
        Equal,
        Delete,
        Insert
    }

    private readonly record struct Run(Kind Kind, int Old, int New, int Count);

    private sealed record Region(int OldStart, int OldEnd, int NewStart, int NewEnd);

    internal static Result Create(string oldText, string newText, IReadOnlyList<Change>? changes)
    {
        changes ??= [new(0, oldText.Length, 0, newText.Length)];
        var renderer = new Renderer(oldText, newText);
        var oldLine = 1;
        var newLine = 1;
        var oldCounted = 0;
        var newCounted = 0;
        foreach (var region in Regions(oldText, newText, changes))
        {
            oldLine += oldText.AsSpan(oldCounted, region.OldStart - oldCounted).Count('\n');
            newLine += newText.AsSpan(newCounted, region.NewStart - newCounted).Count('\n');
            oldCounted = region.OldStart;
            newCounted = region.NewStart;
            var oldStarts = LineStarts(oldText, region.OldStart, region.OldEnd);
            var newStarts = LineStarts(newText, region.NewStart, region.NewEnd);
            renderer.Add(oldStarts, newStarts, oldLine, newLine, Compare(oldText, oldStarts, newText, newStarts));
        }
        return renderer.Finish();
    }

    // Each change widened to whole lines plus context; overlapping or touching regions merge.
    private static List<Region> Regions(string oldText, string newText, IReadOnlyList<Change> changes)
    {
        var regions = new List<Region>(changes.Count);
        foreach (var change in changes)
        {
            var region = new Region(
                LineStartBefore(oldText, change.OldStart, ContextLines),
                LineEndAfter(oldText, change.OldEnd, ContextLines),
                LineStartBefore(newText, change.NewStart, ContextLines),
                LineEndAfter(newText, change.NewEnd, ContextLines));
            if (regions.Count > 0 && regions[^1].OldEnd >= region.OldStart)
            {
                var previous = regions[^1];
                regions[^1] = new(previous.OldStart, Math.Max(previous.OldEnd, region.OldEnd),
                    previous.NewStart, Math.Max(previous.NewEnd, region.NewEnd));
            }
            else regions.Add(region);
        }
        return regions;
    }

    private static int LineStartBefore(string text, int position, int extraLines)
    {
        var start = position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;
        for (var line = 0; line < extraLines && start > 0; line++)
            start = start == 1 ? 0 : text.LastIndexOf('\n', start - 2) + 1;
        return start;
    }

    // Text before a change start and after a change end is identical on both sides, so
    // widening by scanning only that text keeps the two sides of a region aligned (a change
    // ending exactly at a line start gains that line as context on both sides).
    private static int LineEndAfter(string text, int end, int extraLines)
    {
        var position = NextLineStart(text, end);
        for (var line = 0; line < extraLines && position < text.Length; line++)
            position = NextLineStart(text, position);
        return position;
    }

    private static int NextLineStart(string text, int position)
    {
        if (position >= text.Length) return text.Length;
        var newline = text.IndexOf('\n', position);
        return newline < 0 ? text.Length : newline + 1;
    }

    // Line i spans [starts[i], starts[i + 1]) and includes its '\n'.
    private static int[] LineStarts(string text, int start, int end)
    {
        var starts = new List<int> { start };
        for (var index = start; index < end;)
        {
            var newline = text.IndexOf('\n', index, end - index);
            if (newline < 0) break;
            index = newline + 1;
            if (index < end) starts.Add(index);
        }
        if (start == end) return [start];
        starts.Add(end);
        return starts.ToArray();
    }

    private static List<Run> Compare(string oldText, int[] oldStarts, string newText, int[] newStarts)
    {
        var oldCount = oldStarts.Length - 1;
        var newCount = newStarts.Length - 1;
        var oldHashes = Hashes(oldText, oldStarts);
        var newHashes = Hashes(newText, newStarts);
        bool Same(int oldIndex, int newIndex) =>
            oldHashes[oldIndex] == newHashes[newIndex]
            && Line(oldText, oldStarts, oldIndex).SequenceEqual(Line(newText, newStarts, newIndex));

        var prefix = 0;
        while (prefix < oldCount && prefix < newCount && Same(prefix, prefix)) prefix++;
        var suffix = 0;
        while (suffix < oldCount - prefix && suffix < newCount - prefix
               && Same(oldCount - 1 - suffix, newCount - 1 - suffix)) suffix++;

        var runs = new List<Run>();
        Append(runs, Kind.Equal, 0, 0, prefix);
        var middleOld = oldCount - prefix - suffix;
        var middleNew = newCount - prefix - suffix;
        var middle = middleOld + middleNew <= MaxMyersLines && Math.Abs(middleOld - middleNew) <= MaxMyersDistance
            ? Myers(prefix, middleOld, prefix, middleNew, Same)
            : null;
        if (middle is null)
        {
            Append(runs, Kind.Delete, prefix, prefix, middleOld);
            Append(runs, Kind.Insert, prefix + middleOld, prefix, middleNew);
        }
        else foreach (var run in middle) Append(runs, run.Kind, run.Old, run.New, run.Count);
        Append(runs, Kind.Equal, oldCount - suffix, newCount - suffix, suffix);
        return runs;
    }

    private static void Append(List<Run> runs, Kind kind, int oldIndex, int newIndex, int count)
    {
        if (count == 0) return;
        if (runs.Count > 0 && runs[^1].Kind == kind
            && runs[^1].Old + (kind == Kind.Insert ? 0 : runs[^1].Count) == oldIndex
            && runs[^1].New + (kind == Kind.Delete ? 0 : runs[^1].Count) == newIndex)
            runs[^1] = runs[^1] with { Count = runs[^1].Count + count };
        else runs.Add(new(kind, oldIndex, newIndex, count));
    }

    private static int[] Hashes(string text, int[] starts)
    {
        var hashes = new int[starts.Length - 1];
        for (var index = 0; index < hashes.Length; index++)
            hashes[index] = string.GetHashCode(Line(text, starts, index), StringComparison.Ordinal);
        return hashes;
    }

    private static ReadOnlySpan<char> Line(string text, int[] starts, int index) =>
        text.AsSpan(starts[index], starts[index + 1] - starts[index]);

    // Greedy forward Myers with a saved frontier per distance; null when the edit distance
    // exceeds MaxMyersDistance.
    private static List<Run>? Myers(int oldStart, int oldCount, int newStart, int newCount, Func<int, int, bool> same)
    {
        var maximum = Math.Min(oldCount + newCount, MaxMyersDistance);
        var offset = maximum + 1;
        var frontier = new int[2 * maximum + 3];
        var trace = new List<int[]>();
        for (var distance = 0; distance <= maximum; distance++)
        {
            trace.Add((int[])frontier.Clone());
            for (var diagonal = -distance; diagonal <= distance; diagonal += 2)
            {
                var x = diagonal == -distance
                        || (diagonal != distance && frontier[offset + diagonal - 1] < frontier[offset + diagonal + 1])
                    ? frontier[offset + diagonal + 1]
                    : frontier[offset + diagonal - 1] + 1;
                var y = x - diagonal;
                while (x < oldCount && y < newCount && same(oldStart + x, newStart + y))
                {
                    x++;
                    y++;
                }
                frontier[offset + diagonal] = x;
                if (x >= oldCount && y >= newCount)
                    return Backtrack(trace, offset, oldStart, oldCount, newStart, newCount, distance, diagonal);
            }
        }
        return null;
    }

    private static List<Run> Backtrack(
        List<int[]> trace, int offset, int oldStart, int oldCount, int newStart, int newCount,
        int distance, int diagonal)
    {
        var reversed = new List<Run>();
        var x = oldCount;
        var y = newCount;
        for (var step = distance; step > 0; step--)
        {
            var frontier = trace[step];
            var previousDiagonal = diagonal == -step
                                   || (diagonal != step && frontier[offset + diagonal - 1] < frontier[offset + diagonal + 1])
                ? diagonal + 1
                : diagonal - 1;
            var previousX = frontier[offset + previousDiagonal];
            var previousY = previousX - previousDiagonal;
            var snakeStartX = previousDiagonal == diagonal + 1 ? previousX : previousX + 1;
            var snake = x - snakeStartX;
            if (snake > 0) reversed.Add(new(Kind.Equal, oldStart + snakeStartX, newStart + (y - snake), snake));
            reversed.Add(previousDiagonal == diagonal + 1
                ? new(Kind.Insert, oldStart + previousX, newStart + previousY, 1)
                : new(Kind.Delete, oldStart + previousX, newStart + previousY, 1));
            x = previousX;
            y = previousY;
            diagonal = previousDiagonal;
        }
        if (x > 0) reversed.Add(new(Kind.Equal, oldStart, newStart, x));
        reversed.Reverse();
        return reversed;
    }

    private sealed class Renderer(string oldText, string newText)
    {
        private readonly StringBuilder _text = new();
        private int _bytes;
        private int _shownLines;
        private bool _truncated;
        private int _added;
        private int _removed;

        internal void Add(int[] oldStarts, int[] newStarts, int oldLine, int newLine, List<Run> runs)
        {
            foreach (var run in runs)
            {
                if (run.Kind == Kind.Insert) _added += run.Count;
                else if (run.Kind == Kind.Delete) _removed += run.Count;
            }
            var hunk = new List<Run>();
            for (var index = 0; index < runs.Count; index++)
            {
                var run = runs[index];
                if (run.Kind != Kind.Equal)
                {
                    hunk.Add(run);
                    continue;
                }
                var first = index == 0;
                var last = index == runs.Count - 1;
                if (first)
                {
                    var keep = Math.Min(ContextLines, run.Count);
                    hunk.Add(new(Kind.Equal, run.Old + run.Count - keep, run.New + run.Count - keep, keep));
                }
                else if (last || run.Count > 2 * ContextLines)
                {
                    hunk.Add(run with { Count = Math.Min(ContextLines, run.Count) });
                    Emit(hunk, oldStarts, newStarts, oldLine, newLine);
                    hunk.Clear();
                    if (!last)
                    {
                        var skip = run.Count - ContextLines;
                        hunk.Add(new(Kind.Equal, run.Old + skip, run.New + skip, ContextLines));
                    }
                }
                else hunk.Add(run);
            }
            Emit(hunk, oldStarts, newStarts, oldLine, newLine);
        }

        internal Result Finish()
        {
            if (_truncated)
                _text.Append(CultureInfo.InvariantCulture,
                    $"[diff truncated after {_shownLines} lines; +{_added} -{_removed} lines in total]\n");
            return new(_text.ToString(), _added, _removed, _truncated);
        }

        private void Emit(List<Run> hunk, int[] oldStarts, int[] newStarts, int oldLine, int newLine)
        {
            if (_truncated || !hunk.Any(run => run.Kind != Kind.Equal)) return;
            var oldFirst = hunk[0].Old;
            var newFirst = hunk[0].New;
            var oldSize = hunk.Where(run => run.Kind != Kind.Insert).Sum(run => run.Count);
            var newSize = hunk.Where(run => run.Kind != Kind.Delete).Sum(run => run.Count);
            var header = string.Create(CultureInfo.InvariantCulture,
                $"@@ -{oldLine + oldFirst - (oldSize == 0 ? 1 : 0)},{oldSize} +{newLine + newFirst - (newSize == 0 ? 1 : 0)},{newSize} @@\n");
            if (!TryAppend(header)) return;
            foreach (var run in hunk)
            {
                for (var offset = 0; offset < run.Count; offset++)
                {
                    var (source, starts, index, marker) = run.Kind switch
                    {
                        Kind.Insert => (newText, newStarts, run.New + offset, '+'),
                        Kind.Delete => (oldText, oldStarts, run.Old + offset, '-'),
                        _ => (oldText, oldStarts, run.Old + offset, ' ')
                    };
                    var line = Line(source, starts, index);
                    var terminated = line.Length > 0 && line[^1] == '\n';
                    var body = terminated ? line[..^1] : line;
                    var rendered = marker + Clip(body) + "\n" + (terminated ? "" : "\\ No newline at end of file\n");
                    if (!TryAppend(rendered)) return;
                }
            }
        }

        private bool TryAppend(string value)
        {
            var bytes = Encoding.UTF8.GetByteCount(value);
            if (_bytes + bytes > MaxBytes - TruncationReserveBytes)
            {
                _truncated = true;
                return false;
            }
            _text.Append(value);
            _bytes += bytes;
            _shownLines++;
            return true;
        }

        private static string Clip(ReadOnlySpan<char> line)
        {
            var runes = 0;
            var index = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                if (runes == MaxLineCharacters) return string.Concat(line[..index], "…");
                runes++;
                index += rune.Utf16SequenceLength;
            }
            return line.ToString();
        }
    }
}
