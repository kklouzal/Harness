using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiEditorialTests
{
    [Fact]
    public void MarkdownStructureIgnoresExamplesAndAcceptsReferenceStyleLinks()
    {
        var content = "# Subject\n\n[Database][db]\n\n[db]: wiki:systems/database\n\n`[not a link](wiki:missing)`\n\n```md\n# not a heading\n[x](wiki:also-missing)\n```\n";
        var parsed = MemoryWikiEditorial.Inspect("systems/reporting", "Reporting", content);
        Assert.Equal(new[] { "systems/database" }, parsed.Links);
        Assert.Equal(new[] { "Subject" }, parsed.Headings);
        Assert.DoesNotContain(parsed.Issues, issue => issue.Error);
        Assert.Equal(new[] { "systems/database" }, MemoryWikiEditorial.Inspect("a", "A", "[x](w&#105;ki:systems/database)").Links);
    }

    [Theory]
    [InlineData("[x](wiki:../other)")]
    [InlineData("[x](wiki:Systems/other)")]
    [InlineData("[x](wiki:systems/other#section)")]
    [InlineData("![x](wiki:systems/other)")]
    public void UnsupportedInternalLinkShapesProduceActionableErrors(string body)
    {
        var error = Assert.Single(MemoryWikiEditorial.Inspect("systems/a", "A", body).Issues, issue => issue.Error);
        Assert.Equal("wiki_link_invalid", error.Code);
        Assert.Equal("systems/a", error.Path);
    }

    [Fact]
    public void DatesAndChronologyAreEditorialWarningsNotInventedFactualFailures()
    {
        var parsed = MemoryWikiEditorial.Inspect("history/project", "Project", "# History\n## 2026-01-01\nA\n## 2026-02-01\nB\n## 2026-03-01\nC\n## 2026-04-01\nD");
        Assert.Contains(parsed.Issues, issue => issue.Code == "wiki_timeline_shape" && !issue.Error);
        Assert.DoesNotContain(parsed.Issues, issue => issue.Error);
        Assert.DoesNotContain(MemoryWikiEditorial.Inspect("a", "A", "# Current state\nValid as of 2026-01-01; verification pending.").Issues,
            issue => issue.Code == "wiki_timeline_shape");
    }

    [Fact]
    public void LinkAndStructureInspectionHasBoundedOutputs()
    {
        var content = string.Join('\n', Enumerable.Range(0, 65).Select(i => $"[p{i}](wiki:pages/{i})"));
        var parsed = MemoryWikiEditorial.Inspect("pages/index", "Index", content);
        Assert.Equal(64, parsed.Links.Length);
        Assert.Contains(parsed.Issues, issue => issue.Code == "wiki_link_bound" && issue.Error);
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.Inspect("a", "A", "invalid\0body"));
    }

    [Fact]
    public void RequestCoverageCannotCompleteUnaccountedWork()
    {
        var request = Request();
        var write = new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, "systems/database", "Database", "Current fact.", null, null);
        var decision = new MemoryCuratorWorker.ParsedCuratorDecision([write], [])
        { Outcomes = [new(request.Id, "applied", "The current fact was incorporated.", [write.Path])] };
        MemoryWikiEditorial.ValidateOutcomes([request], decision, []);
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([request, Request()], decision, []));
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([request], decision with { Outcomes = [] }, []));
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([request], decision with { Operations = [] }, []));
    }

    [Fact]
    public void NoOpRemembersNeedKnownPagesOrExplicitNonRetention()
    {
        var request = Request(); var id = Guid.NewGuid(); var at = DateTime.UtcNow;
        var decision = new MemoryCuratorWorker.ParsedCuratorDecision([], [])
        { Outcomes = [new(request.Id, "already_represented", "The supplied complete page already states this fact.", ["facts/editor"])] };
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([request], decision, []));
        MemoryWikiEditorial.ValidateOutcomes([request], decision, [new("facts/editor", id, at)]);
        MemoryWikiEditorial.ValidateOutcomes([request], decision with
        { Outcomes = [new(request.Id, "not_retained", "Only a transient task-progress note.", [])] }, []);
    }

    [Fact]
    public void DirectoryIsNotWriteAuthorityAndContextSelectionFillsHolesWithoutTruncation()
    {
        var large = new string('x', MemoryCuratorWorker.MaxContextUtf8Bytes);
        var pages = Enumerable.Range(0, 21).Select(i => Page($"large/{i}", large)).Append(Page("facts/editor", "The editor is Vim.")).ToArray();
        var supplied = Assert.Single(MemoryCuratorWorker.SelectContextPages(pages));
        Assert.Equal("facts/editor", supplied.Path);
        Assert.Equal("The editor is Vim.", supplied.Payload.Markdown);
        Assert.True(MemoryCuratorWorker.CompletionReserve([Request()], [supplied]) < MemoryCuratorWorker.MaxCompletionTokens);
        Assert.Equal(MemoryCuratorWorker.MaxCompletionTokens, MemoryCuratorWorker.CompletionReserve([Request(new string('z', 32000))], [supplied]));
    }

    [Fact]
    public void ParserPreservesContextRequestAndSpecificOutcomesWithoutInventingTools()
    {
        var id = Guid.NewGuid();
        var fetch = MemoryCuratorWorker.ParseDecision(JsonSerializer.Serialize(new { operations = Array.Empty<object>(), suppressMemoryIds = Array.Empty<string>(), outcomes = Array.Empty<object>(), loadPageIds = new[] { id.ToString("D") } }));
        Assert.Equal(new[] { id }, fetch.LoadPageIds);
        var source = Request();
        var final = MemoryCuratorWorker.ParseDecision(JsonSerializer.Serialize(new { operations = Array.Empty<object>(), suppressMemoryIds = Array.Empty<string>(), loadPageIds = Array.Empty<string>(), outcomes = new[] { new { requestId = source.Id.ToString("D"), status = "not_retained", reason = "Transient progress, not durable knowledge.", pagePaths = Array.Empty<string>() } } }));
        MemoryWikiEditorial.ValidateOutcomes([source], final, []);
        Assert.Equal("not_retained", Assert.Single(final.Outcomes).Status);
    }

    [Fact]
    public void ConsolidationCanReorganizeCompletePagesButCannotRewriteDeletionKeepers()
    {
        var one = Page("systems/database", "Investigated PostgreSQL; selected PostgreSQL; migration is not deployed.");
        var two = Page("systems/notes", "The migration has not been deployed.");
        var replacement = "# Database\n\n## Current state\nPostgreSQL was selected. Production migration is not deployed.";
        string Decision(object[] groups) => JsonSerializer.Serialize(new { groups, updates = new[] { new { pageId = "p1", title = "Database", markdown = replacement } } });
        var result = MemoryMaintenanceCoordinator.ParseConsolidationPlan(Decision([]), [one, two]);
        Assert.Empty(result.Deletes);
        Assert.Equal(one.Id, Assert.Single(result.Updates).PageId);
        Assert.Equal(replacement, result.Updates[0].Markdown);
        var keeper = Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseConsolidationPlan(
            Decision([new { keepPageId = "p1", deletePageIds = new[] { "p2" } }]), [one, two]));
        Assert.Equal("Consolidation updates[0] updates a page kept by a deletion group; a keeper must stay unchanged in that batch.", keeper.Message);
    }

    [Fact]
    public void OversizedLegacyPageCannotBeReplacedFromARestrictedEditorialOperation()
    {
        var page = Page("legacy/large", new string('a', 65537));
        var json = JsonSerializer.Serialize(new { groups = Array.Empty<object>(), updates = new[] { new { pageId = "p1", title = "New title", markdown = "Not a complete representation." } } });
        var oversized = Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseConsolidationPlan(json, [page]));
        Assert.Equal("Consolidation updates[0] updates a source page larger than 65536 bytes.", oversized.Message);
    }

    [Fact]
    public async Task WakeupsCoalesceAndAnEmptyWaitDoesNotCreateMoreWork()
    {
        using var signal = new MemoryWikiWakeSignal();
        signal.Signal(); signal.Signal();
        Assert.True(await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.False(await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.True(MemoryCuratorWorker.Interval <= TimeSpan.FromSeconds(30));
        Assert.True(MemoryCuratorWorker.BatchSize <= MemoryCuratorWorker.MaxOperations);
    }

    [Fact]
    public void DeferredCoverageCannotCommitTheCompletedPartOfAnOrderedBatch()
    {
        var a = Request(); var b = Request();
        var decision = new MemoryCuratorWorker.ParsedCuratorDecision([], [])
        { Outcomes = [new(a.Id, "deferred", "Complete target unavailable.", []), new(b.Id, "deferred", "Ordered batch remains unfinished.", [])] };
        Assert.Throws<MemoryCurationDeferredException>(() => MemoryWikiEditorial.ValidateOutcomes([a, b], decision, []));
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([a, b], decision with
        { Outcomes = [decision.Outcomes[0], new(b.Id, "not_retained", "Must not partly complete the batch.", [])] }, []));
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidateOutcomes([a, b], decision with
        { Operations = [new(CuratorPageAction.Upsert, "facts/value", "Value", "Would be partially written.", null, null)] }, []));
    }

    [Theory]
    [InlineData("wrong_id")]
    [InlineData("wrong_timestamp")]
    [InlineData("existing_as_new")]
    [InlineData("missing_body")]
    [InlineData("delete_missing_body")]
    public void ImmutableContextMistakesReceivePreciseFeedbackBeforeTheCommitAttempt(string mistake)
    {
        var page = Page("systems/database", "Original restriction remains in force.");
        var operation = new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, page.Path,
            page.Title, page.Markdown, page.Id, page.UpdatedAt);
        var supplied = new[] { new MemoryEditQueue.ContextPage(page.Path, page.Id, page.UpdatedAt) };
        operation = mistake switch
        {
            "wrong_id" => operation with { ExistingPageId = Guid.NewGuid() },
            "wrong_timestamp" => operation with { ExistingUpdatedAt = page.UpdatedAt.AddSeconds(-1) },
            "existing_as_new" => operation with { ExistingPageId = null, ExistingUpdatedAt = null },
            "delete_missing_body" => operation with { Action = CuratorPageAction.Delete, Title = null, Markdown = null },
            _ => operation
        };
        if (mistake is "missing_body" or "delete_missing_body") supplied = [];
        var error = Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidatePageReferences([operation], supplied));
        Assert.Contains(mistake.Contains("missing_body", StringComparison.Ordinal) ? "wiki_page_context" : "wiki_page_identity", error.Message);
        Assert.Contains(page.Path, error.Message);
        if (supplied.Length > 0)
        {
            Assert.Contains(page.Id.ToString("D"), error.Message);
            Assert.Contains(MemoryCuratorWorker.CanonicalTimestamp(page.UpdatedAt), error.Message);
        }
        Assert.DoesNotContain(page.Markdown, error.Message);
    }

    [Fact]
    public void ValidCompletePageMutationsAndGenuinelyNewPagesRetainTheirContract()
    {
        var page = Page("systems/database", "Complete known input.");
        var proof = new[] { new MemoryEditQueue.ContextPage(page.Path, page.Id, page.UpdatedAt) };
        MemoryWikiEditorial.ValidatePageReferences([
            new(CuratorPageAction.Upsert, page.Path, page.Title, page.Markdown, page.Id, page.UpdatedAt),
            new(CuratorPageAction.Upsert, "systems/host", "Host", "New supported input.", null, null)], proof);
        MemoryWikiEditorial.ValidatePageReferences([
            new(CuratorPageAction.Delete, page.Path, null, null, page.Id, page.UpdatedAt)], proof);
        MemoryWikiEditorial.ValidatePageReferences([], proof);
        Assert.Throws<WikiEditorialException>(() => MemoryWikiEditorial.ValidatePageReferences([
            new(CuratorPageAction.Delete, "unknown", null, null, null, null)], []));
    }

    [Theory]
    [InlineData("<wiki:systems/database>")]
    [InlineData("<WIKI:systems/database>")]
    [InlineData("[Database](wiki:systems/database) <wiki:systems/database>")]
    public void CommonMarkAutolinksShareCanonicalLinkIdentityAndLimits(string markdown)
    {
        var parsed = MemoryWikiEditorial.Inspect("systems/reporting", "Reporting", markdown);
        Assert.Equal(new[] { "systems/database" }, parsed.Links);
        Assert.DoesNotContain(parsed.Issues, issue => issue.Error);
    }

    [Theory]
    [InlineData("<wiki:../private>")]
    [InlineData("<wiki:Systems/database>")]
    [InlineData("<wiki:systems/database#section>")]
    [InlineData("<wiki:systems/database?query=value>")]
    public void InvalidAutolinksCannotBypassCanonicalTargetValidation(string markdown)
    {
        var parsed = MemoryWikiEditorial.Inspect("systems/reporting", "Reporting", markdown);
        Assert.Empty(parsed.Links);
        Assert.Contains(parsed.Issues, issue => issue.Code == "wiki_link_invalid" && issue.Error);
    }

    [Fact]
    public void LiteralAngleBracketExamplesAreNotWikiReferences()
    {
        var markdown = "`<wiki:missing/inline>`\n\n```markdown\n<wiki:missing/fenced>\n```\n\n"
            + "    <wiki:missing/indented>\n\n<https://example.org/reference>\n\n<person@example.org>";
        var parsed = MemoryWikiEditorial.Inspect("examples/syntax", "Syntax", markdown);
        Assert.Empty(parsed.Links);
        Assert.DoesNotContain(parsed.Issues, issue => issue.Error);
    }

    [Fact]
    public void ExplicitAndAutomaticLinkNodesShareOneFiniteTraversalBudget()
    {
        var markdown = string.Join('\n', Enumerable.Range(0, 65).Select(index => index % 2 == 0
            ? $"<wiki:topics/{index}>" : $"[Topic](wiki:topics/{index})"));
        var parsed = MemoryWikiEditorial.Inspect("topics/index", "Index", markdown);
        Assert.Equal(MemoryWikiEditorial.MaxInternalLinks, parsed.Links.Length);
        Assert.Contains(parsed.Issues, issue => issue.Code == "wiki_link_bound" && issue.Error);
    }

    [Fact]
    public void AutolinkTextParticipatesInDisplayedHeadingAndParagraphComparison()
    {
        var sentence = new string('x', 110) + " Related topic: ";
        var markdown = "# Topic\n\n## <wiki:systems/one>\n\n" + sentence + "<wiki:systems/one>"
            + "\n\n## <wiki:systems/two>\n\n" + sentence + "<wiki:systems/two>";
        var parsed = MemoryWikiEditorial.Inspect("systems/index", "Index", markdown);
        Assert.Equal(new[] { "Topic", "wiki:systems/one", "wiki:systems/two" }, parsed.Headings);
        Assert.DoesNotContain(parsed.Issues, issue => issue.Code is "wiki_repeated_heading" or "wiki_repeated_paragraph");
    }

    [Theory]
    [InlineData("unknown_id")]
    [InlineData("request_id")]
    [InlineData("duplicate")]
    [InlineData("no_supplied_memories")]
    [InlineData("remember_only")]
    public void InvalidSuppressionSelectionReceivesBoundedImmutableViewFeedback(string scenario)
    {
        var request = Request() with { Action = scenario == "remember_only" ? MemoryEditAction.Remember : MemoryEditAction.Revise };
        var known = new MemoryEditQueue.ContextMemory(Guid.NewGuid(), "PRIVATE unrelated input must not appear in the feedback.");
        var supplied = scenario == "no_supplied_memories" ? Array.Empty<MemoryEditQueue.ContextMemory>() : [known];
        var selection = scenario switch
        {
            "request_id" => new[] { request.Id },
            "duplicate" => new[] { known.Id, known.Id },
            "unknown_id" or "no_supplied_memories" => new[] { Guid.NewGuid() },
            _ => new[] { known.Id }
        };
        var error = Assert.Throws<WikiEditorialException>(() =>
            MemoryWikiEditorial.ValidateSuppressions([request], selection, supplied));
        Assert.Contains(scenario == "remember_only" ? "wiki_suppression_action" : "wiki_suppression_identity", error.Message);
        Assert.Contains("No operations were applied", error.Message);
        Assert.DoesNotContain(known.Content, error.Message);
        if (scenario is "unknown_id" or "request_id") Assert.Contains(known.Id.ToString("D"), error.Message);
        Assert.True(Encoding.UTF8.GetByteCount(error.Message) < 1024);
    }

    [Fact]
    public void EmptyOrScopedCorrectionSelectionsRetainTheExistingSuppressionPolicy()
    {
        var remember = Request();
        var revise = Request() with { Action = MemoryEditAction.Revise };
        var forget = Request() with { Action = MemoryEditAction.Forget };
        var known = new MemoryEditQueue.ContextMemory(Guid.NewGuid(), "Supplied original value.");
        MemoryWikiEditorial.ValidateSuppressions([remember], [], []);
        MemoryWikiEditorial.ValidateSuppressions([revise], [known.Id], [known]);
        MemoryWikiEditorial.ValidateSuppressions([forget], [known.Id], [known]);
        MemoryWikiEditorial.ValidateSuppressions([remember, revise], [known.Id], [known]);
        Assert.Equal("Supplied original value.", known.Content);
    }

    private static MemoryWikiStore.WikiPage Page(string path, string markdown) =>
        new(Guid.NewGuid(), path, "Subject", markdown, DateTime.UtcNow, DateTime.UtcNow, 1);
    private static MemoryEditQueue.MemoryEditRequest Request(string content = "The database is PostgreSQL.") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MemoryEditAction.Remember, content, 0,
            DateTime.UtcNow, DateTime.UtcNow, Guid.NewGuid());
}
