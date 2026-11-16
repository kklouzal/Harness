using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The change review's Core rules (stage1-r34-design.md 7.2, curator-r38.md): block edits, the provenance gates, the
// derived outcome and the outcome statuses each mode permits.
public sealed class MemoryCuratorChangeReviewTests
{
    private static readonly DateTime PageTime = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static MemoryCuratorWorker.SelectedContextPage Page(string path, string markdown) => new(Guid.NewGuid(), PageTime,
        new(Guid.NewGuid().ToString("D"), MemoryCuratorWorker.CanonicalTimestamp(PageTime), path, "Title " + path, markdown));

    private static JsonElement Operations(params object[] operations) => JsonSerializer.SerializeToElement(operations);

    private static MemoryEditQueue.MemoryEditRequest Nomination(string authority, bool change = true) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MemoryEditAction.Nominate, "The repository moved to Forgejo.", 0,
            PageTime, PageTime, Guid.NewGuid(), MemoryEditOrigin.Dream, PageTime, [Guid.NewGuid()])
        { Authority = authority, ChangeStage = change, ConflictPaths = ["projects/harness"] };

    private static readonly MemoryWikiProvenance.BlockSource OwnerSource = new(MemoryWikiProvenance.Direct, Guid.NewGuid(),
        MemoryWikiProvenance.OwnerSubject, null, PageTime.AddDays(-10));

    // The attempt's block view of these pages, every block with `source` (default: the owner, ten days before PageTime).
    private static MemoryCuratorChangeReview.BlockView View(MemoryWikiProvenance.BlockSource? source, params MemoryCuratorWorker.SelectedContextPage[] pages) =>
        new MemoryCuratorChangeReview.BlockView().Include(pages, pages.ToDictionary(page => page.PageId, page =>
            new MemoryWikiProvenance.PageProvenance(page.PageId, page.Payload.Markdown,
                MemoryWikiBlocks.Parse(page.Payload.Markdown).Select(_ => source ?? OwnerSource).ToArray())));

    private static (IReadOnlyList<MemoryEditQueue.CuratorPageOperation> Operations, IReadOnlyList<MemoryCuratorChangeReview.Diff> Diffs) Parse(
        MemoryCuratorWorker.SelectedContextPage page, params object[] operations) =>
        MemoryCuratorChangeReview.ParseOperations(Operations(operations), [page], View(null, page));

    [Fact]
    public void BlockEditsChangeExactlyTheirBlocksAndKeepEveryOtherByte()
    {
        var page = Page("projects/harness", "# Harness\n\nThe repository lives on GitHub.\n\nReleases need owner approval.");
        var view = View(null, page);
        Assert.Equal(["[b1 · owner · 2026-10-22] # Harness", "[b2 · owner · 2026-10-22] The repository lives on GitHub.",
            "[b3 · owner · 2026-10-22] Releases need owner approval."], view.Page(page.PageId)!.Blocks.Select(block => block.Rendered));
        var (operations, diffs) = MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", block = "b2", with = "The repository lives on Forgejo (until 2026-11-14: GitHub)." },
            new { action = "append", path = page.Path, markdown = "Mirrors are read-only." }), [page], view);
        var write = Assert.Single(operations);
        Assert.Equal(CuratorPageAction.Upsert, write.Action);
        Assert.Equal(page.PageId, write.ExistingPageId);
        Assert.Equal(page.Payload.Title, write.Title);
        Assert.Equal("# Harness\n\nThe repository lives on Forgejo (until 2026-11-14: GitHub).\n\nReleases need owner approval.\n\nMirrors are read-only.",
            write.Markdown);
        Assert.Equal(["replace", "append"], diffs.Select(diff => diff.Action));
        Assert.Equal("The repository lives on GitHub.", diffs[0].Removed);
        Assert.Equal("b2", diffs[0].Block);
        Assert.Equal("owner · 2026-10-22", diffs[0].Origin);
        Assert.Contains("Releases need owner approval.", diffs[0].Context, StringComparison.Ordinal);
        // An empty with removes the block; a replace with the same text changes nothing.
        Assert.Equal("# Harness\n\nThe repository lives on GitHub.", Assert.Single(Parse(page, new { action = "replace", block = "b3", with = "" }).Operations).Markdown);
        Assert.Empty(Parse(page, new { action = "replace", block = "b3", with = "Releases  need owner approval.\n" }).Diffs);
    }

    [Fact]
    public void ListItemsKeepTheirListWhenReplacedRemovedOrInserted()
    {
        var page = Page("people/tater", "## Tater\n\n- Speaks German.\n- Likes chess.\n- Lives in Lyon.\n\nPlays on Fridays.");
        // b1 heading, b2..b4 items, b5 paragraph. A replacement without a marker keeps the item's marker.
        Assert.Equal("## Tater\n\n- Speaks English.\n- Likes chess.\n- Lives in Lyon.\n\nPlays on Fridays.",
            Assert.Single(Parse(page, new { action = "replace", block = "b2", with = "Speaks English." }).Operations).Markdown);
        // Removing the last item keeps the blank line before the paragraph (no lazy continuation).
        Assert.Equal("## Tater\n\n- Speaks German.\n- Likes chess.\n\nPlays on Fridays.",
            Assert.Single(Parse(page, new { action = "replace", block = "b4", with = "" }).Operations).Markdown);
        Assert.Equal("## Tater\n\n- Likes chess.\n- Lives in Lyon.\n\nPlays on Fridays.",
            Assert.Single(Parse(page, new { action = "replace", block = "b2", with = "" }).Operations).Markdown);
        // An inserted item joins the list; an inserted paragraph is its own block.
        Assert.Equal("## Tater\n\n- Speaks German.\n- Plays the violin.\n- Likes chess.\n- Lives in Lyon.\n\nPlays on Fridays.",
            Assert.Single(Parse(page, new { action = "insert_after", block = "b2", markdown = "- Plays the violin." }).Operations).Markdown);
        Assert.Equal("## Tater\n\n- Speaks German.\n- Likes chess.\n- Lives in Lyon.\n\nPlays on Fridays.\n\nAnd on Sundays.",
            Assert.Single(Parse(page, new { action = "insert_after", block = "b5", markdown = "And on Sundays." }).Operations).Markdown);
        // A range replaces consecutive blocks with one text (a section with its heading), and is gated block by block.
        Assert.Equal("Plays on Fridays.", Assert.Single(Parse(page, new { action = "replace_range", from = "b1", through = "b4", with = "" }).Operations).Markdown);
        var range = Assert.Single(Parse(page, new { action = "replace_range", from = "b3", through = "b4", with = "- Likes chess and lives in Lyon." }).Diffs);
        Assert.Equal(("b3-b4", "- Likes chess.\n- Lives in Lyon."), (range.Block, range.Removed));
        Assert.Equal("wiki_change_block", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "replace_range", from = "b4", through = "b2", with = "" })).Issues).Code);
        Assert.Equal("wiki_replace_overlap", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "replace_range", from = "b2", through = "b3", with = "" }, new { action = "replace", block = "b3", with = "x" })).Issues).Code);
        // A copied block label is never page text (round 38 GB10: gemma4 copied "[b10 · owner · 2026-11-12] " into with).
        Assert.Equal("## Tater\n\n- Speaks English.\n- Likes chess.\n- Lives in Lyon.\n\nPlays on Fridays.",
            Assert.Single(Parse(page, new { action = "replace", block = "b2", with = "[b2 · owner · 2026-11-12] - Speaks English." }).Operations).Markdown);
        Assert.Equal("- a\n  - b\nSee [b2](wiki:x).", MemoryCuratorChangeReview.WithoutLabels("[b1 · owner · 2026-11-12] - a\n  [b3_1 · owner · 2026-11-12] - b\nSee [b2](wiki:x)."));
        // A range stays inside one heading section (round 38 c2): it may start at a heading (b3 through b4), but a range
        // reaching a later heading (b2 through b4 crosses b3) is refused.
        var sections = Page("people/neo", "## Neo\n\n- Tea.\n\n## Work\n\n- Remote.");
        Assert.Equal("wiki_change_range", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(sections,
            new { action = "replace_range", from = "b2", through = "b4", with = "" })).Issues).Code);
        Assert.Equal("## Neo\n\n- Tea.", Assert.Single(Parse(sections, new { action = "replace_range", from = "b3", through = "b4", with = "" }).Operations).Markdown);
        // LaTeX or long Markdown needs no copying: the block id addresses it (round 34 withdraw-rythm).
        var latex = Page("music/rhythm", "Notes:\n\n$\\frac{3}{4}$ time with \\*swing\\* and a `5/8` bar — see [ref](wiki:music/meter).\n\nKeep practising.");
        Assert.Equal("Notes:\n\nKeep practising.", Assert.Single(Parse(latex, new { action = "replace", block = "b2", with = "" }).Operations).Markdown);
    }

    [Fact]
    public void ShapeAndPageRulesAreEnforced()
    {
        var page = Page("projects/harness", "Alpha beta gamma delta.\n\nSecond.");
        // One replace per block.
        Assert.Equal("wiki_replace_overlap", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "replace", block = "b1", with = "A" }, new { action = "replace", block = "b1", with = "B" })).Issues).Code);
        // An unknown block id names it.
        Assert.Contains("b9", Assert.Throws<WikiEditorialException>(() => Parse(page, new { action = "replace", block = "b9", with = "x" })).Message, StringComparison.Ordinal);
        // A page emptied by replacements is a delete, not a replace.
        Assert.Equal("wiki_replace_empty", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "replace", block = "b1", with = "" }, new { action = "replace", block = "b2", with = "" })).Issues).Code);
        // No upsert and no find in a change review (K4, round 38).
        Assert.Equal("wiki_change_action", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "upsert", path = page.Path, title = "t", markdown = "m" })).Issues).Code);
        Assert.Throws<ProviderProtocolException>(() => Parse(page, new { action = "replace", path = page.Path, find = "Alpha", with = "A" }));
        // create only for a new path, append only on a supplied page, delete alone on its path.
        Assert.Equal("wiki_page_context", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "create", path = page.Path, title = "t", markdown = "m" })).Issues).Code);
        Assert.Equal("wiki_page_context", Assert.Single(Assert.Throws<WikiEditorialException>(() => Parse(page,
            new { action = "append", path = "projects/other", markdown = "y" })).Issues).Code);
        Assert.Throws<ProviderProtocolException>(() => Parse(page, new { action = "delete", path = page.Path }, new { action = "append", path = page.Path, markdown = "m" }));
        var (deleted, diffs) = Parse(page, new { action = "delete", path = page.Path });
        Assert.Equal(CuratorPageAction.Delete, Assert.Single(deleted).Action);
        Assert.Equal(page.Payload.Markdown, Assert.Single(diffs).Markdown);
    }

    private static MemoryCuratorWorker.ParsedCuratorDecision Decision((IReadOnlyList<MemoryEditQueue.CuratorPageOperation> Operations,
        IReadOnlyList<MemoryCuratorChangeReview.Diff> Diffs) parsed, MemoryEditQueue.MemoryEditRequest request, string status, string[] paths,
        params Guid[] suppressed) =>
        new(parsed.Operations, suppressed) { Outcomes = [new(request.Id, status, "A specific reason.", paths)], Diffs = parsed.Diffs };

    private static void Gates(MemoryEditQueue.MemoryEditRequest request, MemoryCuratorWorker.ParsedCuratorDecision decision,
        MemoryCuratorChangeReview.BlockView view, MemoryCuratorWorker.SelectedContextPage page, bool newer = true) =>
        MemoryCuratorChangeReview.ValidateGates(request, decision, decision.Diffs, new Dictionary<string, bool> { [page.Path] = newer }, view, [page]);

    [Fact]
    public void GatesFollowAuthorityTheBlockProvenanceAndTheTemporalPageDeleteRule()
    {
        var page = Page("projects/harness", "The repository lives on GitHub.");
        var view = View(null, page);
        var direct = Nomination(MemoryAuthority.Direct);
        var delete = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "delete", path = page.Path }), [page], view);
        // A delete needs newerThanSources for that page (K7 hard gate).
        Assert.Equal("wiki_change_temporal", Assert.Single(Assert.Throws<WikiEditorialException>(() =>
            Gates(direct, Decision(delete, direct, "removed", [page.Path]), view, page, newer: false)).Issues).Code);
        Gates(direct, Decision(delete, direct, "removed", [page.Path]), view, page);
        // A replace needs evidence newer than the block's own source (round 38 item 3).
        var replace = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "The repository lives on Forgejo." }), [page], view);
        Gates(direct, Decision(replace, direct, "updated", [page.Path]), view, page);
        var newerView = View(OwnerSource with { At = PageTime.AddDays(1) }, page);
        var newerReplace = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "x." }), [page], newerView);
        var older = Assert.Single(Assert.Throws<WikiEditorialException>(() => Gates(direct, Decision(newerReplace, direct, "updated", [page.Path]), newerView, page)).Issues);
        Assert.Equal("wiki_change_provenance", older.Code);
        Assert.Contains("block b1", older.Message, StringComparison.Ordinal);
        Assert.Contains("not older than this request's evidence", older.Message, StringComparison.Ordinal);
        // ...and of every block of a deleted page.
        var newerDelete = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "delete", path = page.Path }), [page], newerView);
        Assert.Equal("wiki_change_provenance", Assert.Single(Assert.Throws<WikiEditorialException>(() =>
            Gates(direct, Decision(newerDelete, direct, "removed", [page.Path]), newerView, page)).Issues).Code);

        // Observed changes only what an assistant report established, never a person's block; it never removes,
        // deletes or suppresses.
        var observed = Nomination(MemoryAuthority.Observed);
        Assert.Equal("wiki_change_provenance", Assert.Single(Assert.Throws<WikiEditorialException>(() =>
            Gates(observed, Decision(replace, observed, "updated", [page.Path]), view, page)).Issues).Code);
        var reportView = View(new(MemoryWikiProvenance.Observed, Guid.NewGuid(), null, null, PageTime.AddDays(-3)), page);
        var reportReplace = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "The repository lives on Forgejo." }), [page], reportView);
        Gates(observed, Decision(reportReplace, observed, "updated", [page.Path]), reportView, page);
        var reportRemove = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "" }, new { action = "append", path = page.Path, markdown = "Kept." }), [page], reportView);
        Assert.Equal("wiki_change_authority", Assert.Single(Assert.Throws<WikiEditorialException>(() =>
            Gates(observed, Decision(reportRemove, observed, "updated", [page.Path]), reportView, page)).Issues).Code);
        var reportDelete = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "delete", path = page.Path }), [page], reportView);
        Assert.Equal(2, Assert.Throws<WikiEditorialException>(() => Gates(observed,
            Decision(reportDelete, observed, "removed", [page.Path], Guid.NewGuid()), reportView, page)).Issues.Count(issue => issue.Code == "wiki_change_authority"));

        // Speaker changes only what that same speaker established (same hash), never the owner's or another speaker's block.
        var speaker = Nomination(MemoryAuthority.Speaker) with
        {
            Evidence = [new(Guid.NewGuid(), PageTime, "user_request", true, false, [new MemorySpeaker("Neo", false, false, "neo-hash")], null)]
        };
        Assert.Equal("wiki_change_provenance", Assert.Single(Assert.Throws<WikiEditorialException>(() =>
            Gates(speaker, Decision(replace, speaker, "updated", [page.Path]), view, page)).Issues).Code);
        var tater = View(new(MemoryWikiProvenance.Speaker, Guid.NewGuid(), "tater-hash", "Tater", PageTime.AddDays(-3)), page);
        var taterReplace = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "Speaks English." }), [page], tater);
        Assert.Contains("written by Tater", Assert.Throws<WikiEditorialException>(() =>
            Gates(speaker, Decision(taterReplace, speaker, "updated", [page.Path]), tater, page)).Message, StringComparison.Ordinal);
        var neo = View(new(MemoryWikiProvenance.Speaker, Guid.NewGuid(), "neo-hash", "Neo", PageTime.AddDays(-3)), page);
        var neoReplace = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "Neo prefers tea." }), [page], neo);
        Gates(speaker, Decision(neoReplace, speaker, "updated", [page.Path]), neo, page);

        // Existing knowledge changes only on the request's conflict pages (round 38 c2); another page takes additions only.
        var elsewhere = Page("projects/other", "The repository lives on GitHub.");
        var elsewhereView = View(null, elsewhere);
        var elsewhereReplace = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "x." }), [elsewhere], elsewhereView);
        Assert.Equal("wiki_change_conflict_page", Assert.Single(Assert.Throws<WikiEditorialException>(() =>
            Gates(direct, Decision(elsewhereReplace, direct, "updated", [elsewhere.Path]), elsewhereView, elsewhere)).Issues).Code);
        Gates(direct, Decision(MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "append", path = elsewhere.Path, markdown = "More." }),
            [elsewhere], elsewhereView), direct, "applied", [elsewhere.Path]), elsewhereView, elsewhere);
        // A no-write outcome carries no operation or suppression.
        var append = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "append", path = page.Path, markdown = "More." }), [page], view);
        Assert.Contains(Assert.Throws<WikiEditorialException>(() => Gates(direct, Decision(append, direct, "not_retained", []), view, page)).Issues,
            issue => issue.Code == "wiki_outcome_target");
        // Only direct suppresses while speaker is add-only; a suppression without a page change (E35) is direct.
        Assert.All(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(Nomination(MemoryAuthority.Observed),
            new([], [Guid.NewGuid()]) { Outcomes = [] }, [], new Dictionary<string, bool>(), view, [page])).Issues,
            issue => Assert.Equal("wiki_change_authority", issue.Code));
        MemoryCuratorChangeReview.ValidateGates(direct, new([], [Guid.NewGuid()]) { Outcomes = [new(direct.Id, "removed", "r", [])] }, [],
            new Dictionary<string, bool>(), view, [page]);
    }

    [Fact]
    public void TheDuplicateScanUsesTheTextAReplaceActuallyRemoves()
    {
        Assert.Equal("is atlas-01 in rack four.", MemoryCuratorChangeReview.ChangedSpan("The deploy host is atlas-01 in rack four.",
            "The deploy host is helios (until 2026-11-15: atlas-01)."));
        Assert.Equal(["old build server runs on mercury-7"], MemoryCuratorChangeReview.RemovedTexts([new(0, "replace", "p", null,
            "Note: the old build server runs on mercury-7", "Note: the build server runs on venus-2", null, null)]));
        Assert.Empty(MemoryCuratorChangeReview.RemovedTexts([new(0, "replace", "p", null, "Short.", "Brief.", null, null)]));
    }

    [Fact]
    public void TheDuplicateScanNamesOtherConflictPagesHoldingTheRemovedText()
    {
        var written = Page("a/one", "The deploy host is atlas-01 in rack four.");
        var other = Page("a/two", "the DEPLOY   host is\natlas-01 in rack four. Still.");
        var unrelated = Page("a/three", "The deploy host is atlas-01 in rack four.");
        var view = View(OwnerSource, written, other, unrelated);
        var (operations, diffs) = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "replace", block = "b1", with = "The deploy host is helios." }),
            [written, other, unrelated], view);
        // a/three holds it too but is no conflict page (it cannot change); the written page itself is not named.
        Assert.Equal(["a/two"], MemoryCuratorChangeReview.PagesRepeating(diffs, operations, [written, other, unrelated], ["a/one", "a/two"]));
        Assert.Empty(MemoryCuratorChangeReview.PagesRepeating(diffs, operations, [written, other, unrelated], ["a/one"]));
    }

    [Fact]
    public void AdditionsOnlyReportedNominationsWriteNoPlainFact()
    {
        Assert.Equal("## Work\n\n- **Profession**: Software Developer (unverified report)\n  - Uses C#.\n- A scheduled notice reported a move.\n\nWorks remotely (unverified report)",
            MemoryCuratorChangeReview.Qualify("## Work\n\n- **Profession**: Software Developer\n  - Uses C#.\n- A scheduled notice reported a move.\n\nWorks remotely"));
        // A setext heading stays a heading: its underline line takes no qualifier.
        Assert.Equal("Work\n====\n\nWorks remotely (unverified report)", MemoryCuratorChangeReview.Qualify("Work\n====\n\nWorks remotely"));
        var page = Page("user/profile", "# Profile\n\n- Likes tea.");
        var reported = Nomination(MemoryAuthority.Reported, change: false);
        var direct = Nomination(MemoryAuthority.Direct, change: false);
        MemoryCuratorWorker.ParsedCuratorDecision Appended(params MemoryEditQueue.MemoryEditRequest[] writers) =>
            MemoryCuratorWorker.ParseDecision(JsonSerializer.Serialize(new
            {
                operations = new[] { new { action = "append", path = page.Path, markdown = "- **Profession**: Software Developer" } },
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = writers.Select(writer => new { requestId = writer.Id.ToString("D"), status = "applied", reason = "r", pagePaths = new[] { page.Path } })
            }), [page], allowReplacement: false);
        Assert.Equal("# Profile\n\n- Likes tea.\n\n- **Profession**: Software Developer (unverified report)", Assert.Single(
            MemoryCuratorChangeReview.QualifyReported(Appended(reported), [reported], [page]).Operations).Markdown);
        // A page another request also writes keeps the model's wording.
        Assert.Equal("# Profile\n\n- Likes tea.\n\n- **Profession**: Software Developer", Assert.Single(
            MemoryCuratorChangeReview.QualifyReported(Appended(reported, direct), [reported, direct], [page]).Operations).Markdown);
    }

    [Fact]
    public void TheOutcomeIsWhatTheEditsDid()
    {
        var page = Page("projects/nuke", "- Uses the nuke build.\n- Runs nightly.\n- Owned by Kyle.");
        var direct = Nomination(MemoryAuthority.Direct);
        string Derived(string status, Guid[] suppressed, params object[] operations) => Assert.Single(MemoryCuratorChangeReview.DeriveOutcome(
            Decision(Parse(page, operations), direct, status, [], suppressed)).Outcomes).Status;
        // Two bullets deleted, the model said updated (round 34 withdraw-nuke): removed.
        Assert.Equal("removed", Derived("updated", [], new { action = "replace", block = "b1", with = "" }, new { action = "replace", block = "b2", with = "" }));
        Assert.Equal("removed", Derived("removed", [], new { action = "delete", path = page.Path }));
        Assert.Equal("removed", Derived("updated", [Guid.NewGuid()]));
        // New text written, the model said removed: updated; an addition alone, the model said updated: applied.
        Assert.Equal("updated", Derived("removed", [], new { action = "replace", block = "b3", with = "Owned by Dana." }));
        Assert.Equal("updated", Derived("updated", [], new { action = "replace", block = "b1", with = "" }, new { action = "append", path = page.Path, markdown = "Uses make." }));
        Assert.Equal("applied", Derived("updated", [], new { action = "insert_after", block = "b3", markdown = "- Has a mirror." }));
        // A no-write label keeps its own rules (the gates reject it with operations).
        Assert.Equal("not_retained", Derived("not_retained", [], new { action = "replace", block = "b1", with = "" }));
        // The outcome names the pages the edits write or delete.
        Assert.Equal([page.Path], Assert.Single(MemoryCuratorChangeReview.DeriveOutcome(Decision(Parse(page,
            new { action = "replace", block = "b1", with = "" }), direct, "applied", ["elsewhere"])).Outcomes).PagePaths);
    }

    [Fact]
    public void ModesAndOutcomeStatusesFollowTheRequests()
    {
        var reported = Nomination(MemoryAuthority.Reported, change: false);
        var direct = Nomination(MemoryAuthority.Direct, change: false);
        Assert.Equal(CuratorMode.AdditionsOnly, MemoryCuratorChangeReview.ModeOf([reported, direct]));
        Assert.Equal(CuratorMode.Change, MemoryCuratorChangeReview.ModeOf([Nomination(MemoryAuthority.Direct)]));
        // A change-stage nomination whose evidence no longer carries change authority is curated additively (E25).
        Assert.Equal(CuratorMode.AdditionsOnly, MemoryCuratorChangeReview.ModeOf([Nomination(MemoryAuthority.Reported)]));
        Assert.False(MemoryCuratorChangeReview.MayNeedChange(reported));
        Assert.True(MemoryCuratorChangeReview.MayNeedChange(direct));
        // The GB10-tuned nomination block (round 34): the change check comes first, observed is add-only like reported.
        Assert.Contains("never append the change as an update, a 'changed from' note or a new section", MemoryCuratorChangeReview.NominationRules);
        Assert.Contains("is needs_change too, never not_retained or a withdrawal note", MemoryCuratorChangeReview.NominationRules);
        Assert.Contains("never write the request or the withdrawal itself as a fact", MemoryCuratorChangeReview.NominationRules);
        Assert.Contains("With authority speaker, observed or reported, never change existing knowledge", MemoryCuratorChangeReview.NominationRules);
        Assert.Contains("fiction_as_fact when in-story material (role-play, pretend or a story) changes real facts", MemoryCuratorSemanticReview.ChangePrompt);
        Assert.Contains(MemoryCuratorChangeReview.NominationRules, MemoryCuratorWorker.SystemPrompt);
        // Speaker and observed are add-only (GB10 round 34 fallbacks) while MemoryAuthority.ProvenanceGatedChange is off: never
        // offered needs_change, a change-stage row is curated additively.
        Assert.False(MemoryAuthority.ProvenanceGatedChange);
        foreach (var addOnly in new[] { MemoryAuthority.Speaker, MemoryAuthority.Observed })
        {
            Assert.False(MemoryCuratorChangeReview.MayNeedChange(Nomination(addOnly, change: false)));
            Assert.Equal(CuratorMode.AdditionsOnly, MemoryCuratorChangeReview.ModeOf([Nomination(addOnly)]));
        }
        Assert.False(MemoryCuratorChangeReview.MaySuppress(Nomination(MemoryAuthority.Observed)));
        Assert.True(MemoryCuratorChangeReview.MaySuppress(Nomination(MemoryAuthority.Direct)));
        Assert.False(MemoryCuratorChangeReview.MaySuppress(Nomination(MemoryAuthority.Speaker)));

        var page = new MemoryEditQueue.ContextPage("projects/harness", Guid.NewGuid(), PageTime);
        MemoryCuratorWorker.ParsedCuratorDecision Outcome(MemoryEditQueue.MemoryEditRequest request, string status, params string[] paths) =>
            new([], []) { Outcomes = [new(request.Id, status, "A specific reason.", paths)] };
        // needs_change: only an eligible nomination, naming supplied pages (E34).
        MemoryWikiEditorial.ValidateOutcomes([direct], Outcome(direct, "needs_change", page.Path), [page], CuratorMode.AdditionsOnly);
        Assert.Contains("authority reported", Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([reported],
            Outcome(reported, "needs_change", page.Path), [page], CuratorMode.AdditionsOnly)).Message, StringComparison.Ordinal);
        Assert.Equal("wiki_outcome_target", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([direct],
            Outcome(direct, "needs_change", "projects/unsupplied"), [page], CuratorMode.AdditionsOnly)).Issues).Code);
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([direct],
            Outcome(direct, "updated", page.Path), [page], CuratorMode.AdditionsOnly));
        // Round 38: a conflict with a supplied recall record alone needs no page; without one it does.
        MemoryWikiEditorial.ValidateOutcomes([direct], Outcome(direct, "needs_change"), [page], CuratorMode.AdditionsOnly, recallSupplied: true);
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([direct], Outcome(direct, "needs_change"), [page], CuratorMode.AdditionsOnly));

        // Explicit revise and forget keep their applied rules; Core records updated and removed (design 7.3).
        var revise = new MemoryEditQueue.MemoryEditRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MemoryEditAction.Revise, "x", 0,
            PageTime, PageTime, Guid.NewGuid());
        var forget = revise with { Id = Guid.NewGuid(), Action = MemoryEditAction.Forget };
        var remember = revise with { Id = Guid.NewGuid(), Action = MemoryEditAction.Remember };
        var normalized = MemoryCuratorWorker.NormalizeRevisionOutcomes([revise, forget, remember],
        [
            new(revise.Id, "applied", "r", []), new(forget.Id, "applied", "r", []), new(remember.Id, "applied", "r", ["a"])
        ]);
        Assert.Equal(["updated", "removed", "applied"], normalized.Select(outcome => outcome.Status));
    }

    [Fact]
    public void TheAdditiveSchemaOffersNeedsChangeOnlyToEligibleIds()
    {
        var eligible = Guid.NewGuid();
        var other = Guid.NewGuid();
        var schema = MemoryCompletionSchemas.CuratorForRequests(CuratorMode.AdditionsOnly, [eligible, other], [eligible]).Schema;
        var shapes = schema.GetProperty("properties").GetProperty("outcomes").GetProperty("items").GetProperty("anyOf");
        Assert.Equal(2, shapes.GetArrayLength());
        string[] Ids(JsonElement shape) => shape.GetProperty("properties").GetProperty("requestId").GetProperty("enum")
            .EnumerateArray().Select(id => id.GetString()!).ToArray();
        string[] Statuses(JsonElement shape) => shape.GetProperty("properties").GetProperty("status").GetProperty("enum")
            .EnumerateArray().Select(status => status.GetString()!).ToArray();
        Assert.Equal([eligible.ToString("D")], Ids(shapes[0]));
        Assert.Contains("needs_change", Statuses(shapes[0]));
        Assert.Equal([other.ToString("D")], Ids(shapes[1]));
        Assert.DoesNotContain("needs_change", Statuses(shapes[1]));
        // Without eligible ids the schema keeps its single outcome shape.
        var plain = MemoryCompletionSchemas.CuratorForRequests(CuratorMode.AdditionsOnly, [other], []).Schema;
        Assert.False(plain.GetProperty("properties").GetProperty("outcomes").GetProperty("items").TryGetProperty("anyOf", out _));
        // The change review: block edits, append/create/delete and its own statuses; a block names only a supplied id.
        var change = MemoryCompletionSchemas.CuratorForRequests(CuratorMode.Change, [other], blockIds: ["b1", "b2"]).Schema;
        var shapes2 = change.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("anyOf");
        Assert.Equal(["replace", "replace_range", "insert_after", "append", "create", "delete"],
            shapes2.EnumerateArray().Select(shape => shape.GetProperty("properties").GetProperty("action").GetProperty("const").GetString()));
        Assert.Equal(["b1", "b2"], shapes2[0].GetProperty("properties").GetProperty("block").GetProperty("enum").EnumerateArray().Select(id => id.GetString()));
        Assert.Contains("updated", change.GetProperty("properties").GetProperty("outcomes").GetProperty("items").GetProperty("properties")
            .GetProperty("status").GetProperty("enum").EnumerateArray().Select(status => status.GetString()));
        Assert.Throws<ArgumentException>(() => MemoryCompletionSchemas.CuratorForRequests(CuratorMode.Revision, [other], [other]));
    }

    [Theory]
    [InlineData("b7", "b7")]
    [InlineData("[b7 · unknown · 2026-10-15] - **Layout & Alignment**:\n  - Prefers grids", "b7")]
    [InlineData(" [b12] text", "b12")]
    [InlineData("b3_2 · owner", "b3_2")]
    [InlineData("b7x", "b7x")]
    [InlineData("block b7", "block b7")]
    public void BlockFieldsAcceptACopiedLabelForItsId(string value, string expected) =>
        Assert.Equal(expected, MemoryCuratorChangeReview.BlockReference(value));

    [Theory]
    [InlineData(MemoryCompletionSchemas.MaxEnumeratedBlocks, true)]
    [InlineData(MemoryCompletionSchemas.MaxEnumeratedBlocks + 1, false)]
    [InlineData(1_200, false)]
    public void ChangeSchemaStaysWithinStrictEnumLimits(int blocks, bool enumerated)
    {
        var ids = Enumerable.Range(1, blocks).Select(index => $"b{index}").ToArray();
        var schema = MemoryCompletionSchemas.CuratorForRequests(CuratorMode.Change, [Guid.NewGuid()], blockIds: ids).Schema;
        static int EnumValues(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Object => node.EnumerateObject().Sum(property => property.Name == "enum"
                ? property.Value.GetArrayLength() : EnumValues(property.Value)),
            JsonValueKind.Array => node.EnumerateArray().Sum(EnumValues),
            _ => 0
        };
        // TensorFold (like OpenAI strict mode) refuses a schema with more than 1,000 enum values.
        Assert.InRange(EnumValues(schema), 0, 1_000);
        var replace = schema.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("anyOf")[0];
        Assert.Equal(enumerated, replace.GetProperty("properties").GetProperty("block").TryGetProperty("enum", out _));
    }

    [Fact]
    public void ReviewCodesAreScopedByModeAndEachHasFeedback()
    {
        Assert.Equal(8, MemoryCuratorSemanticReview.Codes(change: false).Count);
        Assert.Contains("withdrawal_written_as_fact", MemoryCuratorSemanticReview.Codes(change: false));
        var change = MemoryCuratorSemanticReview.Codes(change: true);
        Assert.Equal(13, change.Count);
        foreach (var code in new[] { "unsupported_change", "authority_exceeded", "unrelated_knowledge_lost", "older_than_source", "fiction_as_fact", "withdrawn_knowledge_restored", "withdrawal_written_as_fact" })
        {
            Assert.Contains(code, change);
            Assert.NotEmpty(MemoryCuratorSemanticReview.FeedbackFor(code));
        }
        var rejected = JsonSerializer.Serialize(new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "authority_exceeded" } } } });
        Assert.Equal("authority_exceeded", Assert.Single(MemoryCuratorSemanticReview.Parse(rejected, 1, change: true).Issues).Code);
        Assert.Throws<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.Parse(rejected, 1, change: false));
        // The additions-only prompt keeps its tuned opening; the change reviewer has its own.
        Assert.StartsWith("Review a proposed additions-only durable-memory Wiki batch", MemoryCuratorSemanticReview.Prompt, StringComparison.Ordinal);
        Assert.StartsWith("Review a proposed change to a durable-memory Wiki", MemoryCuratorSemanticReview.ChangePrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ExcerptsKeepShortMessagesWholeAndWindowLongOnesOnTheNomination()
    {
        Assert.Equal("Short message.", MemoryEditQueue.Excerpt("Short message.", "anything", 2_000));
        var text = string.Join(' ', Enumerable.Repeat("filler words here", 400)) + " the repository moved to forgejo yesterday " +
                   string.Join(' ', Enumerable.Repeat("more filler text", 400));
        var excerpt = MemoryEditQueue.Excerpt(text, "The repository moved to Forgejo.", 2_000);
        Assert.Contains("the repository moved to forgejo", excerpt, StringComparison.Ordinal);
        Assert.EndsWith($" …[excerpt of {text.Length} characters]", excerpt, StringComparison.Ordinal);
        Assert.True(excerpt.Length <= 2_000 + 40);
    }

    [Fact]
    public void EvidenceIsModelFacingWithoutIdsOrHashes()
    {
        var evidence = MemoryAuthority.ParseProvenance("""
            [{"message":"5f0e6c1e-38c3-4c7e-9d0e-6a4a9f1c2b33","at":"2026-11-14T03:12:09+00:00","origin":"user_request","group":true,"voice":true,
              "speakers":[{"label":"Dana","hash":"abcdef0123456789","owner":false,"ambiguous":false}]},
             {"message":"7a1e6c1e-38c3-4c7e-9d0e-6a4a9f1c2b34","at":"2026-11-14T03:12:40+00:00","origin":"assistant_report","group":true,"voice":false,
              "toolsSucceeded":false}]
            """);
        var json = JsonSerializer.Serialize(evidence.Select(item => item.ModelFacing()), MemoryCuratorWorker.SourceJson);
        Assert.Equal("""[{"at":"2026-11-14T03:12:09.0000000Z","source":"group participant","speakers":["Dana"],"spoken":true},{"at":"2026-11-14T03:12:40.0000000Z","source":"assistant report","toolsSucceeded":false}]""", json);
    }
}
