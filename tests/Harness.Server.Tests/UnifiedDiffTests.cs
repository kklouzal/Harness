using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// UnifiedDiff is a bespoke bounded diff, so these tests keep two independent oracles: a
// patch applier that must rebuild the new text from the old text and the hunks, and an LCS
// table that the line counts of a Myers diff must reach (minimality).
public sealed class UnifiedDiffTests
{
    [Fact]
    public void RandomEditsRoundTripAndAreMinimal()
    {
        var random = new Random(20261026);
        for (var trial = 0; trial < 400; trial++)
        {
            var oldLines = Enumerable.Range(0, random.Next(0, 14)).Select(_ => "l" + random.Next(0, 5)).ToList();
            var newLines = oldLines.ToList();
            for (var change = random.Next(0, 5); change > 0; change--)
            {
                var at = random.Next(0, newLines.Count + 1);
                if (random.Next(2) == 0 && at < newLines.Count) newLines.RemoveAt(at);
                else newLines.Insert(at, "n" + random.Next(0, 5));
            }
            var oldText = Join(oldLines, random.Next(2) == 0);
            var newText = Join(newLines, random.Next(2) == 0);

            var diff = UnifiedDiff.Create(oldText, newText, null);

            Assert.False(diff.Truncated);
            Assert.Equal(newText, Apply(oldText, diff.Text));
            var oldUnits = Units(oldText);
            var newUnits = Units(newText);
            Assert.Equal(oldUnits.Count + newUnits.Count - 2 * Lcs(oldUnits, newUnits), diff.Added + diff.Removed);
        }
    }

