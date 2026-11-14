using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryCuratorAppendTests
{
    private const string ExistingBody = "# Deployment\n\nNever deploy without approval.\nThe context is 262144 tokens; keep the 640-token tool budget and a 0.25 s pacing interval.\n中文 café 😀\tPreserve this qualification.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppendPreservesExactExistingBodyTitleAndVersion(bool allowReplacement)
    {
        var context = Context(ExistingBody);
        const string addition = "A new supported preference: use UTC. 日本語 😀";
        var decision = MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = addition }), context, allowReplacement);
        var operation = Assert.Single(decision.Operations);
        Assert.Equal(CuratorPageAction.Upsert, operation.Action);
        Assert.Equal(context[0].Payload.Title, operation.Title);
        Assert.Equal(ExistingBody + "\n\n" + addition, operation.Markdown);
        Assert.Equal(context[0].PageId, operation.ExistingPageId);
        Assert.Equal(context[0].PageUpdatedAt, operation.ExistingUpdatedAt);
        Assert.Equal(ExistingBody, context[0].Payload.Markdown);
    }

    [Fact]
    public void RememberOnlyCannotReplaceOrDeleteExistingKnowledgeButCanCreateNewKnowledge()
    {
        var context = Context(ExistingBody);
        foreach (var proposal in new[]
        {
            Decision(new { action = "upsert", path = "systems/deployment", title = "Deployment", markdown = "Only the newest fact; all prior restrictions are missing." }),
            Decision(new { action = "delete", path = "systems/deployment" }),
            Decision(new { action = "upsert", path = "systems/new-topic", title = "No legacy fallback", markdown = "A new path still requires create in additions_only mode." })
        })
        {
            var error = Assert.Throws<WikiEditorialException>(() =>
                MemoryCuratorWorker.ParseDecision(proposal, context, allowReplacement: false));
            Assert.Contains(error.Issues, issue => issue.Code == "wiki_remember_preservation");
            Assert.Equal(ExistingBody, context[0].Payload.Markdown);
        }
        var created = Assert.Single(MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "create", path = "systems/new-topic", title = "New topic", markdown = "A separately supported new subject." }),
            context, allowReplacement: false).Operations);
        Assert.Null(created.ExistingPageId);
        Assert.Null(created.ExistingUpdatedAt);
    }

    [Fact]
    public void CreateCannotRetargetASuppliedPageAndIsRejectedInRevisionMode()
    {
        var context = Context(ExistingBody);
        var occupied = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "create", path = "systems/deployment", title = "Replacement", markdown = "Must not overwrite old knowledge." }),
            context, allowReplacement: false));
        Assert.Contains(occupied.Issues, issue => issue.Code == "wiki_remember_preservation");
        var wrongMode = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "create", path = "systems/new-topic", title = "New topic", markdown = "Wrong mode." }),
            context, allowReplacement: true));
        Assert.Contains(wrongMode.Issues, issue => issue.Code == "wiki_remember_preservation");
        Assert.Equal(ExistingBody, context[0].Payload.Markdown);
    }

    [Fact]
    public void AuthorizedRevisionAndForgettingStillPermitBoundExistingReplacementAndDeletion()
    {
        var context = Context(ExistingBody);
        const string replacement = "A human-authorized correction replaces the superseded fact.";
        var revised = Assert.Single(MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "upsert", path = "systems/deployment", title = "Current deployment", markdown = replacement }),
            context, allowReplacement: true).Operations);
        Assert.Equal(replacement, revised.Markdown);
        Assert.Equal("Current deployment", revised.Title);
        Assert.Equal(context[0].PageId, revised.ExistingPageId);
        Assert.Equal(context[0].PageUpdatedAt, revised.ExistingUpdatedAt);
        var deleted = Assert.Single(MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "delete", path = "systems/deployment" }), context, allowReplacement: true).Operations);
        Assert.Equal(CuratorPageAction.Delete, deleted.Action);
        Assert.Equal(context[0].PageId, deleted.ExistingPageId);
        Assert.Equal(context[0].PageUpdatedAt, deleted.ExistingUpdatedAt);
    }

    [Fact]
    public void AnAppendNeedsTheCompleteSuppliedBodyAndCannotCreateAnUnknownPath()
    {
        var context = Context(ExistingBody);
        foreach (var supplied in new IReadOnlyList<MemoryCuratorWorker.SelectedContextPage>[] { [], context })
        {
            var error = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision(Decision(
                new { action = "append", path = "directory/metadata-only", markdown = "An addition cannot authorize replacing an unseen page." }), supplied, allowReplacement: false));
            Assert.Contains(error.Issues, issue => issue.Code == "wiki_page_context");
        }
        Assert.Equal(ExistingBody, context[0].Payload.Markdown);
    }

    [Fact]
    public void AppendChecksTheCombinedUtf8SizeAndNeverTruncatesTheSuppliedBodyOrAddition()
    {
        var old = new string('é', 6_000);
        var context = Context(old);
        var addition = new string('x', MemoryWikiValidation.MaxMarkdownBytes - Encoding.UTF8.GetByteCount(old) - 2);
        var exact = Assert.Single(MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = addition }), context, allowReplacement: false).Operations);
        Assert.Equal(MemoryWikiValidation.MaxMarkdownBytes, Encoding.UTF8.GetByteCount(exact.Markdown!));
        Assert.Equal(old + "\n\n" + addition, exact.Markdown);
        var error = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = addition + "x" }), context, allowReplacement: false));
        Assert.Contains(error.Issues, issue => issue.Code == "wiki_append_capacity");
        Assert.Equal(old, context[0].Payload.Markdown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrderedAppendsToTheSameCanonicalPathRetainEveryAdditionAndOneSnapshot(bool allowReplacement)
    {
        var context = Context(ExistingBody);
        var decision = MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "  Systems/Deployment  ", markdown = "First supported fact. 😀" },
            new { action = "append", path = "systems/deployment", markdown = "Second supported fact. 中文" }), context, allowReplacement);
        var combined = Assert.Single(decision.Operations);
        Assert.Equal("systems/deployment", combined.Path);
        Assert.Equal(ExistingBody + "\n\nFirst supported fact. 😀\n\nSecond supported fact. 中文", combined.Markdown);
        Assert.Equal(context[0].Payload.Title, combined.Title);
        Assert.Equal(context[0].PageId, combined.ExistingPageId);
        Assert.Equal(context[0].PageUpdatedAt, combined.ExistingUpdatedAt);
        Assert.Equal(ExistingBody, context[0].Payload.Markdown);
    }

    [Fact]
    public void OrderedAppendsEnforceTheCumulativeUtf8LimitRatherThanOnlyEachAddition()
    {
        var old = new string('é', 6_000);
        var context = Context(old);
        // Distinct halves: the tidy would drop a verbatim repeat of the first.
        var length = (MemoryWikiValidation.MaxMarkdownBytes - Encoding.UTF8.GetByteCount(old) - 4) / 2;
        var half = new string('x', length);
        var other = new string('y', length);
        var exact = Assert.Single(MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = half },
            new { action = "append", path = "systems/deployment", markdown = other }), context, allowReplacement: false).Operations);
        Assert.Equal(MemoryWikiValidation.MaxMarkdownBytes, Encoding.UTF8.GetByteCount(exact.Markdown!));
        Assert.Equal(old + "\n\n" + half + "\n\n" + other, exact.Markdown);
        Assert.True(Encoding.UTF8.GetByteCount(old + "\n\n" + half + "x") < MemoryWikiValidation.MaxMarkdownBytes);
        var overflow = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = half },
            new { action = "append", path = "systems/deployment", markdown = other + "y" }), context, allowReplacement: false));
        Assert.Contains(overflow.Issues, issue => issue.Code == "wiki_append_capacity");
        Assert.Equal(old, context[0].Payload.Markdown);
    }

    [Fact]
    public void AppendStillRejectsMixedKindDuplicatePathsAndExtraOrMissingFields()
    {
        var context = Context(ExistingBody);
        var append = new { action = "append", path = "systems/deployment", markdown = "The new fact." };
        foreach (var proposal in new[]
        {
            Decision(Enumerable.Repeat<object>(append, MemoryCuratorWorker.MaxOperations + 1).ToArray()),
            Decision(append, new { action = "upsert", path = "systems/deployment", title = "Duplicate", markdown = "A contradictory operation." }),
            Decision(new { action = "upsert", path = "systems/deployment", title = "Duplicate", markdown = "A contradictory operation." }, append),
            Decision(append, new { action = "delete", path = "systems/deployment" }),
            Decision(new { action = "delete", path = "systems/deployment" }, append),
            Decision(new { action = "append", path = "systems/deployment", markdown = "New fact.", title = "Invented title" }),
            Decision(new { action = "append", path = "systems/deployment", markdown = "New fact.", existingPageId = context[0].PageId }),
            Decision(new { action = "append", path = "systems/deployment" }),
            Decision(new { action = "append", path = "systems/deployment", markdown = " " })
        })
            Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(proposal, context));
    }

    [Fact]
    public void ACreateCannotShareAPathWithAnotherCreateOrAppendInAdditionsOnlyMode()
    {
        var context = Context(ExistingBody);
        var create = new { action = "create", path = "systems/new", title = "New subject", markdown = "The supported new fact." };
        foreach (var proposal in new[]
        {
            Decision(create, create with { markdown = "A second, different body for the same new path." }),
            Decision(create, new { action = "append", path = "systems/new", markdown = "Must not assume the create was published or supplied." })
        })
        {
            var error = Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(proposal, context, allowReplacement: false));
            Assert.StartsWith("operations[1] (", error.Message);
            Assert.Contains("and operations[0] (create) both target path systems/new.", error.Message);
        }
    }

    // Production 2026-11-14: appends restated sections under headings the page already had, so a page grew as a
    // diary (one heading nine times). The published page is the lossless tidy of the page plus the additions.
    [Fact]
    public void AnAppendPublishesTheTidiedPageAndKeepsTheAdditionsForReview()
    {
        const string old = "# Game\n\n## The Manifold\n- Research costs Insight per tier.\n\n## Combat\nCombat is turn based.\n\n## The Manifold\n- Research costs Insight per tier.\n- Nodes unlock in order.";
        var context = Context(old);
        const string first = "## The Manifold\n- Research costs Insight per tier.\n- A new node: Resonance Lattice.";
        const string second = "## Combat\nCombat is turn based.\n\nBosses have two phases.";
        var decision = MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = first },
            new { action = "append", path = "systems/deployment", markdown = second }), context, allowReplacement: false);
        var operation = Assert.Single(decision.Operations);
        Assert.Equal("# Game\n\n## The Manifold\n- Research costs Insight per tier.\n\n- Nodes unlock in order.\n\n- A new node: Resonance Lattice."
            + "\n\n## Combat\nCombat is turn based.\n\nBosses have two phases.", operation.Markdown);
        Assert.Equal(first + "\n\n" + second, decision.Additions["systems/deployment"]);
        Assert.Equal(context[0].PageId, operation.ExistingPageId);
        Assert.Equal(old, context[0].Payload.Markdown);
    }

    // Capacity applies to the published (tidied) page: an addition that only repeats the page fits even when the
    // plain concatenation would not, and a real overflow still rejects without truncation.
    [Fact]
    public void AppendCapacityIsCheckedOnTheTidiedPage()
    {
        var paragraph = new string('p', 1_000);
        var old = string.Join("\n\n", Enumerable.Range(0, 600).Select(index => paragraph + index.ToString("D3")));
        Assert.True(2L * Encoding.UTF8.GetByteCount(old) + 2 > MemoryWikiValidation.MaxMarkdownBytes);
        var context = Context(old);
        var repeat = string.Join("\n\n", Enumerable.Range(0, 600).Select(index => paragraph + index.ToString("D3")));
        Assert.Equal(old, Assert.Single(MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = repeat }), context, allowReplacement: false).Operations).Markdown);
        var fresh = string.Join("\n\n", Enumerable.Range(0, 600).Select(index => paragraph + "n" + index.ToString("D3")));
        var error = Assert.Throws<WikiEditorialException>(() => MemoryCuratorWorker.ParseDecision(Decision(
            new { action = "append", path = "systems/deployment", markdown = fresh }), context, allowReplacement: false));
        Assert.Contains(error.Issues, issue => issue.Code == "wiki_append_capacity");
    }

    // An addition that is already verbatim on the page still publishes the (possibly unchanged) page as a guarded
    // write, so an applied remember naming it passes outcome validation instead of entering a correction loop.
    [Fact]
    public void AnAllDuplicateAppendStillWritesItsPageForAnAppliedOutcome()
    {
        var context = Context(ExistingBody);
        var requestId = Guid.NewGuid();
        var decision = MemoryCuratorWorker.ParseDecision(JsonSerializer.Serialize(new
        {
            operations = new[] { new { action = "append", path = "systems/deployment", markdown = "Never deploy without approval.\nThe context is 262144 tokens; keep the 640-token tool budget and a 0.25 s pacing interval.\n中文 café 😀\tPreserve this qualification." } },
            suppressMemoryIds = Array.Empty<string>(),
            outcomes = new[] { new { requestId = requestId.ToString("D"), status = "applied", reason = "The fact is on the page.", pagePaths = new[] { "systems/deployment" } } },
            loadPageIds = Array.Empty<string>()
        }), context, allowReplacement: false);
        Assert.Equal(ExistingBody, Assert.Single(decision.Operations).Markdown);
        var request = new MemoryEditQueue.MemoryEditRequest(requestId, Guid.NewGuid(), Guid.NewGuid(), MemoryEditAction.Remember,
            "Never deploy without approval.", 0, DateTime.UtcNow, DateTime.UtcNow, Guid.NewGuid(), MemoryEditOrigin.Dream);
        MemoryWikiEditorial.ValidateOutcomes([request], decision,
            [new(context[0].Path, context[0].PageId, context[0].PageUpdatedAt)]);
    }

    // A verbatim repeat of an operation adds nothing, so it is dropped rather than failing the whole decision
    // (production 2026-11-07: an explicit revise failed all five attempts on a shared path).
    [Fact]
    public void AVerbatimRepeatedOperationIsCollapsedLosslessly()
    {
        var context = Context(ExistingBody);
        var create = new { action = "create", path = "systems/new", title = "New subject", markdown = "The supported new fact." };
        var append = new { action = "append", path = "systems/deployment", markdown = "The new fact." };
        var decision = MemoryCuratorWorker.ParseDecision(Decision(create, append, create), context, allowReplacement: false);
        Assert.Equal(2, decision.Operations.Count);
        Assert.Equal("The supported new fact.", decision.Operations[0].Markdown);
        Assert.Equal(ExistingBody + "\n\nThe new fact.", decision.Operations[1].Markdown);
    }

    // Production 2026-11-07..11-12 (an explicit revise failed ten attempts) and a replay of it: gemma4 rewrote a page as
    // append, delete, then upsert of the same path. Applied in order that leaves the upsert's complete body, which one
    // upsert does while keeping the page's identity; the rejection's correction instead deleted the page.
    [Fact]
    public void ADeleteFollowedByAnUpsertOfTheSamePathIsOneReplacementThatKeepsThePage()
    {
        var context = Context(ExistingBody);
        const string rewritten = "# Deployment\n\nNever deploy without approval. Rewritten with the correction.";
        var replacement = new { action = "upsert", path = "systems/deployment", title = "Deployment", markdown = rewritten };
        var created = new { action = "upsert", path = "systems/audit", title = "Audit", markdown = "A new page." };
        foreach (var proposal in new[]
        {
            Decision(created, new { action = "delete", path = "systems/deployment" }, replacement),
            Decision(created, new { action = "append", path = "systems/deployment", markdown = "An addition." },
                new { action = "delete", path = "systems/deployment" }, replacement)
        })
        {
            var decision = MemoryCuratorWorker.ParseDecision(proposal, context, allowReplacement: true);
            Assert.Equal(2, decision.Operations.Count);
            var page = decision.Operations[1];
            Assert.Equal(CuratorPageAction.Upsert, page.Action);
            Assert.Equal("systems/deployment", page.Path);
            Assert.Equal(rewritten, page.Markdown);
            Assert.Equal(context[0].PageId, page.ExistingPageId);
            Assert.Equal(context[0].PageUpdatedAt, page.ExistingUpdatedAt);
            Assert.DoesNotContain(decision.Operations, operation => operation.Action == CuratorPageAction.Delete);
        }
        // Any other shape on a shared path keeps its rejection; one involving a delete says how to rewrite instead.
        foreach (var proposal in new[]
        {
            Decision(replacement, new { action = "delete", path = "systems/deployment" }),
            Decision(new { action = "delete", path = "systems/deployment" }, replacement,
                new { action = "append", path = "systems/deployment", markdown = "After the rewrite." }),
            Decision(new { action = "delete", path = "systems/deployment" }, new { action = "append", path = "systems/deployment", markdown = "x" })
        })
        {
            var error = Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(proposal, context, allowReplacement: true));
            Assert.Contains("give one upsert with its complete new body at the same path", error.Message);
        }
    }

    private static MemoryCuratorWorker.SelectedContextPage[] Context(string markdown)
    {
        var id = Guid.NewGuid();
        var updatedAt = new DateTime(2026, 10, 30, 12, 34, 56, DateTimeKind.Utc).AddTicks(1234567);
        return [new(id, updatedAt, new(id.ToString("D"), MemoryCuratorWorker.CanonicalTimestamp(updatedAt),
            "systems/deployment", "Deployment 中文 😀", markdown))];
    }

    private static string Decision(params object[] operations) => JsonSerializer.Serialize(new
    {
        operations,
        suppressMemoryIds = Array.Empty<string>()
    });
}
