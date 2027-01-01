using Xunit;
using Hit = MemoryRecallSelection.Hit;

namespace Harness.Server.Tests;

/// <summary>Which places of a memory_search a reranker may fill, and how its scores fill them (MemoryRecallSelection).</summary>
public sealed class MemoryRecallSelectionTests
{
    // "p1 m1 p2?" is a list of pages and messages; "?" marks a hit without a score of its own, "=text" gives it a shared text.
    private static (string[] Names, Hit[] Hits) Parse(string list)
    {
        var words = list.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return ([.. words.Select(word => word.Split('=')[0].TrimEnd('?'))],
            [.. words.Select(word => new Hit(word[0] == 'p', !word.Split('=')[0].EndsWith('?'), word.Split('=') is [_, var text] ? text.Split('+') : [word]))]);
    }

    /// <summary>The list for `shown | others` in today's order, with scores by name; null when nobody is asked.</summary>
    private static string? Chosen(int limit, string shown, string others, Dictionary<string, double> scores)
    {
        var (names, hits) = Parse(shown + " " + others);
        var count = shown.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        var open = MemoryRecallSelection.Open(hits, count, limit);
        if (open.Length == 0) return null;
        Assert.All(open, place => Assert.True(scores.ContainsKey(names[place]), $"{names[place]} was not expected to compete"));
        Assert.Equal(scores.Count, open.Length);
        var chosen = MemoryRecallSelection.Choose(hits, count, limit, open, [.. open.Select(place => scores[names[place]])]);
        Assert.Equal(chosen.Length, chosen.Distinct().Count());
        Assert.InRange(chosen.Length, 1, limit);
        return string.Join(' ', chosen.Select(place => names[place]));
    }

    [Fact]
    public void TheFirstHalfStaysAndTheBestScoresTakeTheOtherPlaces()
    {
        Assert.Equal("m1 m2 p1 p4 m5 m3", Chosen(6, "m1 m2 p1 m3 p2 m4", "p3 m5 p4",
            new() { ["m3"] = 0.5, ["p2"] = 0.1, ["m4"] = 0.2, ["p3"] = 0.3, ["m5"] = 0.8, ["p4"] = 0.9 }));
        // An odd limit keeps the larger half, and scores below zero are as good as any.
        Assert.Equal("m1 p1 m2 p3 m3", Chosen(5, "m1 p1 m2 p2 m3", "p3", new() { ["p2"] = -9, ["m3"] = -3.5, ["p3"] = -2 }));
    }

    [Fact]
    public void EqualScoresKeepTodaysOrder() =>
        Assert.Equal("m1 m2 p1 p2", Chosen(4, "m1 m2 p1 p2", "m3 p3", new() { ["p1"] = 0.5, ["p2"] = 0.5, ["m3"] = 0.5, ["p3"] = 0.5 }));

    [Fact]
    public void AHitWithoutAScoreStaysWhereItIs()
    {
        // Just saved: in the second half, and nobody knows how near it is.
        Assert.Equal("m1 m2 p2 m4", Chosen(4, "m1 m2 m3 p2?", "m4", new() { ["m3"] = 0.1, ["m4"] = 0.9 }));
        // The list is full of them: nothing is left to choose.
        Assert.Null(Chosen(4, "m1 p1 p2? p3?", "m2 m3", []));
        // One that the search itself left out competes like the others.
        Assert.Equal("m1 m2 p2 p1", Chosen(4, "m1 m2 m3 p1", "p2?", new() { ["m3"] = 0.1, ["p1"] = 0.2, ["p2"] = 0.9 }));
    }

    [Fact]
    public void AThirdOfThePlacesIsKeptForEachSide()
    {
        // No page is in the first half: the two best pages are there although every message is better.
        Assert.Equal("m1 m2 m3 m7 p2 p1", Chosen(6, "m1 m2 m3 m4 p1 p3", "p2 m7",
            new() { ["m4"] = 0.8, ["m7"] = 0.9, ["p1"] = 0.2, ["p2"] = 0.3, ["p3"] = 0.1 }));
        Assert.Equal("p1 p2 m2", Chosen(3, "p1 p2 m1", "m2 p3", new() { ["m1"] = 0.1, ["m2"] = 0.2, ["p3"] = 0.9 }));
        // A side without so many hits leaves its places to the other.
        Assert.Equal("m1 m2 m3 m5 m6 p1", Chosen(6, "m1 m2 m3 m4 m5 p1", "m6", new() { ["m4"] = 0.1, ["m5"] = 0.9, ["p1"] = 0.05, ["m6"] = 0.8 }));
        Assert.Equal("m1 m2 m4 m3", Chosen(4, "m1 m2 m3 m4", "m5", new() { ["m3"] = 0.2, ["m4"] = 0.3, ["m5"] = 0.1 }));
    }

    [Fact]
    public void NobodyIsAskedWhenThereIsNothingToChoose()
    {
        Assert.Null(Chosen(6, "m1 p1 m2", "", []));
        Assert.Null(Chosen(4, "m1 p1 m2 p2", "", []));
        // One result is the first one.
        Assert.Null(Chosen(1, "m1", "p1 m2", []));
        // With two, the second is open, and no side has a place of its own.
        Assert.Equal("m1 m3", Chosen(2, "m1 p1", "m2 m3", new() { ["p1"] = 0.3, ["m2"] = 0.2, ["m3"] = 0.9 }));
        Assert.Null(Chosen(6, "", "", []));
    }

    [Fact]
    public void NoTextIsThereTwice()
    {
        // What repeats a text that stays does not compete; of two that share one, the better is taken.
        Assert.Equal("m1 p1 m3 p3", Chosen(4, "m1=a p1=b m2=c p2=d", "p3=e p4=a+x m3=c",
            new() { ["m2"] = 0.5, ["p2"] = 0.1, ["p3"] = 0.4, ["m3"] = 0.9 }));
        // A page with two passages repeats a message by either.
        Assert.Equal("m1 m2 p2 m3", Chosen(4, "m1 m2 m3=a p1=b", "p2=c+b", new() { ["m3"] = 0.2, ["p1"] = 0.3, ["p2"] = 0.9 }));
        // Only repetitions are left: today's list.
        Assert.Null(Chosen(2, "m1=a p1=b", "p2=a p3=a+c", []));
    }
}
