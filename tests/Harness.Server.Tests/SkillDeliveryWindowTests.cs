using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// What one context window holds of automatically supplied skills, driven through the real session and store:
// the revision a window keeps and the one a rebuilt window receives, and the 24 KiB and twelve-procedure bounds.
public sealed partial class SkillEvidenceRegressionTests
{
    private static SkillDocument WindowSkill(string token, int fillerCharacters = 0) => new(
        $"{token} calibration", $"Calibrate the {token} unit.", $"When the {token} unit drifts.", [],
        [$"Read the {token} gauge.", .. Enumerable.Range(0, (fillerCharacters + 1999) / 2000)
            .Select(index => $"Stage {index}: " + string.Join(' ', Enumerable.Repeat("lorem", (Math.Min(2000, fillerCharacters - index * 2000) - 12) / 6)))],
        [], [$"Confirm the {token} reading."], []);

    private static (Guid Id, int Revision)[] Supplied(IEnumerable<HarnessMessage> messages) =>
        [.. messages.Where(message => message.Skill is not null).Select(message => (message.Skill!.SkillId, message.Skill.Revision))];

    private static async Task<List<HarnessMessage>> DeliverAsync(Fixture f, SkillContextSession session, string need)
    {
        var sent = await session.SubmitAsync(await session.PrepareAsync(f.Input, need, f.Token), f.Token);
        await session.AcceptAsync(f.Token);
        return sent;
    }

    // A window that received revision 1 keeps exactly that text after the skill is refined (in the same session and
    // in a later run of the same window): an upgrade is never added beside or swapped under what the provider
    // already has. The rebuilt window (a new compaction, so a new window key) receives revision 2 alone, and its
    // acceptance removes the old window's delivery records.
    [PostgreSqlFact]
    public async Task ARefinedSkillReachesAWindowOnlyWhenTheContextIsRebuilt()
    {
        await using var f = await Fixture.Create();
        var first = await f.Publish(SkillContractTests.Example);
        var session = f.Session("window-before");
        var sent = await DeliverAsync(f, session, "zebra archive");
        Assert.Equal([(first.Id, 1)], Supplied(sent));

        StoredSkill second;
        await using (var transaction = await f.Connection.BeginTransactionAsync(f.Token))
        {
            second = Assert.IsType<StoredSkill>(await f.Store.PublishAsync(f.Connection, transaction, f.Owner, f.Claim.AgentId,
                SkillContractTests.Example with { Procedure = ["List members before extracting.", "Reject absolute member paths."] },
                [new("message", f.Message, SkillContract.HashContent(f.Input[0].Content!))], false, f.Token, first.Id, 1));
            await transaction.CommitAsync(f.Token);
        }
        Assert.Equal((first.Id, 2), (second.Id, second.Revision));

        foreach (var sameWindow in new[] { session, f.Session("window-before") })
        {
            var kept = await DeliverAsync(f, sameWindow, "zebra archive");
            Assert.Equal([(first.Id, 1)], Supplied(kept));
            Assert.Equal(SkillContextSession.Render(first), Assert.Single(kept, message => message.Skill is not null).Content);
        }

        var rebuilt = await DeliverAsync(f, f.Session("window-after"), "zebra archive");
        Assert.Equal([(first.Id, 2)], Supplied(rebuilt));
        Assert.Equal(SkillContextSession.Render(second), Assert.Single(rebuilt, message => message.Skill is not null).Content);
        Assert.Equal("window-after:2", await f.Scalar(
            "SELECT string_agg(window_key || ':' || revision,',') FROM skill_context_deliveries WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run)"));
    }

