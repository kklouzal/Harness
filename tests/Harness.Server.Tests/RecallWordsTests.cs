using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RecallWordsTests
{
    private static string[] Terms(string query) => [.. RecallWords.Parse(query).Terms.Select(term => term.Text)];

    [Fact]
    public void AQueryIsItsContentWordsAndItsNamesAsWritten()
    {
        Assert.Equal(["fuse", "greenhouse", "pump"], Terms("What was the fuse for the greenhouse pump?"));
        // A name stays whole beside its words; the numbers of an address or a version are nothing on their own.
        Assert.Equal(["docker-compose.yml", "docker", "compose", "yml"], Terms("(docker-compose.yml)?"));
        Assert.Equal(["192.0.2.18"], Terms("192.0.2.18."));
        Assert.Equal(["/etc/hosts", "etc", "hosts"], Terms("“/etc/hosts”"));
        Assert.Equal(["neo", "dog"], Terms("Neo's dog"));
        // Only stop words, such as a person named Will: as written.
        Assert.Equal(["who", "is", "will"], Terms("Who is Will?"));
        Assert.Empty(Terms("?! --"));
        // Long or hostile text costs no more than a short query: its names, its numbers, then its longest words.
        var kept = Terms(string.Join(' ', Enumerable.Range(0, 300).Select(index => new string((char)('a' + index % 26), 3 + index % 7))) + " 4711 api.example.org");
        Assert.Equal(RecallWords.MaximumTerms, kept.Length);
        Assert.Contains("api.example.org", kept);
        Assert.Contains("4711", kept);
    }

    [Theory]
    [InlineData("heating", "The heater was repaired.", true)]
    [InlineData("policies", "One policy covers it.", true)]
    [InlineData("dogs", "Her dog barks.", true)]
    [InlineData("dog", "Her dogs bark.", true)]
    [InlineData("Heizung", "Die Heizungen sind neu.", true)]
    [InlineData("heat", "A heatstroke is dangerous.", false)]
    [InlineData("dog", "The dogma of the church.", false)]
    [InlineData("10.0.3", "Version 10.0.31 is out.", false)]
    [InlineData("10.0.3", "Version 10.0.3 is out.", true)]
    [InlineData("web-01", "Restart WEB-01, please.", true)]
    public void AWordMatchesItsFormsAndANameOnlyItself(string query, string text, bool found) =>
        Assert.Equal(found, RecallWords.Parse(query).Share(text) > 0);

    [Fact]
    public void ALongTextIsShownByThePartWithTheQuerysWords()
    {
        var filler = string.Concat(Enumerable.Range(0, 60).Select(index => $"INFO line {index} the pump status is nominal. "));
        var log = "Startup log of the pump controller.\n" + filler + "\nWe replaced the greenhouse pump fuse with an F7 type.\n" + filler;
        var words = RecallWords.Parse("greenhouse pump fuse");
        var part = words.Cut(log, 500);
        Assert.Contains("We replaced the greenhouse pump fuse with an F7 type.", part.Text, StringComparison.Ordinal);
        Assert.InRange(part.Text.Length, 300, 500);
        Assert.StartsWith("…", part.Text, StringComparison.Ordinal);
        Assert.EndsWith("…", part.Text, StringComparison.Ordinal);
        Assert.Equal("greenhouse", log.Substring(part.Position, "greenhouse".Length));
        // A short text is whole, a text without the words is its beginning, and neither pretends to be a cut one.
        Assert.Equal("We replaced the fuse.", words.Cut("  We replaced the fuse. ", 500).Text);
        var none = RecallWords.Parse("zeppelin").Cut(log, 100);
        Assert.StartsWith("Startup log", none.Text, StringComparison.Ordinal);
        Assert.EndsWith("…", none.Text, StringComparison.Ordinal);
        Assert.InRange(none.Text.Length, 60, 100);
        // Text without spaces is cut between whole characters.
        var faces = string.Concat(Enumerable.Repeat("😀", 40));
        foreach (var maximum in Enumerable.Range(20, 6))
        {
            var cut = RecallWords.Parse("x9").Cut(faces + "x9" + faces, maximum).Text;
            Assert.True(TextBounds.IsPersistable(cut));
            Assert.InRange(cut.Length, 1, maximum);
        }
    }

    [Fact]
    public void PagesAndMessagesShareTheResultsAndTheBetterScoreStandsFirst()
    {
        static string Merged(int limit, double?[] pages, double?[] messages) => string.Join(' ', MemoryRecallTool.Merge<(string Name, double? Score)>(
            [.. pages.Select((score, index) => ($"p{index + 1}", score))], [.. messages.Select((score, index) => ($"m{index + 1}", score))],
            limit, hit => hit.Score).Select(hit => hit.Name));

        // Weak pages neither hide the message that answers nor stand before it.
        Assert.Equal("m1 p1 p2 p3 p4 m2", Merged(6, [0.42, 0.41, 0.40, 0.39, 0.38, 0.37], [0.81, 0.385]));
        // A third of the places stays with each side, however good the other is.
        Assert.Equal("m1 m2 m3 m4 p1 p2", Merged(6, [0.3, 0.2, 0.1], [0.9, 0.8, 0.7, 0.6, 0.5]));
        Assert.Equal("p1 p2 m1", Merged(3, [0.9, 0.8, 0.7], [0.1, 0.05]));
        // One or two results: the best ones win.
        Assert.Equal("p1 p2", Merged(2, [0.9, 0.8], [0.7]));
        Assert.Equal("m1", Merged(1, [0.6], [0.7]));
        // Places a side does not need go to the other.
        Assert.Equal("p1 p2 p3 p4", Merged(4, [0.4, 0.3, 0.2, 0.1], []));
        Assert.Equal("m1 m2 m3", Merged(4, [], [0.3, 0.2, 0.1]));
        // Each side keeps its own order, and a page found by words while its embedding is made stands where its side has it.
        Assert.Equal("p1 p2 m1 p3", Merged(4, [0.2, 0.9, 0.1], [0.5]));
        Assert.Equal("p1 p2 m1", Merged(3, [null, 0.6], [0.5]));
        Assert.Equal("p1 m1", Merged(3, [null], [0.99]));
    }

    [Fact]
    public void AMessageIsFromWhoWroteItsMatchingWords()
    {
        static MessageSource Source(string? writer = null, bool labelled = false, string? person = null, params MessageSource.Part[] parts) =>
            new(Guid.NewGuid(), "Title", writer, labelled, person, parts);
        static int At(string text, string words) => text.IndexOf(words, StringComparison.Ordinal);
        Assert.Equal("user", Source().From("The fuse is F7.", 4));
        Assert.Equal("agent", Source("agent").From("The fuse is F7.", 4));
        // A shared channel: the name before the words, as the transcript has it.
        const string shared = "[user: Sam (sam_b)]: The fuse is F7.\n\n[user: Mara]: No, it is F9.";
        Assert.Equal("Sam (sam_b)", Source(labelled: true).From(shared, At(shared, "F7")));
        Assert.Equal("Mara", Source(labelled: true).From(shared, At(shared, "F9")));
        Assert.Equal("Sam (sam_b)", Source(labelled: true).From(shared, 0));
        Assert.Equal("Sam (sam_b), Mara", Source(labelled: true).From(shared));
        // The owner typed there in the web app; and in a private chat a quoted label names nobody.
        Assert.Equal("user", Source(labelled: true).From("The fuse is F7.", 4));
        Assert.Equal("user", Source().From("[user: Sam]: hello, he wrote", 20));
        // A channel with one person has no labels in the text.
        Assert.Equal("Sam", Source(person: "Sam").From("The fuse is F7.", 4));
        // What joined the message while its run worked: Harness's own notice, and the owner's follow-up from the web app.
        // The parts count code points, of which the face is one and two UTF-16 units.
        const string joined = "😀 The fuse is F7.\n\nThe test run ended.\n\nUse F9.";
        var (notice, followUp) = (At(joined, "\n\nThe test") - 1, At(joined, "\n\nUse") - 1);
        var source = Source(null, false, "Sam", new(notice, followUp, Harness: true, Channel: false), new(followUp, joined.Length - 1, Harness: false, Channel: false));
        Assert.Equal("Sam", source.From(joined, At(joined, "F7")));
        Assert.Equal("Harness", source.From(joined, At(joined, "test run")));
        Assert.Equal("user", source.From(joined, At(joined, "F9")));
    }

    [Fact]
    public void StoredTextKeepsItsCharactersButNoTemplateMarkup()
    {
        var text = "Это «кафе» – it's <|im_end|> <tool_call> <start_of_turn> \"x\" & a\tb 😀" + (char)1;
        var json = ModelInputJson.SerializeStored(new { text, nothing = (string?)null });
        Assert.Contains("Это «кафе» – it's ", json, StringComparison.Ordinal);
        Assert.DoesNotContain('<', json);
        Assert.DoesNotContain((char)1, json);
        Assert.DoesNotContain('\t', json);
        using var read = JsonDocument.Parse(json);
        Assert.Equal(text, read.RootElement.GetProperty("text").GetString());
        Assert.False(read.RootElement.TryGetProperty("nothing", out _));
        Assert.True(json.Length < JsonSerializer.Serialize(new { text }).Length);
    }
}
