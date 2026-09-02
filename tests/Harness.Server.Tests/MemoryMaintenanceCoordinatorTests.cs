using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryMaintenanceCoordinatorTests
{
    [Fact]
    public void DreamDecisionRequiresExactGroundedShapeAndUserEvidenceForRetractions()
    {
        var user = Message("user", "The dog's name is Frank.");
        var assistant = Message("assistant", "The dog's name changed.");
        var json = JsonSerializer.Serialize(new
        {
            edits = new[]
            {
                new
                {
                    action = "revise",
                    content = "The dog's name is Frank.",
                    evidenceMessageIds = new[] { user.Id.ToString("D") }
                }
            }
        });

        var edit = Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(
            json, [user, assistant]));
        Assert.Equal(MemoryEditAction.Revise, edit.Action);
        Assert.Equal([user.Id], edit.EvidenceMessageIds);

        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(JsonSerializer.Serialize(new
            {
                edits = new[]
                {
                    new
                    {
                        action = "forget",
                        content = "Forget the prior dog name.",
                        evidenceMessageIds = new[] { assistant.Id.ToString("D") }
                    }
                }
            }), [user, assistant]));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(
                "{\"edits\":[],\"extra\":true}", [user]));
    }

    [Fact]
    public void DreamDecisionRejectsHallucinatedEvidenceDuplicatesAndOversizedContent()
    {
        var message = Message("user", "Durable preference.");
        string Decision(string evidence, string content = "Durable preference.") =>
            JsonSerializer.Serialize(new
            {
                edits = new[]
                {
                    new { action = "remember", content, evidenceMessageIds = new[] { evidence } }
                }
            });

        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(
                Decision(Guid.NewGuid().ToString("D")), [message]));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(
                Decision(message.Id.ToString("D"), new string('x', 1_001)), [message]));
        var duplicate = JsonSerializer.Serialize(new
        {
            edits = Enumerable.Repeat(new
            {
                action = "remember",
                content = "Durable preference.",
                evidenceMessageIds = new[] { message.Id.ToString("D") }
            }, 2)
        });
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(duplicate, [message]));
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
                    keepPageId = pages[0].Id.ToString("D"),
                    deletePageIds = new[] { pages[1].Id.ToString("D") }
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
                    keepPageId = pages[0].Id.ToString("D"),
                    deletePageIds = new[] { pages[0].Id.ToString("D") }
                }
            }
        });
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationDecision(deletesKeep, pages));
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseConsolidationDecision(
                "{\"groups\":[],\"operations\":[]}", pages));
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
}
