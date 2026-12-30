using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Page text states knowledge, not the request behind it (docs/memory.md "Page wording").
public sealed class MemoryWikiWordingTests
{
    [Theory]
    // The user said it: the plain fact.
    [InlineData("- According to a direct dream nomination (2026-12-12; evidence: user; unverified report), the user is a chess fan.",
        "- The user is a chess fan.")]
    [InlineData("- According to a direct dream nomination (2026-12-12), v1-beta ships in May.", "- v1-beta ships in May.")]
    [InlineData("- Likes green tea. (Direct user nomination, 2026-12-22.)", "- Likes green tea.")]
    [InlineData("- Load the red avatar first. (Source: Dream, 2026-11-08)", "- Load the red avatar first. (2026-11-08)")]
    // Another person said it: named once.
    [InlineData("- According to a speaker-attributed dream nomination (2026-12-23; evidence: Robin as group participant and assistant report toolsSucceeded false; unverified report), Robin wants a garden.",
        "- Robin wants a garden.")]
    [InlineData("- According to a speaker-attributed dream nomination (2026-12-23; evidence: Robin as group participant; unverified report), the shop closes early.",
        "- According to Robin, the shop closes early.")]
    // Observed and reported stay apart, with the day and the limits.
    [InlineData("- Observed/reported by delegated assistant report (tools succeeded) at 2026-12-23T03:54:46Z: the build takes six minutes.",
        "- Observed 2026-12-23: the build takes six minutes.")]
    [InlineData("- Observed Dream nomination (delegated assistant report, toolsSucceeded=true; not independently verified): the cache is cold.",
        "- Observed (not independently verified): the cache is cold.")]
    [InlineData("- Reported (delegated instruction, effective 2026-12-28T09:07:51Z; not independently verified): use port 9000.",
        "- Reported 2026-12-28 (not independently verified): use port 9000.")]
    [InlineData("- A delegated assistant report states that the index is rebuilt nightly.", "- Reported: the index is rebuilt nightly.")]
    [InlineData("The cache is cold. This is an observed Dream-nomination claim, not independently verified.",
        "The cache is cold. This is an observed claim, not independently verified.")]
    [InlineData("- The report ran at noon (observed authority, effective 2026-12-28T06:29:56Z; delegated assistant report, toolsSucceeded=true; not independently verified).",
        "- The report ran at noon (observed 2026-12-28, not independently verified).")]
    // Headings.
    [InlineData("## Observed limits (Dream nomination, observed authority, effective 2026-12-28T06:29:56Z; delegated assistant report, toolsSucceeded=true; not independently verified)",
        "## Observed limits (2026-12-28)")]
    [InlineData("## Build steps (Dream nomination, reported authority, effective 2026-12-28T06:29:56Z; delegated instruction)",
        "## Build steps (reported 2026-12-28)")]
    [InlineData("## Direct user decision (Dream nomination, direct authority, 2026-12-28)", "## User decision")]
    public void RequestFieldsLeaveTheStatement(string written, string page)
    {
        Assert.Equal(page, MemoryWikiWording.Clean(written));
        Assert.Equal(page, MemoryWikiWording.Clean(page));
        // The same inside a page, whose other text and spacing stay.
        Assert.Equal($"# Notes\n\nBefore.\n\n{page}\n\nAfter.\n", MemoryWikiWording.Clean($"# Notes\n\nBefore.\n\n{written}\n\nAfter.\n"));
    }

    [Theory]
    [InlineData("The film got a nomination for best score. According to a nomination letter, the jury met in May.")]
    [InlineData("## Award nominations (2026)\n\n- The nomination reports are public.")]
    [InlineData("The contract is effective 2026-12-01 and needs the consent of the port authority (Harbour Authority, 2026).")]
    [InlineData("- Evidence: the camera log of 12 May shows the door open.")]
    [InlineData("- According to Robin, the shop closes early (observed twice).")]
    [InlineData("- Observed (not independently verified): the cache is cold.")]
    [InlineData("- **Profession**: Software Developer (unverified report)")]
    [InlineData("~~~\n- According to a direct dream nomination (2026-12-12), the user is a chess fan.\n~~~")]
    // A page about Harness's own memory: a Dream nomination is its subject.
    [InlineData("## Dream nomination rules\n\nThe curator reads a Dream nomination before it writes. Observed Dream nominations are add-only.")]
    public void OtherTextStaysAsWritten(string text) => Assert.Equal(text, MemoryWikiWording.Clean(text));