    [Fact]
    public void TrackedReplacementsRoundTripIncludingAdjacentAndLineStartInsertions()
    {
        var oldText = string.Concat(Enumerable.Range(1, 40).Select(index => $"row {index}\n"));
        var tracker = new UnifiedDiff.Tracker(oldText.Length);
        var text = oldText;
        // An insertion exactly at a line start, a replacement in the middle of a line and two
        // adjacent replacements far below; each is in the then-current coordinates.
        foreach (var (find, replacement) in new[] { ("row 5\n", "new\nrow 5\n"), ("w 20", "W 20"), ("row 33\nrow 34\n", "x\n") })
        {
            var at = text.IndexOf(find, StringComparison.Ordinal);
            tracker.Replace([(at, at + find.Length, replacement.Length)]);
            text = string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + find.Length));
        }

        var diff = UnifiedDiff.Create(oldText, text, tracker.Changes());

        Assert.Equal(text, Apply(oldText, diff.Text));
        Assert.Equal((3, 3), (diff.Added, diff.Removed));
        Assert.Equal(3, diff.Text.Split('\n').Count(line => line.StartsWith("@@", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReplaceAllBeyondTheTrackingBoundStillProducesACorrectDiff()
    {
        var oldText = string.Concat(Enumerable.Repeat("a b\n", UnifiedDiff.Tracker.MaxTrackedReplacements + 1));
        var tracker = new UnifiedDiff.Tracker(oldText.Length);
        Assert.False(tracker.CanTrack(UnifiedDiff.Tracker.MaxTrackedReplacements + 1));
        tracker.Abandon();
        Assert.Null(tracker.Changes());
        var newText = oldText.Replace("a", "c", StringComparison.Ordinal);

        var diff = UnifiedDiff.Create(oldText, newText, tracker.Changes());

        Assert.True(diff.Truncated);
        Assert.Equal((UnifiedDiff.Tracker.MaxTrackedReplacements + 1, UnifiedDiff.Tracker.MaxTrackedReplacements + 1),
            (diff.Added, diff.Removed));
        Assert.True(Encoding.UTF8.GetByteCount(diff.Text) <= UnifiedDiff.MaxBytes);
        Assert.EndsWith($"; +{diff.Added} -{diff.Removed} lines in total]\n", diff.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TruncationKeepsWholeLinesWithinTheByteBoundAndReportsCounts()
    {
        var oldText = string.Concat(Enumerable.Range(0, 2_000).Select(index => $"old line {index}\n"));
        var newText = string.Concat(Enumerable.Range(0, 2_000).Select(index => $"new line {index}\n"));

        var diff = UnifiedDiff.Create(oldText, newText, null);

        Assert.True(diff.Truncated);
        Assert.Equal((2_000, 2_000), (diff.Added, diff.Removed));
        Assert.True(Encoding.UTF8.GetByteCount(diff.Text) <= UnifiedDiff.MaxBytes);
        var lines = diff.Text.Split('\n');
        Assert.StartsWith("[diff truncated after ", lines[^2], StringComparison.Ordinal);
        Assert.All(lines[1..^2], line => Assert.Matches("^[-+ ](old|new) line [0-9]+$", line));
    }

    [Fact]
    public void MissingFinalNewlineIsMarkedAndLongLinesAreClipped()
    {
        var diff = UnifiedDiff.Create("a\nb", "a\nb\n", null);
        Assert.Equal("@@ -1,2 +1,2 @@\n a\n-b\n\\ No newline at end of file\n+b\n", diff.Text);
        Assert.Equal("a\nb\n", Apply("a\nb", diff.Text));

        var longLine = new string('x', UnifiedDiff.MaxLineCharacters + 50);
        var clipped = UnifiedDiff.Create("", longLine + "\n", null);
        Assert.Equal($"@@ -0,0 +1,1 @@\n+{new string('x', UnifiedDiff.MaxLineCharacters)}…\n", clipped.Text);
    }

    [Fact]
    public void RegionsBeyondTheMyersBoundsAreReportedAsOneReplacedBlock()
    {
        var oldText = string.Concat(Enumerable.Range(0, UnifiedDiff.MaxMyersDistance + 10).Select(index => $"{index}\n"));
        var newText = "only\n";

        var diff = UnifiedDiff.Create(oldText, newText, null);

        Assert.Equal((1, UnifiedDiff.MaxMyersDistance + 10), (diff.Added, diff.Removed));
    }

    private static string Join(List<string> lines, bool finalNewline) =>
        lines.Count == 0 ? "" : string.Join('\n', lines) + (finalNewline ? "\n" : "");

    private static List<string> Units(string text)
    {
        var units = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;
            units.Add(text[start..end]);
            start = end;
        }
        return units;
    }

    private static int Lcs(List<string> left, List<string> right)
    {
        var table = new int[left.Count + 1, right.Count + 1];
        for (var row = 1; row <= left.Count; row++)
            for (var column = 1; column <= right.Count; column++)
                table[row, column] = left[row - 1] == right[column - 1]
                    ? table[row - 1, column - 1] + 1
                    : Math.Max(table[row - 1, column], table[row, column - 1]);
        return table[left.Count, right.Count];
    }

    // Applies hunks-only unified diff text, checking every context and removed line.
    private static string Apply(string oldText, string diff)
    {
        var oldUnits = Units(oldText);
        var result = new StringBuilder();
        var consumed = 0;
        var lines = diff.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0) continue;
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var oldPart = line.Split(' ')[1][1..].Split(',');
                var start = int.Parse(oldPart[0], System.Globalization.CultureInfo.InvariantCulture);
                var count = int.Parse(oldPart[1], System.Globalization.CultureInfo.InvariantCulture);
                var first = count == 0 ? start : start - 1;
                while (consumed < first) result.Append(oldUnits[consumed++]);
                continue;
            }
            var noNewline = index + 1 < lines.Length && lines[index + 1] == "\\ No newline at end of file";
            var unit = line[1..] + (noNewline ? "" : "\n");
            switch (line[0])
            {
                case ' ':
                    Assert.Equal(oldUnits[consumed], unit);
                    result.Append(oldUnits[consumed++]);
                    break;
                case '-':
                    Assert.Equal(oldUnits[consumed++], unit);
                    break;
                case '+':
                    result.Append(unit);
                    break;
                case '\\':
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected diff line {line}");
            }
        }
        while (consumed < oldUnits.Count) result.Append(oldUnits[consumed++]);
        return result.ToString();
    }
}
