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
}