    [Fact]
    public void ALineOfFieldsAloneGoesAndTheOtherBlocksKeepTheirOrigin()
    {
        var page = MemoryWikiWording.Rewrite("# Build\n\n- The build takes six minutes.\n- Evidence: delegated assistant report, toolsSucceeded=true, 2026-12-23T03:54:46Z.\n- According to a direct dream nomination (2026-12-12), the user prefers short logs.")!;
        Assert.Equal("# Build\n\n- The build takes six minutes.\n- The user prefers short logs.", page.Markdown);
        Assert.Equal([0, 1, 3], page.Kept);
        // Nothing would be left: the text stays rather than becoming an empty (removing) edit.
        const string only = "- Evidence: delegated assistant report, toolsSucceeded=true.";
        Assert.Equal(only, MemoryWikiWording.Clean(only));
    }

    [Theory]
    [InlineData("(Dream nomination, assistant-report", "-assistant-report", " x)")]
    [InlineData("(Dream nomination ", "2026-12-23T03:54:46Z.", " x)")]
    [InlineData("- Observed Dream nomination ", "(evidence: a and ", "")]
    [InlineData("- According to a direct dream nomination (", "x and ", "")]
    [InlineData("Dream nomination. evidence: ", " ", "x")]
    [InlineData("observed dream nominations effective 2026-12-23", ";", "x")]
    public void NoTextMakesTheRulesSlow(string start, string repeated, string end)
    {
        var line = start + string.Concat(Enumerable.Repeat(repeated, (MemoryWikiWording.MaxUnitLength - start.Length - end.Length) / repeated.Length)) + end;
        var clock = Stopwatch.StartNew();
        MemoryWikiWording.Clean(line);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed} for {line.Length} characters");
        var longer = "- According to a direct dream nomination (2026-12-12), " + new string('x', MemoryWikiWording.MaxUnitLength);
        Assert.Equal(longer, MemoryWikiWording.Clean(longer));
    }

    [Fact]
    public void WhatTheCuratorWritesIsCleanedBeforeItIsQualifiedAndStored()
    {
        const string claim = "- According to a direct dream nomination (2026-12-12; evidence: user; unverified report), the user is a chess fan.";
        var time = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var page = new MemoryCuratorWorker.SelectedContextPage(Guid.NewGuid(), time,
            new(Guid.NewGuid().ToString("D"), MemoryCuratorWorker.CanonicalTimestamp(time), "user/profile", "Profile", "# Profile\n\n- Likes tea."));
        MemoryEditQueue.MemoryEditRequest Request(string authority, bool change) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            MemoryEditAction.Nominate, "The user is a chess fan.", 0, time, time, Guid.NewGuid(), MemoryEditOrigin.Dream, time, [Guid.NewGuid()])
            { Authority = authority, ChangeStage = change, ConflictPaths = ["user/profile"] };
        var reported = Request(MemoryAuthority.Reported, change: false);
        var decision = MemoryCuratorWorker.ParseDecision(JsonSerializer.Serialize(new
        {
            operations = new[] { new { action = "append", path = "user/profile", markdown = claim } },
            suppressMemoryIds = Array.Empty<string>(),
            loadPageIds = Array.Empty<string>(),
            outcomes = new[] { new { requestId = reported.Id.ToString("D"), status = "applied", reason = "r", pagePaths = new[] { "user/profile" } } }
        }), [page], allowReplacement: false);
        Assert.Equal("# Profile\n\n- Likes tea.\n\n- The user is a chess fan.", Assert.Single(decision.Operations).Markdown);
        Assert.EndsWith("- The user is a chess fan. (unverified report)", Assert.Single(
            MemoryCuratorChangeReview.QualifyReported(decision, [reported], [page]).Operations).Markdown, StringComparison.Ordinal);

        // The change review's edits too.
        var view = new MemoryCuratorChangeReview.BlockView().Include([page], new Dictionary<Guid, MemoryWikiProvenance.PageProvenance>
        {
            [page.PageId] = new(page.PageId, page.Payload.Markdown, MemoryWikiBlocks.Parse(page.Payload.Markdown).Select(_ =>
                new MemoryWikiProvenance.BlockSource(MemoryWikiProvenance.Direct, Guid.NewGuid(), MemoryWikiProvenance.OwnerSubject, null, time)).ToArray())
        });
        var (operations, _) = MemoryCuratorChangeReview.ParseOperations(JsonSerializer.SerializeToElement(new object[]
            { new { action = "replace", block = "b2", with = claim } }), [page], view);
        Assert.Equal("# Profile\n\n- The user is a chess fan.", Assert.Single(operations).Markdown);

        // The instructions ask for it, so the rules above have little to do.
        Assert.Contains("never 'According to a direct nomination", MemoryCuratorWorker.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("qualified and attributed", MemoryCuratorWorker.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("do not require the text to say it", MemoryCuratorSemanticReview.Prompt, StringComparison.Ordinal);
        Assert.Contains("do not require the text to say it", MemoryCuratorSemanticReview.ChangePrompt, StringComparison.Ordinal);
    }
}
