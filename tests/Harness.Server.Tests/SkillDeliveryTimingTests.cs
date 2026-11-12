using Xunit;

namespace Harness.Server.Tests;

// Delivery timing (SkillDeliveryTiming): a skill the task's words do not select reaches the run at the tool boundary
// where its procedure begins (just in time) or where a call fails with its pitfall's error (error-triggered), and its
// use is recorded with that trigger.
public sealed partial class SkillEvidenceRegressionTests
{
    private static readonly SkillDocument Kiwi = new("Rotate kiwi telescopes", "Turns the orchard telescopes.",
        "The orchard telescopes face the wrong way.", [], ["Read the mount.", "Search the bearings.", "Edit the mount angle."],
        ["The quota of turns can be exceeded."], ["The telescopes face north."], []);

    private async Task<StoredSkill> SignedAsync(Fixture f, SkillSignature signature)
    {
        var skill = await f.Publish(Kiwi);
        await f.Execute("""
            INSERT INTO skill_signatures(skill_id,revision,owner_user_id,version,signature) VALUES(@skill,@revision,@owner,@version,@signature::jsonb)
            """, ("skill", skill.Id), ("revision", skill.Revision), ("version", SkillProcedure.Version),
            ("signature", SkillOutcomeStore.Serialize(signature)));
        return skill;
    }

    [PostgreSqlFact]
    public async Task ASkillIsDeliveredJustInTimeWhenItsProcedureBegins()
    {
        await using var f = await Fixture.Create();
        var skill = await SignedAsync(f, new(SkillProcedure.Version,
            [new("file_read", 1), new("file_search", 1), new("file_edit", 1)], [], []));
        var session = f.Session("just-in-time");
        // The task names nothing of it, and one step is no prefix.
        var first = AddBoundary(f.Input, await Boundary(f, 1), 1);
        Assert.DoesNotContain(await session.PrepareAsync(first, null, f.Token, atBoundary: true), m => m.Skill is not null);
        // The second step begins the procedure: delivered before the next model request.
        var second = AddBoundary(first, await Boundary(f, 2, "file_search"), 2, "file_search");
        var prepared = await session.PrepareAsync(second, null, f.Token, atBoundary: true);
        Assert.Equal(skill.Id, Assert.Single(prepared, m => m.OptionalSkill).Skill!.SkillId);
        await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal("just_in_time:2", await f.Scalar("SELECT trigger || ':' || tool_index FROM skill_uses WHERE skill_id=@skill AND run_id=@run",
            ("skill", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task AFailureMatchingASkillsPitfallDeliversItAtOnce()
    {
        await using var f = await Fixture.Create();
        var skill = await SignedAsync(f, new(SkillProcedure.Version, [new("file_read", 1)], [],
            [new("quota", 3), new("exceeded", 3)]));
        var session = f.Session("error-trigger");
        var failed = AddBoundary(f.Input, await Boundary(f, 1), 1, result: """{"error":"Turn quota exceeded for the mount."}""");
        var prepared = await session.PrepareAsync(failed, null, f.Token, atBoundary: true);
        Assert.Equal(skill.Id, Assert.Single(prepared, m => m.OptionalSkill).Skill!.SkillId);
        await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal("error", await f.Scalar("SELECT trigger FROM skill_uses WHERE skill_id=@skill AND run_id=@run", ("skill", skill.Id)));
    }
}
