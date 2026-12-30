using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryMaintenanceCoordinatorTests
{
    [Fact]
    public void DreamDecisionIsActionFreeAndAnyOriginMayNominate()
    {
        var user = Message("user", "The dog's name is Frank.");
        var assistant = Message("assistant", "The dog's name changed.");
        // A change is stated in prose and cited; Core, not the model, decides what its evidence may change (design K1/K2).
        var nomination = Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(JsonSerializer.Serialize(new
        {
            memories = new[] { new { content = "The dog's name is now Frank, replacing Rex.", evidenceMessageIds = new[] { "m1" } } }
        }), [user, assistant]));
        Assert.Equal("The dog's name is now Frank, replacing Rex.", nomination.Content);
        Assert.Equal([user.Id], nomination.EvidenceMessageIds);
        Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(JsonSerializer.Serialize(new
        {
            memories = new[] { new { content = "An assistant reported the dog's name changed.", evidenceMessageIds = new[] { "m2" } } }
        }), [user, assistant]));
        // The old shape and an action field are rejected.
        Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseDreamDecision(JsonSerializer.Serialize(new
        {
            memories = new[] { new { action = "revise", content = "x", evidenceMessageIds = new[] { "m1" } } }
        }), [user]));
        Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseDreamDecision(
            "{\"edits\":[]}", [user]));
        Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseDreamDecision(
            "{\"memories\":[],\"extra\":true}", [user]));
        // The schema has no action either.
        var item = MemoryCompletionSchemas.Dream.Schema.GetProperty("properties").GetProperty("memories").GetProperty("items");
        Assert.Equal(["content", "evidenceMessageIds"], item.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain("revise", MemoryMaintenanceCoordinator.DreamMemoryTask, StringComparison.Ordinal);
        Assert.Contains("an assistant correcting its own report is a report", MemoryMaintenanceCoordinator.DreamMemoryTask, StringComparison.Ordinal);
    }

    [Fact]
    public void DreamDecisionRejectsHallucinatedEvidenceAndOversizedContent()
    {
        var message = Message("user", "Durable preference.");
        string Decision(string evidence, string content = "Durable preference.") =>
            JsonSerializer.Serialize(new
            {
                memories = new[]
                {
                    new { content, evidenceMessageIds = new[] { evidence } }
                }
            });

        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(
                Decision("m2"), [message]));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(
                Decision("m1", new string('x', 1_001)), [message]));
    }

    // A repeat says nothing new. Refusing the decision for one threw away every other memory of the page and cost another read of
    // it, and after a second refusal the page was read again in halves.
    [Fact]
    public void DreamDecisionMergesWhatItSaysTwice()
    {
        var messages = Enumerable.Range(0, MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages + 2)
            .Select(index => Message("user", $"Durable fact {index}.")).ToArray();
        string[] Handles(int from, int count) => [.. Enumerable.Range(from, count).Select(index => $"m{index}")];
        var merged = MemoryMaintenanceCoordinator.ParseDreamDecision(JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new { content = "One.", evidenceMessageIds = new[] { "m1", "m2", "m1" } },
                new { content = "Two.", evidenceMessageIds = Handles(1, 16).Append("m16").ToArray() },
                new { content = " One.\n", evidenceMessageIds = new[] { "m2", "m3" } },
                new { content = "Two.", evidenceMessageIds = new[] { "m17" } }
            }
        }), messages);
        Assert.Equal(["One.", "Two."], merged.Select(memory => memory.Content));
        Assert.Equal(messages[..3].Select(message => message.Id), merged[0].EvidenceMessageIds);
        Assert.Equal(messages[..16].Select(message => message.Id), merged[1].EvidenceMessageIds);
    }

    [Fact]
    public void DreamEvidenceIsBoundedByTheGenerationSchemaAndTheParser()
    {
        // A live replay of a real 706-message page was still enumerating
        // evidence ids (81+) in one edit when a 4,096-token cap ended it. The
        // bound must be enforced while decoding, not only after the budget is spent.
        var evidence = MemoryCompletionSchemas.Dream.Schema.GetProperty("properties")
            .GetProperty("memories").GetProperty("items").GetProperty("properties")
            .GetProperty("evidenceMessageIds");
        Assert.Equal(1, evidence.GetProperty("minItems").GetInt32());
        Assert.Equal(MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages,
            evidence.GetProperty("maxItems").GetInt32());
        Assert.Contains("at most sixteen message ids, such as m3, copied exactly from messages[].id", MemoryMaintenanceCoordinator.DreamMemoryTask);
        Assert.Equal(16, MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages);

        var messages = Enumerable.Range(0, MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages + 1)
            .Select(index => Message("user", $"Durable fact {index}.")).ToArray();
        string Decision(int count) => JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new
                {
                    content = "Durable fact.",
                    evidenceMessageIds = messages.Take(count).Select((_, index) => $"m{index + 1}").ToArray()
                }
            }
        });

        var accepted = Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(
            Decision(MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages), messages));
        Assert.Equal(MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages, accepted.EvidenceMessageIds.Count);
        var rejected = Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(
                Decision(MemoryMaintenanceCoordinator.MaxDreamEvidenceMessages + 1), messages));
        Assert.Equal("memories[0].evidenceMessageIds must contain 1 to 16 ids; found 17.", rejected.Message);
    }

    [Fact]
    public void DreamValidationNamesTheFailedRuleWithoutQuotingModelText()
    {
        const string modelText = "MODEL-AUTHORED-PRIVATE-TEXT";
        var user = Message("user", "Durable preference.");
        var assistant = Message("assistant", "A report.");
        string Decision(string content, params string[] evidence) => JsonSerializer.Serialize(new
        {
            memories = new[]
            {
                new { content = "Valid first.", evidenceMessageIds = new[] { "m1" } },
                new { content, evidenceMessageIds = evidence }
            }
        });
        string Rejection(string json) => Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(json, [user, assistant])).Message;

        var cases = new Dictionary<string, string>
        {
            [Decision(modelText, "m3")] =
                "memories[1].evidenceMessageIds[0] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1.",
            [Decision(modelText, Guid.NewGuid().ToString("D"))] =
                "memories[1].evidenceMessageIds[0] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1.",
            [Decision(modelText, "m1", "m1", "m3")] =
                "memories[1].evidenceMessageIds[2] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1.",
            [Decision(modelText + new string('x', 1_000), "m1")] =
                "memories[1].content must be nonempty and at most 1000 Unicode characters.",
            [Decision(" ", "m1")] =
                "memories[1].content must be nonempty and at most 1000 Unicode characters.",
            [Decision(modelText)] =
                "memories[1].evidenceMessageIds must contain 1 to 16 ids; found 0.",
            [Decision(modelText, user.ConversationId.ToString("D"))] =
                "memories[1].evidenceMessageIds[0] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1.",
            [Decision(modelText, "M1")] =
                "memories[1].evidenceMessageIds[0] is not an exact supplied message id: no supplied message has this id; copy one of messages[].id, such as m1."
        };
        foreach (var (json, expected) in cases)
        {
            var message = Rejection(json);
            Assert.Equal(expected, message);
            Assert.DoesNotContain(modelText, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FailureCategorySeparatesAnUnreachableProviderFromContextCapacity()
    {
        // TensorFold metadata/tokenize transport failures arrive wrapped in the
        // context-diagnostic family. A stopped endpoint is not a capacity issue.
        Assert.Equal("provider_transport", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderContextDiagnosticException(
                "TensorFold context metadata or exact prompt counting was unavailable.",
                new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"))));
        Assert.Equal("provider_timeout", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderContextDiagnosticException(
                "TensorFold context metadata or exact prompt counting was unavailable.",
                new TaskCanceledException())));
        Assert.Equal("provider_transport", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderUnavailableException("vLLM completion is unavailable.", new IOException())));
        Assert.Equal("context_unavailable", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderContextUnavailableException(
                "Memory maintenance's actual schema/history request cannot fit; no generation was sent.")));
        Assert.Equal("context_unavailable", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderPromptMeasurementTooLargeException("TensorFold prompt-measurement request exceeded the provider request limit.")));
        Assert.Equal("context_unavailable", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderContextDiagnosticException("TensorFold v1/tokenize failed (HTTP 500).")));
        Assert.Equal("provider_unavailable", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderUnavailableException("Configured memory maintenance provider was unavailable.")));
        Assert.Equal("provider_protocol", MemoryMaintenanceCoordinator.FailureCategory(
            new ProviderProtocolException("Dreaming returned invalid JSON.")));
        Assert.Equal("provider_timeout", MemoryMaintenanceCoordinator.FailureCategory(
            new OperationCanceledException()));
    }

    [Fact]
    public void DreamStagesShareTheContractAndPageSourceByteForByte()
    {
        var at = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
        var run = Guid.NewGuid();
        MemoryMaintenanceStore.DreamMessage[] page =
        [
            new(Guid.NewGuid(), Guid.NewGuid(), "user", "Fix the build.", at),
            new(Guid.NewGuid(), Guid.NewGuid(), "assistant", "Fixed.", at.AddSeconds(1), run)
                { Tools = DreamSkillStage.Outline([("exec", "failed", "make"), ("exec", "succeeded", "make -j4")]) }
        ];
        var source = MemoryMaintenanceCoordinator.SerializeDreamSource(page);
        var requests = new[] { 1, DreamSkillStage.Stage }
            .Select(stage => MemoryMaintenanceCoordinator.DreamMessages(stage, source)).ToArray();
        // The shared prefix: one system contract and one page source (outlines included, no stage field) for all stages.
        Assert.All(requests, request => Assert.Equal(3, request.Length));
        Assert.Single(requests.Select(request => request[0].Content).Distinct());
        Assert.Single(requests.Select(request => request[1].Content).Distinct());
        Assert.Equal(2, requests.Select(request => request[2].Content).Distinct().Count());
        Assert.DoesNotContain("reviewStage", source, StringComparison.Ordinal);
        Assert.Contains("\"tools\":\"exec failed: make\\nexec succeeded: make -j4\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\"tools\"", MemoryMaintenanceCoordinator.SerializeDreamSource(page[..1]), StringComparison.Ordinal);
        // Admission sizes both stages with the longer task, so the stages cut the same chunks.
        Assert.Equal(new[] { 1, DreamSkillStage.Stage }.Max(stage =>
                System.Text.Encoding.UTF8.GetByteCount(MemoryMaintenanceCoordinator.DreamTask(stage))),
            System.Text.Encoding.UTF8.GetByteCount(MemoryMaintenanceCoordinator.DreamTask(MemoryMaintenanceCoordinator.DreamPageSizingStage)));
    }

    [Fact]
    public void AdmissionByteBoundCountsInstructionsLikeThePreGenerationGuard()
    {
        var limit = HarnessProviderLimits.MaxAggregateContextContentBytes;
        var instructionBytes = System.Text.Encoding.UTF8.GetByteCount(
            MemoryMaintenanceCoordinator.ConsolidationSystemPrompt);
        Assert.Equal(MemoryMaintenanceCoordinator.MaxSourceUtf8Bytes, limit);
        Assert.False(MemoryMaintenanceCoordinator.FitsContentBound(
            MemoryMaintenanceCoordinator.ConsolidationSystemPrompt,
            new string('x', MemoryMaintenanceCoordinator.MaxSourceUtf8Bytes)));
        Assert.True(MemoryMaintenanceCoordinator.FitsContentBound(
            MemoryMaintenanceCoordinator.ConsolidationSystemPrompt,
            new string('x', limit - instructionBytes)));
        Assert.False(MemoryMaintenanceCoordinator.FitsContentBound(
            MemoryMaintenanceCoordinator.ConsolidationSystemPrompt,
            new string('x', limit - instructionBytes + 1)));
    }

    [Fact]
    public void ConsolidationDecisionIsDeletionOnlyScopedAndDisjoint()
    {
        var pages = new[] { Page("one"), Page("two"), Page("three") };
        var valid = JsonSerializer.Serialize(new
        {
            groups = new[]
            {
                new
                {
                    keepPageId = "p1",
                    deletePageIds = new[] { "p2" }
                }
            }
        });
        Assert.Equal([pages[1].Id],
            MemoryMaintenanceCoordinator.ParseConsolidationDecision(valid, pages));

        var deletesKeep = JsonSerializer.Serialize(new
        {
            groups = new[]
            {
                new
                {
                    keepPageId = "p1",
                    deletePageIds = new[] { "p1" }
                }
            }
        });
        // A group that deletes only its own keeper keeps that page: it deletes nothing (a live gemma4 replay sent one per page).
        Assert.Empty(MemoryMaintenanceCoordinator.ParseConsolidationDecision(deletesKeep, pages));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationDecision(
                "{\"groups\":[],\"operations\":[]}", pages));

        // Each rejection names the rule it broke, for the one correction.
        string Rejection(object groups) => Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationDecision(
                JsonSerializer.Serialize(new { groups }), pages)).Message;
        var one = "p1";
        var two = "p2";
        Assert.Equal("Memory consolidation returned an invalid page id: groups[0].deletePageIds[1] is both kept and deleted in this decision; a deleted page's content must remain on an unchanged kept page.",
            Rejection(new[] { new { keepPageId = one, deletePageIds = new[] { two, one } } }));
        Assert.Equal("Memory consolidation returned an invalid group: groups[1].keepPageId is both kept and deleted in this decision; a deleted page's content must remain on an unchanged kept page.",
            Rejection(new[] { new { keepPageId = one, deletePageIds = new[] { two } },
                new { keepPageId = two, deletePageIds = new[] { "p3" } } }));
        Assert.Equal("Memory consolidation returned an invalid page id: groups[1].deletePageIds[0] is both kept and deleted in this decision; a deleted page's content must remain on an unchanged kept page.",
            Rejection(new[] { new { keepPageId = one, deletePageIds = new[] { two } },
                new { keepPageId = "p3", deletePageIds = new[] { one } } }));
        // A self-only group keeps its page, so another group deleting that page is a contradiction in either order.
        Assert.Equal("Memory consolidation returned an invalid page id: groups[1].deletePageIds[0] is both kept and deleted in this decision; a deleted page's content must remain on an unchanged kept page.",
            Rejection(new[] { new { keepPageId = one, deletePageIds = new[] { one } },
                new { keepPageId = two, deletePageIds = new[] { one } } }));
        Assert.Equal("Memory consolidation returned an invalid group: groups[1].keepPageId is both kept and deleted in this decision; a deleted page's content must remain on an unchanged kept page.",
            Rejection(new[] { new { keepPageId = two, deletePageIds = new[] { one } },
                new { keepPageId = one, deletePageIds = new[] { one } } }));
        // A repeated keeper or deletion restates the same plan (production 2026-11-11/12: "groups[1].deletePageIds[0]
        // already appears earlier" kept a target unchanged and once failed its run); it is merged, not rejected.
        Assert.Equal([pages[1].Id, pages[2].Id], MemoryMaintenanceCoordinator.ParseConsolidationDecision(JsonSerializer.Serialize(new
        {
            groups = new[] { new { keepPageId = one, deletePageIds = new[] { two, two } },
                new { keepPageId = one, deletePageIds = new[] { "p3", two } } }
        }), pages));
        Assert.Equal("Memory consolidation returned an invalid group: groups[0].keepPageId is not the id of a supplied page; copy one of pages[].id, such as p1.",
            Rejection(new[] { new { keepPageId = "p4", deletePageIds = new[] { two } } }));
        Assert.Equal("Memory consolidation returned an invalid group: groups[0].keepPageId is not the id of a supplied page; copy one of pages[].id, such as p1.",
            Rejection(new[] { new { keepPageId = one.ToUpperInvariant(), deletePageIds = new[] { two } } }));
        Assert.Equal("Memory consolidation returned an invalid group: groups[0].deletePageIds must be a nonempty array.",
            Rejection(new[] { new { keepPageId = one, deletePageIds = Array.Empty<string>() } }));
        Assert.Equal("Memory consolidation returned an invalid group: groups[0] must contain exactly keepPageId and deletePageIds.",
            Rejection(new[] { new { keepPageId = one } }));
    }

    // The plan's output reserve fits the replacements it may write: the fixed 4,096 tokens could not hold one
    // replacement of a 16 KiB page (production: one agent's consolidation exhausted it on every attempt for a week).
    [Fact]
    public void ConsolidationPlanReserveFitsItsLargestPossibleReplacements()
    {
        MemoryWikiStore.WikiPage Sized(int bytes) => Page("p", markdown: new string('x', bytes));
        Assert.Equal(MemoryMaintenanceCoordinator.ConsolidationCompletionTokens,
            MemoryMaintenanceCoordinator.ConsolidationPlanReserve([Sized(100), Sized(200)]));
        Assert.Equal(2048 + 9_000 + 8_000 + 7_000,
            MemoryMaintenanceCoordinator.ConsolidationPlanReserve([Sized(9_000), Sized(8_000), Sized(7_000), Sized(6_000), Sized(70_000)]));
        Assert.Equal(MemoryMaintenanceCoordinator.MaxConsolidationPlanCompletionTokens,
            MemoryMaintenanceCoordinator.ConsolidationPlanReserve([Sized(52_830), Sized(16_218), Sized(15_727)]));
    }

    [Fact]
    public void ConsolidationChunkDecisionRequiresOneExactBoolean()
    {
        Assert.True(MemoryMaintenanceCoordinator.ParseConsolidationChunkDecision(
            "{\"covered\":true}"));
        Assert.False(MemoryMaintenanceCoordinator.ParseConsolidationChunkDecision(
            "{\"covered\":false}"));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationChunkDecision(
                "{\"covered\":true,\"extra\":false}"));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationChunkDecision(
                "{\"covered\":\"yes\"}"));
    }

    [Fact]
    public void ExactDuplicateDetectionKeepsOldestAndRequiresSameTitleAndBody()
    {
        var timestamp = DateTime.UtcNow;
        var oldest = Page("old", "Title", "same\r\nbody", timestamp);
        var duplicate = Page("new", " title ", "same\nbody ", timestamp.AddMinutes(1));
        var legacyLineEnding = Page(
            "legacy", "TITLE", "same\rbody", timestamp.AddMinutes(2));
        var complementary = Page("other", "Other", "same\nbody", timestamp.AddMinutes(2));

        Assert.Equal([duplicate.Id, legacyLineEnding.Id],
            MemoryMaintenanceCoordinator.ExactDuplicateDeletes(
                [duplicate, legacyLineEnding, complementary, oldest]));
    }

    [Fact]
    public void ByteAdmissionUsesWholeItemsAndNeverCrossesItsBound()
    {
        var first = Message("user", "first");
        var oversized = Message("user", new string('x', MemoryMaintenanceCoordinator.MaxSourceUtf8Bytes));
        var selected = MemoryMaintenanceCoordinator.LargestByteBoundedDreamPrefix(
            [first, oversized, Message("user", "later")]);
        Assert.Equal([first.Id], selected.Select(message => message.Id));
        Assert.Empty(MemoryMaintenanceCoordinator.LargestByteBoundedDreamPrefix([oversized]));

        var page = Page("small");
        var oversizedPage = Page("huge", markdown:
            new string('x', MemoryMaintenanceCoordinator.MaxSourceUtf8Bytes));
        Assert.Equal([page.Id], MemoryMaintenanceCoordinator.LargestByteBoundedPagePrefix(
            [page, oversizedPage]).Select(item => item.Id));
    }

    // Admission sums each element once instead of reserializing every prefix. Its bound must still be the exact
    // length of the serialized source: this independent oracle builds the same JSON document whole.
    [Fact]
    public void ByteAdmissionMatchesTheWholeSerializedSourceAtItsExactBound()
    {
        var at = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
        var contents = new[] { "plain", "quote \" and \\ backslash", "line\nbreak\ttab", "é ü 漢字 🙂", "<tag>&amp;", "\u0001 control" };
        var messages = Enumerable.Range(0, 300).Select(index => new MemoryMaintenanceStore.DreamMessage(
            Guid.NewGuid(), Guid.NewGuid(), index % 3 == 0 ? "assistant" : "user", contents[index % contents.Length],
            at.AddSeconds(index))
        { Origin = index % 5 == 0 ? "scheduled_request" : index % 3 == 0 ? "assistant_report" : "user_request" }).ToList();
        static int SourceBytes(IEnumerable<MemoryMaintenanceStore.DreamMessage> messages) =>
            System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new
            {
                messages = messages.Select((message, index) => new Dictionary<string, string>
                {
                    ["id"] = $"m{index + 1}",
                    ["role"] = message.Role,
                    ["origin"] = message.Origin,
                    ["createdAt"] = message.CreatedAt.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["content"] = message.Content
                })
            }));

        // A last message whose padding makes the whole source exactly MaxSourceUtf8Bytes long.
        var last = messages[0] with { Id = Guid.NewGuid(), Content = "" };
        var padding = MemoryMaintenanceCoordinator.MaxSourceUtf8Bytes - SourceBytes([.. messages, last]);
        Assert.True(padding > 0);
        var exact = last with { Content = new string('x', padding) };
        Assert.Equal(MemoryMaintenanceCoordinator.MaxSourceUtf8Bytes, SourceBytes([.. messages, exact]));
        Assert.Equal(messages.Count + 1,
            MemoryMaintenanceCoordinator.LargestByteBoundedDreamPrefix([.. messages, exact, Message("user", "after")]).Count);

        // One more byte crosses the bound, so that message and everything after it stay out.
        var over = exact with { Content = exact.Content + "x" };
        Assert.Equal(messages.Select(message => message.Id),
            MemoryMaintenanceCoordinator.LargestByteBoundedDreamPrefix([.. messages, over, Message("user", "after")])
                .Select(message => message.Id));
    }

    [Fact]
    public void PageBoundariesKeepACompleteRunTogetherWhenEarlierWorkFits()
    {
        var firstRun = Guid.NewGuid();
        var secondRun = Guid.NewGuid();
        var messages = new[]
        {
            Message("user", "first") with { RunId = firstRun },
            Message("assistant", "answer") with { RunId = firstRun },
            Message("user", "second") with { RunId = secondRun },
            Message("assistant", "answer") with { RunId = secondRun }
        };

        Assert.Equal(2,
            MemoryMaintenanceCoordinator.PreserveCompleteTurnBoundary(messages, 3));
        Assert.Equal(1,
            MemoryMaintenanceCoordinator.PreserveCompleteTurnBoundary(messages[2..], 1));
        Assert.Equal(4,
            MemoryMaintenanceCoordinator.PreserveCompleteTurnBoundary(messages, 4));
    }

    [Fact]
    public void DreamEvidenceHandlesMapBackToTheSuppliedMessagesInOrder()
    {
        var messages = new[] { Message("user", "one"), Message("user", "two"), Message("user", "three") };
        var edit = Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(JsonSerializer.Serialize(new
        {
            memories = new[] { new { content = "Fact.", evidenceMessageIds = new[] { "m3", "m1" } } }
        }), messages));
        Assert.Equal([messages[2].Id, messages[0].Id], edit.EvidenceMessageIds);
        // A real message UUID is not a handle: only the supplied chunk-local ids resolve.
        Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseDreamDecision(
            JsonSerializer.Serialize(new
            {
                memories = new[] { new { content = "Fact.", evidenceMessageIds = new[] { messages[0].Id.ToString("D") } } }
            }), messages));
    }

    [Fact]
    public void ConsolidationHandlesMapBackToSuppliedPagesAndEachUpdateRuleNamesItself()
    {
        var pages = new[] { Page("one"), Page("two"), Page("three"), Page("four") };
        Assert.Equal([pages[2].Id, pages[0].Id], MemoryMaintenanceCoordinator.ParseConsolidationDecision(
            JsonSerializer.Serialize(new { groups = new[] { new { keepPageId = "p2", deletePageIds = new[] { "p3", "p1" } } } }),
            pages));

        string Plan(object groups, params object[] updates) => JsonSerializer.Serialize(new { groups, updates });
        var plan = MemoryMaintenanceCoordinator.ParseConsolidationPlan(
            Plan(new[] { new { keepPageId = "p1", deletePageIds = new[] { "p2" } } },
                new { pageId = "p3", title = "Title", markdown = "# Body\n\nReorganized." }), pages);
        Assert.Equal([pages[1].Id], plan.Deletes);
        Assert.Equal(pages[2].Id, Assert.Single(plan.Updates).PageId);

        string Rejection(string json) => Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationPlan(json, pages)).Message;

        // A live gemma4 replay (2026-11-12) "reorganized" 16 KiB and 53 KiB pages into 5 KiB and 3 KiB summaries and
        // proposed deleting large pages into a 3 KiB keeper; both rules then passed. An update keeps every word of its
        // page, and a deleted page's numbers, dates and versions must be on its keeper.
        var rich = new[] { Page("game", markdown: "Level cap 60. Prestige unlocks at level 50 in v2.3."), Page("short", markdown: "Prestige exists.") };
        Assert.Equal("Consolidation updates[0] drops 9 distinct words of p1 (51 bytes became 17). An update only reorganizes a page: keep every sentence, word, number and qualification of the source, or leave the page out of updates.",
            Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseConsolidationPlan(
                Plan(Array.Empty<object>(), new { pageId = "p1", title = "Game", markdown = "# Game\n\nPrestige." }), rich)).Message);
        Assert.Equal("Consolidation groups[0] deletes p1, but 4 distinct numbers, dates or versions on it are not on its keeper p2; delete a page only when the unchanged keeper already states all of its knowledge, otherwise keep both pages.",
            Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseConsolidationPlan(
                Plan(new[] { new { keepPageId = "p2", deletePageIds = new[] { "p1" } } }), rich)).Message);
        Assert.Equal([rich[1].Id], MemoryMaintenanceCoordinator.ParseConsolidationPlan(
            Plan(new[] { new { keepPageId = "p1", deletePageIds = new[] { "p2" } } }), rich).Deletes);
        var deletion = new[] { new { keepPageId = "p1", deletePageIds = new[] { "p2" } } };
        Assert.Equal("Consolidation updates[0] pageId is not the id of a supplied page; copy one of pages[].id, such as p1.",
            Rejection(Plan(Array.Empty<object>(), new { pageId = "p5", title = "T", markdown = "M" })));
        Assert.Equal("Consolidation updates[1] updates the same page as an earlier update.",
            Rejection(Plan(Array.Empty<object>(), new { pageId = "p3", title = "T", markdown = "Body M" },
                new { pageId = "p3", title = "T", markdown = "Body N" })));
        Assert.Equal("Consolidation updates[0] updates a page this batch deletes.",
            Rejection(Plan(deletion, new { pageId = "p2", title = "T", markdown = "M" })));
        Assert.Equal("Consolidation updates[0] must contain exactly a string pageId, title and markdown.",
            Rejection(Plan(Array.Empty<object>(), new { pageId = "p3", title = "T" })));
    }

    [Fact]
    public void ConsolidationSchemaCannotDecodeAKeepOnlyGroup()
    {
        var deletes = MemoryCompletionSchemas.Consolidation.Schema.GetProperty("properties")
            .GetProperty("groups").GetProperty("items").GetProperty("properties")
            .GetProperty("deletePageIds");
        Assert.Equal(1, deletes.GetProperty("minItems").GetInt32());
        Assert.Equal(MemoryMaintenanceCoordinator.MaxConsolidationDeletes,
            deletes.GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public void PromptTokenLimitLeavesOnlyTheCompletionAndFeedbackReserve()
    {
        // A correction that cannot also fit narrows the chunk instead of shrinking every prompt.
        Assert.Equal(262_144 - 16_384 - MemoryMaintenanceCoordinator.CorrectionFeedbackReserveTokens,
            MemoryMaintenanceCoordinator.PromptTokenLimit(262_144, 16_384));
        Assert.Equal(32_768 - 4_096 - MemoryMaintenanceCoordinator.CorrectionFeedbackReserveTokens,
            MemoryMaintenanceCoordinator.PromptTokenLimit(32_768, 4_096));
        Assert.Equal(0, MemoryMaintenanceCoordinator.PromptTokenLimit(16_384, 16_384));
        Assert.Equal(0, MemoryMaintenanceCoordinator.PromptTokenLimit(1, int.MaxValue));
    }

    [Fact]
    public void MemoryMaintenanceReasoningBudgetIsAClampedShareOfContext()
    {
        Assert.Equal(65_536 * 8 / 100,
            ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 65_536));
        Assert.Equal(8_192, ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 262_144));
        Assert.Equal(2_048, ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 8_192));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, 0));
        Assert.Equal(4_096, ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryCuration, 262_144));
        Assert.Equal(32_768 * 8 / 100, ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryCuration, 32_768));
        Assert.Equal(2_048, ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryCuration, 8_192));
    }

    private static MemoryMaintenanceStore.DreamMessage Message(string role, string content) =>
        new(Guid.NewGuid(), Guid.NewGuid(), role, content, DateTime.UtcNow);

    private static MemoryWikiStore.WikiPage Page(
        string path,
        string title = "Title",
        string markdown = "Body",
        DateTime? createdAt = null)
    {
        var created = createdAt ?? DateTime.UtcNow;
        return new MemoryWikiStore.WikiPage(
            Guid.NewGuid(), path, title, markdown, created, created);
    }

    // C-DREAM-2 equivalence: the page selection against the batch-by-batch form it replaced, kept here as the oracle
    // (it counted the whole selection after every batch). Random transcripts mix turn groups, run-less messages, sizes
    // that reach the 1 MiB byte bound, early and late ends, and monotone token weights with a random limit.
    [Fact]
    public async Task DreamPageSelectionMatchesTheBatchByBatchSelection()
    {
        var random = new Random(20261106);
        long oldCounts = 0, newCounts = 0, oldCountedMessages = 0, newCountedMessages = 0;
        var maxOld = 0; var maxNew = 0; var moreCounts = 0; var moreMessages = 0;
        const int cases = 400;
        for (var trial = 0; trial < cases; trial++)
        {
            var total = random.Next(0, 5) == 0 ? random.Next(0, 300) : random.Next(300, 6000);
            var large = random.Next(0, 3) == 0;
            var messages = new List<MemoryMaintenanceStore.DreamMessage>(total);
            Guid? run = null;
            var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var index = 0; index < total; index++)
            {
                if (random.Next(0, 4) == 0) run = random.Next(0, 5) == 0 ? null : Guid.NewGuid();
                var length = large ? random.Next(1, 40_000) : random.Next(1, 400);
                messages.Add(new(Guid.NewGuid(), Guid.Empty, index % 2 == 0 ? "user" : "assistant",
                    new string((char)('a' + index % 26), length), at = at.AddSeconds(1), run));
            }
            var weights = messages.Select(message => 1 + message.Content.Length / random.Next(2, 6)).ToArray();
            var limit = random.Next(0, 6) == 0 ? int.MaxValue : random.Next(1, weights.Sum() + 2);
            var (countsBefore, messagesBefore, newBefore, newMessagesBefore) = (oldCounts, oldCountedMessages, newCounts, newCountedMessages);
            var expected = await Select(oldForm: true);
            var actual = await Select(oldForm: false);
            if (newCounts - newBefore > oldCounts - countsBefore) moreCounts++;
            if (newCountedMessages - newMessagesBefore > oldCountedMessages - messagesBefore) moreMessages++;
            Assert.True(expected == actual, $"trial {trial}: old {expected}, new {actual}, total {total}, limit {limit}");

            async Task<int> Select(bool oldForm)
            {
                var selected = new List<MemoryMaintenanceStore.DreamMessage>();
                var counts = 0;
                Task<MemoryMaintenanceStore.DreamMessageBatch> Fetch(int count)
                {
                    var page = messages.Skip(selected.Count).Take(count).ToArray();
                    return Task.FromResult(new MemoryMaintenanceStore.DreamMessageBatch(page, selected.Count + page.Length < messages.Count));
                }
                Task<bool> Fits(int length)
                {
                    counts++;
                    if (oldForm) oldCountedMessages += length; else newCountedMessages += length;
                    return Task.FromResult(weights.Take(length).Sum() <= limit);
                }
                var result = oldForm ? await OldSelection(selected, Fetch, Fits)
                    : await MemoryMaintenanceCoordinator.SelectDreamPagePrefixAsync(selected, Fetch, Fits);
                if (oldForm) { oldCounts += counts; maxOld = Math.Max(maxOld, counts); }
                else { newCounts += counts; maxNew = Math.Max(maxNew, counts); }
                return result;
            }
        }
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Dream page counts over {cases} transcripts: old {oldCounts} (max {maxOld}, {oldCountedMessages} messages counted), new {newCounts} (max {maxNew}, {newCountedMessages} messages counted); transcripts where new used more counts {moreCounts}, more counted messages {moreMessages}");
        // Never more remote counts for any transcript (the galloping search), and fewer in total.
        Assert.Equal(0, moreCounts);
        Assert.True(newCounts < oldCounts);
    }

    private static async Task<int> OldSelection(List<MemoryMaintenanceStore.DreamMessage> selected,
        Func<int, Task<MemoryMaintenanceStore.DreamMessageBatch>> fetch, Func<int, Task<bool>> fits)
    {
        while (selected.Count < MemoryMaintenanceCoordinator.MaxDreamPageMessages)
        {
            var batch = await fetch(Math.Min(MemoryMaintenanceCoordinator.DreamCandidateFetchSize,
                MemoryMaintenanceCoordinator.MaxDreamPageMessages - selected.Count));
            selected.AddRange(batch.Messages);
            if (selected.Count == 0) return 0;
            var byteFitting = MemoryMaintenanceCoordinator.LargestByteBoundedDreamPrefix(selected).Count;
            if (byteFitting < selected.Count)
                return MemoryMaintenanceCoordinator.PreserveCompleteTurnBoundary(selected, Math.Max(1, byteFitting));
            int fitting;
            if (await fits(selected.Count)) fitting = selected.Count;
            else
            {
                var low = 1; var high = selected.Count - 1; fitting = 0;
                while (low <= high)
                {
                    var middle = low + (high - low) / 2;
                    if (await fits(middle)) { fitting = middle; low = middle + 1; }
                    else high = middle - 1;
                }
            }
            fitting = MemoryMaintenanceCoordinator.PreserveCompleteTurnBoundary(selected, fitting);
            if (fitting < selected.Count) return Math.Max(1, fitting);
            if (!batch.HasMore || batch.Messages.Count == 0) break;
        }
        return selected.Count;
    }
}