    // A skill row deleted by any writer (not only the Library, which names the reason itself) stops the run that
    // holds it with the same words.
    [PostgreSqlFact]
    public async Task ADeletedSkillStopsTheRunThatHoldsItAndSaysWhy()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        Assert.Equal([(skill.Id, 1)], Supplied(await DeliverAsync(f, f.Session("deleted"), "zebra archive")));
        await f.Execute("DELETE FROM skills WHERE id=@skill", ("skill", skill.Id));
        Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        Assert.Equal(SkillStore.DeletedSkillStopReason("Validate a zebra archive"), await f.Scalar("SELECT error FROM runs WHERE id=@run"));
        Assert.Equal("Stopped because a learned skill this run was using was deleted from the Skill Library. Send a message to continue without it.",
            SkillStore.DeletedSkillStopReason(null));
    }

    // Three large procedures fill the window's 24 KiB; a fourth that no longer fits is left out while a small one
    // that does fit is still supplied, and the window never exceeds the bound.
    [PostgreSqlFact]
    public async Task AWindowSuppliesNoProcedureBeyondItsTwentyFourKibibytes()
    {
        await using var f = await Fixture.Create();
        var large = new List<StoredSkill>();
        foreach (var token in new[] { "quokkaone", "quokkatwo", "quokkathree", "quokkafour" })
            large.Add(await f.Publish(WindowSkill(token, 7200)));
        var small = await f.Publish(WindowSkill("numbat"));
        int Bytes(StoredSkill skill) => Encoding.UTF8.GetByteCount(SkillContextSession.Render(skill));
        // The premise: three fit, the fourth does not, the small one does.
        var three = large.Take(3).Sum(Bytes);
        Assert.True(three <= SkillContextSession.MaximumAutomaticBytes);
        Assert.True(three + Bytes(large[3]) > SkillContextSession.MaximumAutomaticBytes);
        Assert.True(three + Bytes(small) <= SkillContextSession.MaximumAutomaticBytes);

        var session = f.Session("byte-budget");
        for (var index = 0; index < 3; index++)
            Assert.Equal(index + 1, Supplied(await DeliverAsync(f, session, new[] { "quokkaone", "quokkatwo", "quokkathree" }[index])).Length);
        var refused = await DeliverAsync(f, session, "quokkafour");
        Assert.Equal(large.Take(3).Select(skill => skill.Id).Order(), Supplied(refused).Select(item => item.Id).Order());
        var admitted = await DeliverAsync(f, session, "numbat");
        Assert.Equal(large.Take(3).Select(skill => skill.Id).Append(small.Id).Order(), Supplied(admitted).Select(item => item.Id).Order());
        Assert.True(admitted.Where(message => message.Skill is not null).Sum(message => Encoding.UTF8.GetByteCount(message.Content!))
            <= SkillContextSession.MaximumAutomaticBytes);
        // A later run of the same window loads the same four.
        Assert.Equal(4, Supplied(await f.Session("byte-budget").PrepareAsync(f.Input, "numbat", f.Token)).Length);
    }

    // Twelve small procedures are supplied to one window; a thirteenth matching need adds nothing.
    [PostgreSqlFact]
    public async Task AWindowSuppliesAtMostTwelveProcedures()
    {
        await using var f = await Fixture.Create();
        var tokens = Enumerable.Range(1, 13).Select(index => $"wombat{(char)('a' + index - 1)}").ToArray();
        var skills = new List<StoredSkill>();
        foreach (var token in tokens) skills.Add(await f.Publish(WindowSkill(token)));
        var session = f.Session("slot-budget");
        for (var index = 0; index < 12; index++)
            Assert.Equal(index + 1, Supplied(await DeliverAsync(f, session, tokens[index])).Length);
        var thirteenth = await DeliverAsync(f, session, tokens[12]);
        Assert.Equal(skills.Take(12).Select(skill => skill.Id).Order(), Supplied(thirteenth).Select(item => item.Id).Order());
        Assert.Equal(12L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run)"));
        Assert.Equal(12, Supplied(await f.Session("slot-budget").PrepareAsync(f.Input, tokens[12], f.Token)).Length);
    }
}
