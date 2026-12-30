using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Dreaming's skill review (stage 2) answers with signals only; Parse is the validation a model-authored answer must pass
// before any window is flagged (a violation takes Dreaming's one correction, then narrows the chunk).
public sealed class DreamSkillStageTests
{
    private static readonly DateTime At = new(2026, 11, 12, 1, 0, 0, DateTimeKind.Utc);
    private static readonly MemoryMaintenanceStore.DreamMessage User = new(Guid.NewGuid(), Guid.Empty, "user", "Always outline in three beats.", At);
    private static readonly MemoryMaintenanceStore.DreamMessage Assistant = new(Guid.NewGuid(), Guid.Empty, "assistant", "Outlined, then written.", At.AddMinutes(1));
    // A user-role message that is orchestration input, not the user's own words.
    private static readonly MemoryMaintenanceStore.DreamMessage Delegated = new(Guid.NewGuid(), Guid.Empty, "user", "Parent: outline it.", At.AddMinutes(2))
    { Origin = "delegated_instruction" };
    private static readonly MemoryMaintenanceStore.DreamMessage[] Supplied = [User, Assistant, Delegated];

    private static string Answer(params object[] signals) => JsonSerializer.Serialize(new { signals });
    private static object Signal(string kind, string note, params string[] evidence) => new { kind, evidenceMessageIds = evidence, note };

    [Fact]
    public void SignalsMapSuppliedHandlesToMessagesOnceEach()
    {
        var signals = DreamSkillStage.Parse(Answer(
            Signal("procedure_taught", "  Outline a scene in three beats before writing.  ", "m1", "m2", "m1"),
            Signal("discovered_technique", "Check each beat against the brief.", "m2")), Supplied);
        Assert.Equal(2, signals.Count);
        Assert.Equal(("procedure_taught", "Outline a scene in three beats before writing."), (signals[0].Kind, signals[0].Note));
        Assert.Equal([User.Id, Assistant.Id], signals[0].EvidenceMessageIds);
        Assert.Equal([Assistant.Id], signals[1].EvidenceMessageIds);
        Assert.Empty(DreamSkillStage.Parse(Answer(), Supplied));
        // The note's bound is in Unicode characters, not UTF-16 units.
        var full = string.Concat(Enumerable.Repeat("😀", DreamSkillStage.MaxNoteRunes));
        Assert.Equal(full, Assert.Single(DreamSkillStage.Parse(Answer(Signal("correction", full, "m1")), Supplied)).Note);
        // A note only points the skill learner to its window: a long one is cut and lines are joined, and no signal is lost for it.
        signals = DreamSkillStage.Parse(Answer(Signal("correction", full + "x", "m1"), Signal("error_fix", "Two\nlines.", "m2")), Supplied);
        Assert.Equal([full[..^2] + "…", "Two lines."], signals.Select(signal => signal.Note));
    }

    // explicit_request, procedure_taught and correction rest on what the user said: their evidence must include the
    // user's own message (origin user_request). error_fix and discovered_technique may rest on the work alone.
    [Theory]
    [InlineData("explicit_request")]
    [InlineData("procedure_taught")]
    [InlineData("correction")]
    public void AUserKindMustCiteTheUsersOwnMessage(string kind)
    {
        Assert.Single(DreamSkillStage.Parse(Answer(Signal(kind, "A method.", "m2", "m1")), Supplied));
        foreach (var evidence in new[] { new[] { "m2" }, ["m3"], ["m2", "m3"] })
        {
            var refused = Assert.Throws<ProviderProtocolException>(() => DreamSkillStage.Parse(Answer(Signal(kind, "A method.", evidence)), Supplied));
            Assert.Contains("must cite the user's own message", refused.Message, StringComparison.Ordinal);
        }
        Assert.Contains(kind, DreamSkillStage.UserEvidenceKinds);
    }

    [Theory]
    [InlineData("error_fix")]
    [InlineData("discovered_technique")]
    public void AWorkKindMayRestOnTheWorkAlone(string kind) =>
        Assert.Single(DreamSkillStage.Parse(Answer(Signal(kind, "A method.", "m2")), Supplied));

    [Fact]
    public void MalformedAnswersAreRefused()
    {
        var tooMany = Enumerable.Range(0, DreamSkillStage.MaxSignals + 1).Select(_ => Signal("error_fix", "A method.", "m2")).ToArray();
        var tooMuchEvidence = Enumerable.Repeat("m2", DreamSkillStage.MaxSignalEvidence + 1).ToArray();
        foreach (var invalid in new[]
        {
            "not json",
            JsonSerializer.Serialize(new { signals = Array.Empty<object>(), extra = 1 }),
            JsonSerializer.Serialize(new { signals = new { } }),
            JsonSerializer.Serialize(new { memories = Array.Empty<object>() }),
            Answer(tooMany),
            Answer(Signal("skill", "A method.", "m2")),
            Answer(Signal("error_fix", "", "m2")),
            Answer(Signal("error_fix", " \n", "m2")),
            Answer(Signal("error_fix", "A method.")),
            Answer(Signal("error_fix", "A method.", tooMuchEvidence)),
            // Only supplied handles: never a raw id, a handle beyond the chunk or an id mentioned inside content.
            Answer(Signal("error_fix", "A method.", "m4")),
            Answer(Signal("error_fix", "A method.", Assistant.Id.ToString("D"))),
            Answer(new { kind = "error_fix", evidenceMessageIds = new[] { "m2" }, note = "A method.", confidence = 1 }),
            Answer(new { kind = "error_fix", evidenceMessageIds = new[] { 2 }, note = "A method." }),
        })
            Assert.Throws<ProviderProtocolException>(() => DreamSkillStage.Parse(invalid, Supplied));
    }

    // Prose kinds may flag a window without tool work; error_fix needs a failed step and its fix, which only tool work shows.
    [Fact]
    public void EveryKindButErrorFixIsAProseKind()
    {
        Assert.Equal(DreamSkillStage.Kinds.Except(["error_fix"]), DreamSkillStage.ProseKinds);
        Assert.Subset(DreamSkillStage.ProseKinds.ToHashSet(), DreamSkillStage.UserEvidenceKinds.ToHashSet());
    }
}
