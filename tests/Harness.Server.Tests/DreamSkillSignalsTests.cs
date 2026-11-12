using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Round 14: Dreaming's stage 2 marks windows that may hold a skill (skillSignals) while the owner learns skills; its edits
// are validated exactly as before, a malformed signal is dropped rather than failing them, and the other stages and owners
// keep their prompts byte for byte.
public sealed class DreamSkillSignalsTests
{
    private static readonly MemoryMaintenanceStore.DreamMessage[] Messages =
    [
        new(Guid.NewGuid(), Guid.NewGuid(), "user", "Deploy failed with a missing env var; fix it.", DateTime.UtcNow, RunId: Guid.Parse("00000000-0000-0000-0000-000000000001")),
        new(Guid.NewGuid(), Guid.NewGuid(), "assistant", "Set the variable and redeployed; it works.", DateTime.UtcNow, RunId: Guid.Parse("00000000-0000-0000-0000-000000000001")),
        new(Guid.NewGuid(), Guid.NewGuid(), "user", "Thanks.", DateTime.UtcNow, RunId: Guid.Parse("00000000-0000-0000-0000-000000000002")),
    ];

    private const string Decision = """{"edits":[{"action":"remember","content":"Deploys need DATABASE_URL set.","evidenceMessageIds":["m1"]}],"skillSignals":[{"kind":"error_fix","evidenceMessageIds":["m1","m2","m9"],"note":"Fixed a deploy by setting a missing variable."},{"kind":"chit_chat","evidenceMessageIds":["m3"],"note":"x"}]}""";

    [Fact]
    public void OnlyTheSkillVariantAcceptsSkillSignalsAndTheyNeverFailTheEdits()
    {
        Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseDreamDecision(Decision, Messages));
        var edits = MemoryMaintenanceCoordinator.ParseDreamDecision(Decision, Messages, skillSignals: true);
        Assert.Equal("Deploys need DATABASE_URL set.", Assert.Single(edits).Content);
        // Unknown kinds and handles are dropped; known handles map to their messages.
        var (kind, messages) = Assert.Single(MemoryMaintenanceCoordinator.ParseDreamSkillSignals(Decision, Messages));
        Assert.Equal("error_fix", kind);
        Assert.Equal([Messages[0].Id, Messages[1].Id], messages);
        Assert.Empty(MemoryMaintenanceCoordinator.ParseDreamSkillSignals("""{"edits":[],"skillSignals":"none"}""", Messages));
        Assert.Empty(MemoryMaintenanceCoordinator.ParseDreamSkillSignals("""{"edits":[]}""", Messages));
        // Edits stay strict in the variant.
        Assert.Throws<ProviderProtocolException>(() => MemoryMaintenanceCoordinator.ParseDreamDecision("""{"edits":[],"extra":1}""", Messages, skillSignals: true));
    }

    [Fact]
    public void HintsMarkRunRangesAndOtherStagesKeepTheirPrompts()
    {
        var hints = new Dictionary<Guid, string[]> { [Messages[0].RunId!.Value] = ["error_fix"] };
        using var source = JsonDocument.Parse(MemoryMaintenanceCoordinator.SerializeDreamSource(Messages, 2, hints));
        var range = Assert.Single(source.RootElement.GetProperty("skillHints").EnumerateArray());
        Assert.Equal(("m1", "m2", "error_fix"), (range.GetProperty("from").GetString(), range.GetProperty("to").GetString(), range.GetProperty("hints")[0].GetString()));
        // Without hints the source is unchanged.
        Assert.Equal(MemoryMaintenanceCoordinator.SerializeDreamSource(Messages, 2), MemoryMaintenanceCoordinator.SerializeDreamSource(Messages, 2, new Dictionary<Guid, string[]>()));
        Assert.DoesNotContain("skillHints", MemoryMaintenanceCoordinator.SerializeDreamSource(Messages, 2), StringComparison.Ordinal);
        Assert.Contains("exactly one property, edits", MemoryMaintenanceCoordinator.DreamStageTwoSystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("exactly one property, edits", MemoryMaintenanceCoordinator.DreamStageTwoSkillSystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("skillSignals", MemoryMaintenanceCoordinator.DreamSystemPrompt + MemoryMaintenanceCoordinator.DreamStageTwoSystemPrompt
            + MemoryMaintenanceCoordinator.DreamStageThreeSystemPrompt, StringComparison.Ordinal);
        var schema = MemoryCompletionSchemas.DreamWithSkillSignals.Schema;
        Assert.Equal(["edits"], schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(MemoryMaintenanceCoordinator.DreamSkillSignalKinds,
            schema.GetProperty("properties").GetProperty("skillSignals").GetProperty("items").GetProperty("properties").GetProperty("kind")
                .GetProperty("enum").EnumerateArray().Select(item => item.GetString()));
    }
}
