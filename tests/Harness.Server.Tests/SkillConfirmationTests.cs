using Xunit;

namespace Harness.Server.Tests;

// A recurrence is confirmed only when the model judges both the class of task and the method the same: on the labelled
// replay, "performed" alone confirmed generic web-search skills for runs with another goal.
public sealed class SkillConfirmationTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void RecurrenceNeedsTheSameTaskAndTheMethod(bool sameTask, bool performed, bool confirmed)
    {
        var references = new SkillLearningReferences([new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "ls", false, "tool_result")]);
        var confirm = new SkillConfirmation(SkillConfirmation.Recurrence, Guid.NewGuid(), 1, "run:x", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var text = System.Text.Json.JsonSerializer.Serialize(new { reason = "Listed then extracted.", sameTask, performed, evidenceRefs = performed ? new[] { "e1" } : [], readRequests = Array.Empty<object>() });
        Assert.Equal(confirmed, confirm.Parse(text, references).Confirmed);
        Assert.Throws<SkillLearningResponseException>(() => confirm.Parse("""{"reason":"x","performed":true,"evidenceRefs":["e1"],"readRequests":[]}""", references));
    }

    // 2026-12-30: three of fourteen production confirmations were dropped after two corrections each, only because the reason
    // was longer than its definition asks for. Nothing reads the reason, so the verdict counts.
    [Theory]
    [InlineData(SkillConfirmation.Recurrence)]
    [InlineData(SkillConfirmation.Duplicate)]
    public void ALongReasonDoesNotCostTheVerdict(string kind)
    {
        var references = new SkillLearningReferences([new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "ls", false, "tool_result")]);
        var confirm = new SkillConfirmation(kind, Guid.NewGuid(), 1, "run:x", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var reason = new string('x', 4 * SkillConfirmation.MaxReasonCharacters);
        var text = kind == SkillConfirmation.Recurrence
            ? System.Text.Json.JsonSerializer.Serialize(new { reason, sameTask = true, performed = true, evidenceRefs = new[] { "e1" }, readRequests = Array.Empty<object>() })
            : System.Text.Json.JsonSerializer.Serialize(new { reason, duplicate = true, readRequests = Array.Empty<object>() });
        Assert.True(confirm.Parse(text, references).Confirmed);
        var failure = Assert.Throws<SkillLearningResponseException>(() => confirm.Parse(text.Replace($"\"{reason}\"", "7"), references));
        Assert.Equal("$.reason", failure.SchemaPath);
    }

    [Fact]
    public void OnlyAConfirmedRecurrenceNeedsKnownEvidence()
    {
        var references = new SkillLearningReferences([new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "ls", false, "tool_result")]);
        var confirm = new SkillConfirmation(SkillConfirmation.Recurrence, Guid.NewGuid(), 1, "run:x", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        string Answer(bool performed) => System.Text.Json.JsonSerializer.Serialize(
            new { reason = "x", sameTask = true, performed, evidenceRefs = new[] { "no such handle" }, readRequests = Array.Empty<object>() });
        Assert.False(confirm.Parse(Answer(false), references).Confirmed);
        Assert.Throws<SkillLearningResponseException>(() => confirm.Parse(Answer(true), references));
    }
}
