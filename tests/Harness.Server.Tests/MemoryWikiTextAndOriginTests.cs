using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiTextAndOriginTests
{
    [Theory]
    [InlineData("bad\\u0000text")]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    [InlineData("before\\uD800after")]
    public void CuratorRejectsDecodedUnpersistableTextThroughBothEntryPoints(string encoded)
    {
        var json = CuratorJson(encoded);
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(json));
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ProviderProtocolException>(() => MemoryCuratorWorker.ParseDecision(document.RootElement));
    }

    [Theory]
    [InlineData("bad\\u0000text")]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    public void DreamRejectsDecodedUnpersistableFactsBeforeReturningEdits(string encoded)
    {
        var human = Message("user", "user_request");
        var json = "{\"memories\":[{\"content\":\"" + encoded
            + "\",\"evidenceMessageIds\":[\"m1\"]}]}";
        Assert.Throws<ProviderProtocolException>(() =>
            MemoryMaintenanceCoordinator.ParseDreamDecision(json, [human]));
    }

    [Theory]
    [InlineData("{\"bad\\u0000key\":0}")]
    [InlineData("{\"\\uD800\":[]}")]
    [InlineData("{\"outer\":[{\"inner\":\"\\uDC00\"}]}")]
    public void CommonTextBoundaryChecksKeysAndNestedValues(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ProviderProtocolException>(() => MemoryWikiValidation.ValidateModelText(document.RootElement));
    }

    [Fact]
    public void ValidUnicodeNewlinesTabsAndLiteralEscapeTextAreUnchanged()
    {
        const string body = "café 中文 😀\n\tLiteral escape: \\u0000";
        var json = JsonSerializer.Serialize(new
        {
            operations = new[] { new { action = "upsert", path = "facts/unicode", title = "Résumé 😀",
                markdown = body } },
            suppressMemoryIds = Array.Empty<string>()
        });
        var decision = MemoryCuratorWorker.ParseDecision(json);
        Assert.Equal(body, Assert.Single(decision.Operations).Markdown);
        Assert.Equal("Résumé 😀", decision.Operations[0].Title);
        using var document = JsonDocument.Parse("{\"x\":[],\"n\":null,\"b\":false,\"number\":1}");
        MemoryWikiValidation.ValidateModelText(document.RootElement);
    }

    [Fact]
    public void DisposedInputIsNotReclassifiedAsModelMisbehavior()
    {
        var document = JsonDocument.Parse("{}");
        var element = document.RootElement;
        document.Dispose();
        Assert.Throws<ObjectDisposedException>(() => MemoryWikiValidation.ValidateModelText(element));
    }

    [Theory]
    [InlineData("user", "user_request", true)]
    [InlineData("user", "delegated_instruction", false)]
    [InlineData("user", "scheduled_request", false)]
    [InlineData("user", "internal_continuation", false)]
    [InlineData("assistant", "assistant_report", false)]
    [InlineData("assistant", "delegated_assistant_report", false)]
    [InlineData("assistant", "user_request", false)]
    public void HumanEvidenceIsTheOriginNotMerelyTheUserRole(string role, string origin, bool human)
    {
        // Stage 1 nominates from any evidence; what a nomination may change is Core's authority class of that evidence
        // (MemoryNominationSchema), not the model's text.
        var message = Message(role, origin);
        Assert.Equal(human, message.IsHumanEvidence);
        Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(Decision("m1"), [message]));
    }

    [Fact]
    public void HumanAndReportEvidenceCanSupportOneNominationWithoutPromotingTheReport()
    {
        var user = Message("user", "user_request");
        var report = Message("assistant", "delegated_assistant_report");
        var edit = Assert.Single(MemoryMaintenanceCoordinator.ParseDreamDecision(
            Decision("m1", "m2"), [user, report]));
        Assert.Equal(new[] { user.Id, report.Id }, edit.EvidenceMessageIds);
        Assert.False(report.IsHumanEvidence);
        Assert.Equal("unchanged evidence", report.Content);
    }

    private static string CuratorJson(string encoded) =>
        "{\"operations\":[{\"action\":\"upsert\",\"path\":\"facts/test\",\"title\":\"Title\",\"markdown\":\""
        + encoded + "\"}],\"suppressMemoryIds\":[]}";

    private static MemoryMaintenanceStore.DreamMessage Message(string role, string origin) =>
        new(Guid.NewGuid(), Guid.NewGuid(), role, "unchanged evidence", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        { Origin = origin };

    // Evidence cites the chunk-local handles (m1, m2, ...) supplied to the model.
    private static string Decision(params string[] evidence) => JsonSerializer.Serialize(new
    {
        memories = new[] { new { content = "The supplied direct correction establishes the new value.",
            evidenceMessageIds = evidence } }
    });
}
