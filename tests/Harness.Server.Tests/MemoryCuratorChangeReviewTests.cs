using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The change review's Core rules (stage1-r34-design.md 7.2): exact replace edits, the gates and the outcome statuses
// each mode permits.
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

    [Fact]
    public void ReplaceChangesExactlyTheFoundTextAndKeepsEverythingElse()
    {
        var page = Page("projects/harness", "# Harness\n\nThe repository lives on GitHub.\n\nReleases need owner approval.");
        var (operations, diffs) = MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find = "The repository lives on GitHub.", with = "The repository lives on Forgejo (until 2026-11-14: GitHub)." },
            new { action = "append", path = page.Path, markdown = "Mirrors are read-only." }), [page]);
        var write = Assert.Single(operations);
        Assert.Equal(CuratorPageAction.Upsert, write.Action);
        Assert.Equal(page.PageId, write.ExistingPageId);
        Assert.Equal(page.Payload.Title, write.Title);
        Assert.Equal("# Harness\n\nThe repository lives on Forgejo (until 2026-11-14: GitHub).\n\nReleases need owner approval.\n\nMirrors are read-only.",
            write.Markdown);
        Assert.Equal(["replace", "append"], diffs.Select(diff => diff.Action));
        Assert.Equal("The repository lives on GitHub.", diffs[0].Removed);
        Assert.Contains("Releases need owner approval.", diffs[0].Context, StringComparison.Ordinal);
        // An empty with removes the statement.
        var (removed, _) = MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find = "\n\nReleases need owner approval.", with = "" }), [page]);
        Assert.Equal("# Harness\n\nThe repository lives on GitHub.", Assert.Single(removed).Markdown);
    }

    [Theory]
    [InlineData("The repository lives on Bitbucket.", "occurs 0 times")]
    [InlineData("repository", "occurs 2 times")]
    public void AFindThatIsMissingOrRepeatedIsNamedWithItsCount(string find, string expected)
    {
        var page = Page("projects/harness", "The repository lives on GitHub. The repository is private.");
        var error = Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find, with = "x" }), [page]));
        Assert.Equal("wiki_replace_find", Assert.Single(error.Issues).Code);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShapeAndPageRulesAreEnforced()
    {
        var page = Page("projects/harness", "Alpha beta gamma delta.");
        // Overlapping replacements.
        Assert.Equal("wiki_replace_overlap", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find = "Alpha beta", with = "A" },
            new { action = "replace", path = page.Path, find = "beta gamma", with = "B" }), [page])).Issues).Code);
        // A page emptied by replacements is a delete, not a replace.
        Assert.Equal("wiki_replace_empty", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find = "Alpha beta gamma delta.", with = "" }), [page])).Issues).Code);
        // No upsert in a change review (K4).
        Assert.Equal("wiki_change_action", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "upsert", path = page.Path, title = "t", markdown = "m" }), [page])).Issues).Code);
        // create only for a new path, replace only on a supplied page, delete alone on its path.
        Assert.Equal("wiki_page_context", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "create", path = page.Path, title = "t", markdown = "m" }), [page])).Issues).Code);
        Assert.Equal("wiki_page_context", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = "projects/other", find = "x", with = "y" }), [page])).Issues).Code);
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "delete", path = page.Path }, new { action = "append", path = page.Path, markdown = "m" }), [page]));
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find = "Alpha" }), [page]));
        var (deleted, diffs) = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "delete", path = page.Path }), [page]);
        Assert.Equal(CuratorPageAction.Delete, Assert.Single(deleted).Action);
        Assert.Equal(page.Payload.Markdown, Assert.Single(diffs).Markdown);
    }

    [Fact]
    public void GatesFollowAuthorityAndTheTemporalPageDeleteRule()
    {
        var page = Page("projects/harness", "The repository lives on GitHub.");
        var (deleteOperations, deleteDiffs) = MemoryCuratorChangeReview.ParseOperations(Operations(new { action = "delete", path = page.Path }), [page]);
        MemoryCuratorWorker.ParsedCuratorDecision Decision(IReadOnlyList<MemoryEditQueue.CuratorPageOperation> operations,
            MemoryEditQueue.MemoryEditRequest request, string status, string[] paths, params Guid[] suppressed) =>
            new(operations, suppressed) { Outcomes = [new(request.Id, status, "A specific reason.", paths)] };
        var direct = Nomination(MemoryAuthority.Direct);
        // A delete needs newerThanSources for that page (K7 hard gate) and a removed outcome.
        var temporal = Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(direct,
            Decision(deleteOperations, direct, "removed", [page.Path]), deleteDiffs, new Dictionary<string, bool> { [page.Path] = false }));
        Assert.Equal("wiki_change_temporal", Assert.Single(temporal.Issues).Code);
        Assert.Equal("wiki_change_authority", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(direct,
            Decision(deleteOperations, direct, "updated", [page.Path]), deleteDiffs, new Dictionary<string, bool> { [page.Path] = true }))
            .Issues, issue => issue.Path == page.Path).Code);
        MemoryCuratorChangeReview.ValidateGates(direct, Decision(deleteOperations, direct, "removed", [page.Path]), deleteDiffs,
            new Dictionary<string, bool> { [page.Path] = true });
        // The gates hold for observed too (defence in depth; observed is add-only and reaches no change review): it never
        // deletes, removes or suppresses.
        var observed = Nomination(MemoryAuthority.Observed);
        var observedError = Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(observed,
            Decision(deleteOperations, observed, "removed", [page.Path], Guid.NewGuid()), deleteDiffs, new Dictionary<string, bool> { [page.Path] = true }));
        Assert.Equal(3, observedError.Issues.Count(issue => issue.Code == "wiki_change_authority"));
        var (replace, replaceDiffs) = MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = page.Path, find = "GitHub", with = "Forgejo" }), [page]);
        MemoryCuratorChangeReview.ValidateGates(observed, Decision(replace, observed, "updated", [page.Path]), replaceDiffs, new Dictionary<string, bool>());
        // updated needs a replace; an append alone is applied.
        var (append, appendDiffs) = MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "append", path = page.Path, markdown = "More." }), [page]);
        Assert.Equal("wiki_outcome_target", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(direct,
            Decision(append, direct, "updated", [page.Path]), appendDiffs, new Dictionary<string, bool>())).Issues).Code);
        // D13 round 34: an empty replacement is a removal whatever the outcome says, so observed cannot make one.
        var twoFacts = Page("projects/harness", "The repository lives on GitHub. The owner chose GitHub.");
        var (emptied, emptiedDiffs) = MemoryCuratorChangeReview.ParseOperations(Operations(
            new { action = "replace", path = twoFacts.Path, find = " The owner chose GitHub.", with = "" }), [twoFacts]);
        Assert.Equal("wiki_change_authority", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(observed,
            Decision(emptied, observed, "updated", [twoFacts.Path]), emptiedDiffs, new Dictionary<string, bool>())).Issues).Code);
        MemoryCuratorChangeReview.ValidateGates(direct, Decision(emptied, direct, "removed", [twoFacts.Path]), emptiedDiffs, new Dictionary<string, bool>());
        // A replace is updated or removed, never applied; a no-write outcome carries no operation or suppression.
        Assert.Equal("wiki_outcome_target", Assert.Single(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(direct,
            Decision(replace, direct, "applied", [page.Path]), replaceDiffs, new Dictionary<string, bool>())).Issues).Code);
        Assert.Contains(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(direct,
            Decision(append, direct, "not_retained", []), appendDiffs, new Dictionary<string, bool>())).Issues, issue => issue.Code == "wiki_outcome_target");
        // Only direct removes or suppresses (speaker is add-only), so a suppression without a page change (E35) is direct too.
        var speaker = Nomination(MemoryAuthority.Speaker);
        Assert.All(Assert.Throws<WikiEditorialException>(() => MemoryCuratorChangeReview.ValidateGates(speaker,
            Decision([], speaker, "removed", [], Guid.NewGuid()), [], new Dictionary<string, bool>())).Issues,
            issue => Assert.Equal("wiki_change_authority", issue.Code));
        MemoryCuratorChangeReview.ValidateGates(direct, Decision([], direct, "removed", [], Guid.NewGuid()), [], new Dictionary<string, bool>());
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
        Assert.Contains("With authority speaker, observed or reported, never change existing knowledge", MemoryCuratorChangeReview.NominationRules);
        Assert.Contains("fiction_as_fact when in-story material (role-play, pretend or a story) changes real facts", MemoryCuratorSemanticReview.ChangePrompt);
        Assert.Contains(MemoryCuratorChangeReview.NominationRules, MemoryCuratorWorker.SystemPrompt);
        // Speaker and observed are add-only (GB10 round 34 fallbacks): never offered needs_change, a change-stage row is curated additively.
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
        // The change review: replace/append/create/delete and its own statuses.
        var change = MemoryCompletionSchemas.CuratorForRequests(CuratorMode.Change, [other]).Schema;
        Assert.Equal(["replace", "append", "create", "delete"], change.GetProperty("properties").GetProperty("operations").GetProperty("items")
            .GetProperty("anyOf").EnumerateArray().Select(shape => shape.GetProperty("properties").GetProperty("action").GetProperty("const").GetString()));
        Assert.Contains("updated", change.GetProperty("properties").GetProperty("outcomes").GetProperty("items").GetProperty("properties")
            .GetProperty("status").GetProperty("enum").EnumerateArray().Select(status => status.GetString()));
        Assert.Throws<ArgumentException>(() => MemoryCompletionSchemas.CuratorForRequests(CuratorMode.Revision, [other], [other]));
    }

    [Fact]
    public void ReviewCodesAreScopedByModeAndEachHasFeedback()
    {
        Assert.Equal(7, MemoryCuratorSemanticReview.Codes(change: false).Count);
        var change = MemoryCuratorSemanticReview.Codes(change: true);
        Assert.Equal(12, change.Count);
        foreach (var code in new[] { "unsupported_change", "authority_exceeded", "unrelated_knowledge_lost", "older_than_source", "fiction_as_fact", "withdrawn_knowledge_restored" })
        {
            Assert.Contains(code, change);
            Assert.NotEmpty(MemoryCuratorSemanticReview.FeedbackFor(code));
        }
        var rejected = JsonSerializer.Serialize(new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "authority_exceeded" } } } });
        Assert.Equal("authority_exceeded", Assert.Single(MemoryCuratorSemanticReview.Parse(rejected, 1, change: true).Issues).Code);
        Assert.Throws<CuratorReviewProtocolException>(() => MemoryCuratorSemanticReview.Parse(rejected, 1, change: false));
        // The tuned additions-only prompt is unchanged; the change reviewer has its own.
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
