using System.Net;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryWikiEnhancementPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task DreamSemanticRejectionRepairsOnlyTheProposalAndPublishesAfterTheSecondReviewApproves()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime 中文 😀",
            "Never deploy without human approval. Keep the 640-token budget, 262144-token context and 0.25 s interval.", f.Token);
        await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        var proposals = 0;
        var reviews = 0;
        var order = new List<bool>();
        var handler = new SemanticNativeHandler(async (review, messages, source) =>
        {
            order.Add(review);
            Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
            Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
            if (!review)
            {
                proposals++;
                if (proposals == 2)
                {
                    Assert.Equal(4, messages.GetArrayLength());
                    using var feedback = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
                    Assert.False(feedback.RootElement.GetProperty("applied").GetBoolean());
                    Assert.Contains("wiki_semantic_missing_qualification", feedback.RootElement.GetProperty("error").GetString());
                    Assert.Contains("preferences, plans, partial checks", feedback.RootElement.GetProperty("error").GetString());
                }
                return Decision(source, [New(original.Path, original.Title,
                    proposals == 1 ? "The proposed change is already deployed and universally verified."
                        : "A change is proposed; deployment and production verification remain pending.")], append: true);
            }
            reviews++;
            Assert.Equal(2, messages.GetArrayLength());
            Assert.Single(source.GetProperty("proposedAdditions").EnumerateArray());
            var addition = source.GetProperty("proposedAdditions")[0];
            Assert.Equal(0, addition.GetProperty("operationIndex").GetInt32());
            Assert.Equal("append", addition.GetProperty("operation").GetProperty("action").GetString());
            Assert.Equal(original.Path, addition.GetProperty("operation").GetProperty("path").GetString());
            // The reviewer sees exactly the proposed addition, not the page around it.
            Assert.Equal(proposals == 1 ? "The proposed change is already deployed and universally verified."
                : "A change is proposed; deployment and production verification remain pending.",
                addition.GetProperty("operation").GetProperty("markdown").GetString());
            Assert.Equal(original.Markdown, Assert.Single(source.GetProperty("curator").GetProperty("existingPages").EnumerateArray()).GetProperty("markdown").GetString());
            return reviews == 1
                ? new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "missing_qualification" } } } }
                : SemanticApproval();
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal([false, true, false, true], order);
        Assert.Equal(2, proposals);
        Assert.Equal(2, reviews);
        Assert.Equal(4, handler.Generations);
        Assert.Equal(2, handler.ReviewCounts);
        var stored = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token))!;
        Assert.Equal(original.Id, stored.Id);
        Assert.Equal(original.Title, stored.Title);
        Assert.Equal(original.CreatedAt, stored.CreatedAt);
        Assert.Equal(original.Markdown + "\n\nA change is proposed; deployment and production verification remain pending.", stored.Markdown);
        Assert.Equal(1, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Applied);
        Assert.Equal(0, await f.Value("SELECT attempts FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent"));
    }

    // An append onto a page that already repeats a section publishes the tidied page (repeated sections merged,
    // verbatim repeats dropped) while the semantic review assesses exactly the proposed addition.
    [PostgreSqlFact]
    public async Task ADreamAppendPublishesTheTidiedPageAndTheReviewSeesOnlyTheAddition()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime",
            "# Runtime\n\n## Deployment\n- Never deploy without human approval.\n\n## Budget\nKeep the 640-token budget.\n\n## Deployment\n- Never deploy without human approval.", f.Token);
        await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        const string proposed = "## Deployment\n- Never deploy without human approval.\n- A change is proposed; deployment and production verification remain pending.";
        var reviewed = new List<string?>();
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            if (!review) return Task.FromResult(Decision(source, [New(original.Path, original.Title, proposed)], append: true));
            reviewed.Add(Assert.Single(source.GetProperty("proposedAdditions").EnumerateArray()).GetProperty("operation").GetProperty("markdown").GetString());
            return Task.FromResult(SemanticApproval());
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal([proposed], reviewed);
        var stored = (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token))!;
        Assert.Equal(original.Id, stored.Id);
        Assert.Equal("# Runtime\n\n## Deployment\n- Never deploy without human approval.\n\n"
            + "- A change is proposed; deployment and production verification remain pending.\n\n## Budget\nKeep the 640-token budget.", stored.Markdown);
        Assert.Equal(1, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Applied);
    }

    [PostgreSqlFact]
    public async Task MalformedSemanticReviewFailsClosedWithoutSpendingAProposerCorrection()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the independent deployment guard.", f.Token);
        var request = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        var proposals = 0;
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            if (review) return Task.FromResult<object>(new { assessment = new { approved = true, issues = new[] { new { operationIndex = 0, code = "missing_qualification" } } } });
            proposals++;
            return Task.FromResult(Decision(source, [New(original.Path, original.Title, "The supported addition remains qualified.")], append: true));
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(1, proposals);
        Assert.Equal(2, handler.Generations);
        Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
        var queue = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, queue.Completed);
        Assert.Equal(1, queue.Delayed);
        Assert.Equal("invalid_review_response: Memory semantic reviewer violated its bounded assessment contract: an approval has issues.", await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(1, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    [PostgreSqlTheory]
    [InlineData("second_rejection", "failed", "semantic_review_blocked", 4)]
    [InlineData("deferred", "failed", "semantic_review_blocked", 3)]
    [InlineData("malformed", "failed", "semantic_review_blocked", 3)]
    [InlineData("invalid_review", "pending", "invalid_review_response", 4)]
    public async Task UnresolvedSemanticConcernsStopAutomaticRetriesWithoutReclassifyingReviewerProtocolFailures(
        string correction, string expectedStatus, string expectedError, int expectedCalls)
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime",
            "Keep the deployment guard and the 0.25 s qualification.", f.Token);
        var request = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        var proposals = 0;
        var reviews = 0;
        var handler = new SemanticNativeHandler(async (review, _, source) =>
        {
            Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
            Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
            if (review)
            {
                reviews++;
                if (reviews == 2 && correction == "invalid_review")
                    return new { assessment = new { approved = true, issues = new[] { new { operationIndex = 0, code = "missing_qualification" } } } };
                return new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "missing_qualification" } } } };
            }
            proposals++;
            if (proposals == 2 && correction == "deferred")
                return new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>(),
                    loadPageIds = Array.Empty<string>(),
                    outcomes = source.GetProperty("editRequests").EnumerateArray().Select(item => new
                    { requestId = item.GetProperty("id").GetString(), status = "deferred", reason = "Essential authoritative context remains unavailable.", pagePaths = Array.Empty<string>() }).ToArray()
                };
            if (proposals == 2 && correction == "malformed") return new { unexpected = true };
            return Decision(source, [New(original.Path, original.Title, "A proposed new claim still lacks an essential qualification.")], append: true);
        });
        var worker = SemanticWorker(f, handler);
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, proposals);
        Assert.Equal(expectedCalls, handler.Generations);
        Assert.Equal(expectedCalls - proposals, reviews);
        Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
        Assert.Equal(expectedStatus, await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request)));
        var lastError = Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)));
        if (expectedStatus == "failed")
        {
            // The unresolved concern is named after the fixed diagnostic: a rejection's codes and paths, else the rule.
            Assert.StartsWith(expectedError + ": " + MemoryCuratorWorker.SemanticRejectionDiagnostic + " Unresolved: ", lastError);
            if (correction == "second_rejection")
                Assert.EndsWith($" Unresolved: wiki_semantic_missing_qualification ({original.Path})", lastError);
        }
        else Assert.Equal(expectedError + ": Memory semantic reviewer violated its bounded assessment contract: an approval has issues.", lastError);
        Assert.Equal(1, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(1, await f.Value("SELECT cardinality(evidence_message_ids) FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.IsType<DBNull>(await f.Value("SELECT lease_id FROM memory_write_candidates WHERE id=@id", ("id", request)));
        var queue = await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token);
        Assert.Equal(0, queue.Completed);
        Assert.Equal(expectedStatus == "failed" ? 1 : 0, queue.Failed);
        Assert.Equal(expectedStatus == "pending" ? 1 : 0, queue.Delayed);
        Assert.Equal(0, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(expectedCalls, handler.Generations);
    }

    // Production 2026-11-12/13: a TensorFold attempt that failed by its output was retried with the same input up to five
    // times and failed identically each time. The same input is now not sent again; changed input or a requeue is.
    [PostgreSqlTheory]
    [InlineData("same", "failed", 2)]
    [InlineData("page_changed", "pending", 4)]
    [InlineData("wiki_changed", "pending", 4)]
    [InlineData("context_changed", "pending", 4)]
    [InlineData("requeued", "pending", 4)]
    public async Task AnIdenticalInputThatFailedByItsOutputIsNotSentAgain(string change, string expectedStatus, int expectedGenerations)
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the independent deployment guard.", f.Token);
        var request = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        var handler = new SemanticNativeHandler((review, _, source) => Task.FromResult(review
            ? new { assessment = new { approved = true, issues = new[] { new { operationIndex = 0, code = "missing_qualification" } } } }
            : Decision(source, [New(original.Path, original.Title, "The supported addition remains qualified.")], append: true)));
        var worker = SemanticWorker(f, handler);
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(2, handler.Generations);
        Assert.Equal("invalid_review_response: Memory semantic reviewer violated its bounded assessment contract: an approval has issues.", await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)));
        if (change == "page_changed")
            await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the independent deployment guard. Changed.", f.Token);
        // A write the source does not show (validation and context requests read the whole Wiki): only its revision moves.
        if (change == "wiki_changed")
            await f.Sql("UPDATE agent_memory_wiki_state SET current_revision=current_revision + 1 WHERE owner_user_id=@owner AND agent_id=@agent",
                ("owner", f.Owner), ("agent", f.Agent));
        // TensorFold restarted with another profile: its advertised context (thinking caps, admission) is part of the input.
        // (32,769 keeps every derived thinking budget, so only the advertised context differs.)
        if (change == "context_changed") handler.ContextLength = 32769;
        await f.Sql(change == "requeued"
            ? "UPDATE memory_write_candidates SET available_at=clock_timestamp(), attempts=0 WHERE id=@id"
            : "UPDATE memory_write_candidates SET available_at=clock_timestamp() WHERE id=@id", ("id", request));
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal(expectedGenerations, handler.Generations);
        Assert.Equal(expectedStatus, await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal("invalid_review_response: " + (expectedStatus == "failed"
                // The repeat keeps the earlier attempt's own cause.
                ? MemoryCuratorWorker.RepeatedFailureDiagnostic + " Earlier failure: Memory semantic reviewer violated its bounded assessment contract: an approval has issues."
                : "Memory semantic reviewer violated its bounded assessment contract: an approval has issues."),
            await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(change == "requeued" ? 1 : 2, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));
    }

    // Production 2026-11-05..12: 55 of 64 semantic_review_blocked rows were members of multi-request batches that
    // failed together on one flagged operation. The batch now takes one counted attempt and each member is curated
    // alone: the supported one is published, the unsupported one still fails terminally on its own review.
    [PostgreSqlFact]
    public async Task AnUnresolvedSemanticConcernInABatchRetriesEachRequestAloneInsteadOfFailingEveryMember()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the deployment guard.", f.Token);
        var supported = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true, "Alpha: the guard is a preference.");
        var unsupported = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true, "Beta: an unsupported claim.");
        var batches = new List<int>();
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            if (review)
                return Task.FromResult(source.GetProperty("proposedAdditions").EnumerateArray()
                    .Any(item => item.GetProperty("operation").GetProperty("markdown").GetString()!.Contains("Beta", StringComparison.Ordinal))
                    ? (object)new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "unsupported_claim" } } } }
                    : SemanticApproval());
            var requests = source.GetProperty("editRequests").EnumerateArray().ToArray();
            batches.Add(requests.Length);
            return Task.FromResult(Decision(source, [New(original.Path, original.Title,
                string.Join(" ", requests.Select(request => request.GetProperty("content").GetString())))], append: true));
        });
        var worker = SemanticWorker(f, handler);
        Assert.Equal(2, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal([2, 2], batches);
        foreach (var id in new[] { supported, unsupported })
        {
            Assert.Equal("pending", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", id)));
            Assert.Equal(1, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", id)));
            Assert.Equal("semantic_review_blocked: " + MemoryCuratorWorker.SemanticBatchIsolationDiagnostic,
                await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", id)));
        }
        Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));

        await f.Sql("UPDATE memory_write_candidates SET available_at=clock_timestamp() WHERE owner_user_id=@owner AND agent_id=@agent");
        // Each member is now claimed alone, one Dream batch per sweep: the supported proposal is approved, the other
        // is rejected twice.
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal([2, 2, 1], batches);
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.Equal([2, 2, 1, 1, 1], batches);
        Assert.Equal("curated", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", supported)));
        Assert.Equal("failed", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", unsupported)));
        Assert.Equal("semantic_review_blocked: " + MemoryCuratorWorker.SemanticRejectionDiagnostic + $" Unresolved: wiki_semantic_unsupported_claim ({original.Path})",
            await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", unsupported)));
        Assert.Equal(original.Markdown + "\n\nAlpha: the guard is a preference.", (await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token))!.Markdown);
    }

    [PostgreSqlTheory]
    [InlineData(false, "wiki_context_missing")]
    [InlineData(true, "wiki_context_capacity")]
    public async Task AnExistingLoadTargetChangingAfterSemanticRejectionRemainsARetryableContextFailure(bool grows, string expectedIssue)
    {
        await using var f = await Fixture.Create();
        var target = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "old/canonical", "Unrelated legacy topic", "An older canonical restriction.", f.Token);
        for (var index = 0; index < 22; index++)
            await f.Wiki.UpsertAsync(f.Owner, f.Agent, $"recent/{index}", $"Recent {index}", "Other unrelated information.", f.Token);
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime",
            "The proposed change remains unapproved; retain its deployment guard.", f.Token);
        var request = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        var proposals = 0;
        var handler = new SemanticNativeHandler(async (review, _, source) =>
        {
            Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
            if (review)
                return new { assessment = new { approved = false, issues = new[] { new { operationIndex = 0, code = "missing_qualification" } } } };
            proposals++;
            Assert.DoesNotContain(source.GetProperty("existingPages").EnumerateArray(), page => page.GetProperty("id").GetGuid() == target.Id);
            Assert.Contains(source.GetProperty("pageDirectory").EnumerateArray(), page => page.GetProperty("id").GetGuid() == target.Id);
            if (proposals == 1)
                return Decision(source, [New(original.Path, original.Title, "An incompletely qualified addition.")], append: true);
            if (grows)
                await f.Wiki.UpsertAsync(f.Owner, f.Agent, target.Path, target.Title, new string('x', MemoryCuratorWorker.MaxContextUtf8Bytes), f.Token);
            else
                await f.Sql("DELETE FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND id=@id", ("id", target.Id));
            return new
            {
                operations = Array.Empty<object>(),
                suppressMemoryIds = Array.Empty<string>(),
                outcomes = Array.Empty<object>(),
                loadPageIds = new[] { target.Id.ToString("D") }
            };
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(2, proposals);
        Assert.Equal(3, handler.Generations);
        Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
        Assert.Equal("pending", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", request)));
        var diagnostic = Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.StartsWith("wiki_validation_failed: " + expectedIssue, diagnostic);
        Assert.DoesNotContain("semantic_review_blocked", diagnostic);
        Assert.Equal(1, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
    }

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PageChangesDuringSemanticApprovalRejectTheWholeOtherwiseApprovedProposal(bool recreate, bool rejectedFirst)
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Original observed knowledge.", f.Token);
        var request = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        Guid currentId = original.Id;
        var reviews = 0;
        var handler = new SemanticNativeHandler(async (review, _, source) =>
        {
            if (!review)
            {
                var baseDecision = JsonSerializer.SerializeToElement(Decision(source,
                    [New("systems/new", "New subject", "A sibling create must also roll back."), New(original.Path, original.Title, "A stale addition.")]));
                return new
                {
                    operations = new object[]
                    {
                        new { action = "create", path = "systems/new", title = "New subject", markdown = "A sibling create must also roll back." },
                        new { action = "append", path = original.Path, markdown = "A stale addition." }
                    },
                    outcomes = baseDecision.GetProperty("outcomes"),
                    suppressMemoryIds = Array.Empty<string>(),
                    loadPageIds = Array.Empty<string>()
                };
            }
            reviews++;
            if (reviews == 1 && rejectedFirst)
                return new { assessment = new { approved = false, issues = new[] { new { operationIndex = 1, code = "missing_qualification" } } } };
            Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/new", f.Token));
            if (recreate)
                await f.Sql("DELETE FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND id=@id", ("id", original.Id));
            var current = await f.Wiki.UpsertAsync(f.Owner, f.Agent, original.Path, original.Title, "Human-established current knowledge must win.", f.Token);
            currentId = current.Id;
            if (recreate)
            {
                Assert.NotEqual(original.Id, currentId);
                await f.Sql("UPDATE agent_memory_wiki_pages SET created_at=@created,updated_at=@updated WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent",
                    ("id", currentId), ("created", original.CreatedAt), ("updated", original.UpdatedAt));
            }
            return SemanticApproval();
        });
        Assert.Equal(1, await SemanticWorker(f, handler).ProcessAvailableAsync(f.Token));
        Assert.Equal(rejectedFirst ? 4 : 2, handler.Generations);
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "systems/new", f.Token));
        var preserved = (await f.Wiki.GetAsync(f.Owner, f.Agent, original.Path, f.Token))!;
        Assert.Equal(currentId, preserved.Id);
        Assert.Equal("Human-established current knowledge must win.", preserved.Markdown);
        Assert.Equal("edit_conflict", await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
    }

    [PostgreSqlTheory]
    [InlineData(false, true, "remember", false)]
    [InlineData(true, false, "remember", false)]
    [InlineData(true, false, "revise", false)]
    [InlineData(true, false, "forget", false)]
    [InlineData(true, true, "remember", true)]
    public async Task SemanticReviewDoesNotAddCallsOutsideItsQualifiedDreamAdditionRegion(bool tensorFold, bool dream, string actionValue, bool noOp)
    {
        var action = actionValue switch
        {
            "remember" => MemoryEditAction.Remember,
            "revise" => MemoryEditAction.Revise,
            "forget" => MemoryEditAction.Forget,
            _ => throw new ArgumentException("Invalid fixture action.", nameof(actionValue))
        };
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "A durable retained fact.", f.Token);
        await EnqueueSemanticSourceAsync(f, action, dream, noOp ? original.Markdown : null);
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            Assert.False(review);
            if (noOp)
                return Task.FromResult<object>(new
                {
                    operations = Array.Empty<object>(),
                    suppressMemoryIds = Array.Empty<string>(),
                    loadPageIds = Array.Empty<string>(),
                    outcomes = source.GetProperty("editRequests").EnumerateArray().Select(request => new
                    { requestId = request.GetProperty("id").GetString(), status = "already_represented", reason = "The supplied complete page already represents the fact.", pagePaths = new[] { original.Path } }).ToArray()
                });
            if (action == MemoryEditAction.Forget)
                return Task.FromResult(Decision(source, [new(CuratorPageAction.Delete, original.Path, null, null, original.Id, original.UpdatedAt)]));
            return Task.FromResult(Decision(source, [New(original.Path, original.Title,
                action == MemoryEditAction.Remember ? "A supported qualified addition." : "A human-authorized revised fact.")], append: action == MemoryEditAction.Remember));
        }, requireNativeCounts: tensorFold);
        Assert.Equal(1, await SemanticWorker(f, handler, tensorFold).ProcessAvailableAsync(f.Token));
        Assert.Equal(1, handler.Generations);
        Assert.Equal(0, handler.ReviewCounts);
        Assert.Equal(1, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
        if (action == MemoryEditAction.Forget) Assert.Null(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
        else Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
    }

    [PostgreSqlTheory]
    [InlineData("metadata_throw")]
    [InlineData("metadata_invalid")]
    [InlineData("count_throw")]
    [InlineData("count_invalid")]
    public async Task ReviewerCapabilityProtocolFailuresCannotSpendAProposerRepairOrPublish(string failure)
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "systems/runtime", "Runtime", "Keep the exact deployment guard.", f.Token);
        var request = await EnqueueSemanticSourceAsync(f, MemoryEditAction.Remember, dream: true);
        var handler = new SemanticNativeHandler((review, _, source) =>
        {
            Assert.False(review);
            return Task.FromResult(Decision(source, [New(original.Path, original.Title, "A supported, still-qualified proposal.")], append: true));
        });
        ReviewCapabilityFault? fault = null;
        var worker = MemoryWikiStorePostgreSqlTests.CreateWorker(f.Queue, f.Wiki, f.Owner, handler,
            fixtureAnswersMeasurement: false, providerType: ProviderTypes.TensorFold,
            decorateTensorFold: adapter => fault = new ReviewCapabilityFault(adapter, failure));
        Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
        Assert.NotNull(fault);
        Assert.Equal(1, fault.ProposerGenerations);
        Assert.Equal(0, fault.ReviewerGenerations);
        Assert.Equal(1, fault.MetadataCallsAfterProposal);
        Assert.Equal(1, handler.Generations);
        Assert.Equal(0, handler.ReviewCounts);
        Assert.Equal(original, await f.Wiki.GetByIdAsync(f.Owner, f.Agent, original.Id, f.Token));
        Assert.StartsWith("invalid_review_response: ", Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", request))));
        Assert.Equal(1, await f.Value("SELECT attempts FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.IsType<DBNull>(await f.Value("SELECT curation_outcome FROM memory_write_candidates WHERE id=@id", ("id", request)));
        Assert.Equal(0, (await f.Queue.GetQueueStatusAsync(f.Owner, f.Agent, f.Token)).Completed);
    }

    // The real HTTP adapter still owns every proposer request. Faults are
    // injected only at its Core capability boundary after the proposal, where
    // malformed HTTP transport has already been normalized by the adapter.
    private sealed class ReviewCapabilityFault(TensorFoldProviderAdapter inner, string failure)
        : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability
    {
        private bool proposed;
        private bool faulted;
        public ProviderPluginDescriptor Descriptor { get; } = new(ProviderTypes.TensorFold, "Review capability boundary fixture",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion, []);
        internal int ProposerGenerations { get; private set; }
        internal int ReviewerGenerations { get; private set; }
        internal int MetadataCallsAfterProposal { get; private set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => inner.GetMetadataAsync(provider, token);
        public async Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token)
        {
            if (proposed) MetadataCallsAfterProposal++;
            if (proposed && !faulted && failure.StartsWith("metadata", StringComparison.Ordinal))
            {
                faulted = true;
                if (failure == "metadata_throw") throw new ProviderProtocolException("Reviewer metadata contract failure fixture.");
                var metadata = await inner.GetOrchestrationMetadataAsync(provider, token);
                return metadata with { Capability = metadata.Capability with { ContextMaximum = -1 } };
            }
            return await inner.GetOrchestrationMetadataAsync(provider, token);
        }
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) =>
            inner.CountPromptTokensAsync(provider, messages, choice, token);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            inner.CountPlainPromptTokensAsync(provider, messages, token);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options, CancellationToken token)
        {
            if (options.JsonSchema?.Name == "memory_curator_semantic_review" && !faulted && failure.StartsWith("count", StringComparison.Ordinal))
            {
                faulted = true;
                if (failure == "count_throw") throw new ProviderProtocolException("Reviewer count contract failure fixture.");
                return Task.FromResult(-1);
            }
            return inner.CountPlainPromptTokensAsync(provider, messages, options, token);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int tokens,
            double? temperature, int bytes, HarnessPromptCaching caching, CancellationToken token) =>
            inner.CompleteNonStreamingAsync(provider, messages, tokens, temperature, bytes, caching, token);
        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, int tokens,
            double? temperature, int bytes, HarnessPromptCaching caching, HarnessTextCompletionOptions options, CancellationToken token)
        {
            var review = options.JsonSchema?.Name == "memory_curator_semantic_review";
            if (review) ReviewerGenerations++; else ProposerGenerations++;
            var completion = await inner.CompleteNonStreamingAsync(provider, messages, tokens, temperature, bytes, caching, options, token);
            if (!review) proposed = true;
            return completion;
        }
    }

    private static MemoryCuratorWorker SemanticWorker(Fixture fixture, HttpMessageHandler handler, bool tensorFold = true,
        ChangeProposer changeProposer = MemoryCuratorChangeReview.DefaultProposer) =>
        MemoryWikiStorePostgreSqlTests.CreateWorker(fixture.Queue, fixture.Wiki, fixture.Owner, handler,
            fixtureAnswersMeasurement: !tensorFold, providerType: tensorFold ? ProviderTypes.TensorFold : ProviderTypes.Vllm,
            changeProposer: changeProposer);

    private static async Task<Guid> EnqueueSemanticSourceAsync(Fixture fixture, MemoryEditAction action, bool dream, string? contentOverride = null)
    {
        var content = contentOverride ?? (action == MemoryEditAction.Forget ? "Forget the observed runtime knowledge." : "The proposed change remains a preference; deployment and production verification are pending.");
        var request = await fixture.Queue.EnqueueAsync(fixture.Owner, fixture.Agent, action, content, fixture.Token);
        if (!dream) return request.Id;
        var conversation = Guid.NewGuid();
        var evidence = Guid.NewGuid();
        await fixture.Sql("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Semantic review evidence');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                VALUES(@message,@owner,@conversation,'user',@content,clock_timestamp()-interval '2 days');
            UPDATE memory_write_candidates SET origin='dream', action='nominate', authority='direct', evidence_provenance='[]'::jsonb,evidence_message_ids=ARRAY[@message]
                WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent;
            """, ("conversation", conversation), ("message", evidence), ("content", content), ("id", request.Id));
        return request.Id;
    }

    private static object SemanticApproval() => new { assessment = new { approved = true, issues = Array.Empty<object>() } };

    private sealed class SemanticNativeHandler(Func<bool, JsonElement, JsonElement, Task<object>> response, bool requireNativeCounts = true) : HttpMessageHandler
    {
        private readonly Dictionary<bool, (string Schema, int? Budget)> counted = [];
        internal int Generations { get; private set; }
        internal int ReviewCounts { get; private set; }
        internal int ContextLength { get; set; } = 32768;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models") return NativeResponse(new { data = new[] { new { id = "test-model", max_model_len = ContextLength } } });
            if (path == "/health") return NativeResponse(new { ok = true, backend = "tensorfold", context_length = ContextLength });
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            using var source = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            var review = messages[0].GetProperty("content").GetString() is MemoryCuratorSemanticReview.Prompt or MemoryCuratorSemanticReview.ChangePrompt;
            var schema = body.RootElement.GetProperty("response_format").GetProperty("json_schema");
            // Reviews always think; proposals think on TensorFold (this handler's native counts) in additions-only batches.
            var thinking = body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean();
            Assert.Equal(review || requireNativeCounts && source.RootElement.GetProperty("editMode").GetString() is "additions_only" or "change_review" or "change_edit", thinking);
            var budget = body.RootElement.TryGetProperty("thinking_budget", out var budgetValue) ? budgetValue.GetInt32() : (int?)null;
            if (review)
            {
                Assert.Equal("memory_curator_semantic_review", schema.GetProperty("name").GetString());
                Assert.Equal(ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 32768), budget);
            }
            else
            {
                Assert.Equal(thinking ? ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryCuration, 32768) : null, budget);
                // The two-step change review's locate step returns no outcomes.
                if (schema.GetProperty("name").GetString() != "memory_curator_change_locate")
                    MemoryCuratorWorkerTests.AssertScopedOutcomeIdentities(body.RootElement, source.RootElement);
            }
            if (path == "/v1/tokenize")
            {
                counted[review] = (schema.GetProperty("schema").GetRawText(), budget);
                if (review) ReviewCounts++;
                return NativeResponse(new { harness_tokenizer_version = 1, model = "test-model", context_length = 32768, count = 100 });
            }
            Assert.Equal("/v1/chat/completions", path);
            if (requireNativeCounts)
            {
                Assert.True(counted.TryGetValue(review, out var options));
                Assert.Equal(options.Schema, schema.GetProperty("schema").GetRawText());
                Assert.Equal(options.Budget, budget);
                Assert.Equal("background", body.RootElement.GetProperty("priority").GetString());
            }
            if (review)
                Assert.Equal(ReasoningBudgetPolicy.CompletionAllowance(MemoryCuratorSemanticReview.AnswerTokens, budget), body.RootElement.GetProperty("max_tokens").GetInt32());
            Generations++;
            var result = await response(review, messages, source.RootElement);
            return NativeResponse(new { choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = JsonSerializer.Serialize(result) } } } });
        }
        private static HttpResponseMessage NativeResponse(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
    }
}
