using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Skills of more than 8 KiB through the real store, session and lookup: what is saved, which form a window receives and
// keeps, and how skill_lookup reads one.
public sealed partial class SkillEvidenceRegressionTests
{
    private static SkillGuidanceReference[] Forms(IEnumerable<HarnessMessage> messages) =>
        [.. messages.Where(message => message.Skill is not null).Select(message => message.Skill!)];

    private static async Task AttachAsync(Fixture f, params StoredSkill[] skills) =>
        await f.Execute("SELECT harness_attach_message_skills(@message,@skills)", ("skills", skills.Select(skill => skill.Id).ToArray()));

    // The database keeps the two limits too, by who wrote the revision.
    [PostgreSqlFact]
    public async Task TheStoreKeepsSixtyFourKibibytesOfAUsersSkillAndEightOfALearnedOne()
    {
        await using var f = await Fixture.Create();
        var own = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(8193), f.Token);
        var revised = SkillFormsTests.Sized(65_536);
        await f.Store.ReviseUserSkillAsync(f.Owner, own.Id, 1, revised, f.Token);
        var stored = Assert.IsType<StoredSkill>(await f.Store.ReadForLookupAsync(f.Owner, f.Claim.ConversationId, own.Id, f.Token));
        Assert.Equal((2, SkillContract.Render(revised, userWritten: true)), (stored.Revision, stored.Body));
        var learned = await f.Publish(SkillFormsTests.Sized(8192, "Learned at its limit"));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Publish(SkillFormsTests.Sized(8193, "Learned beyond it")));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.CreateUserSkillAsync(f.Owner,
            revised with { Procedure = [.. revised.Procedure, "One more step"] }, f.Token));
        foreach (var (skill, bytes, accepted) in new[] { (learned, 8192, true), (learned, 8193, false), (stored, 65_536, true), (stored, 65_537, false) })
        {
            var write = f.Execute("UPDATE skill_revisions SET body=repeat('x',@bytes) WHERE skill_id=@skill AND revision=@revision",
                ("bytes", bytes), ("skill", skill.Id), ("revision", skill.Revision));
            if (accepted) await write;
            else Assert.Equal("skill_revisions_body_check", (await Assert.ThrowsAsync<PostgresException>(() => write)).ConstraintName);
        }
    }

    // A match only names the skill, and naming it is no use of it. The card stays as it was sent; attaching the skill then
    // adds its whole text after it, once.
    [PostgreSqlFact]
    public async Task AutomaticSelectionSendsACardAndAttachingTheSkillAddsItsText()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(60_000), f.Token);
        var session = f.Session("large");
        var sent = await DeliverAsync(f, session, f.Input);
        Assert.Equal(SkillForm.Card, Assert.Single(Forms(sent)).Form);
        Assert.Equal(SkillContextSession.Render(skill, SkillForm.Card), Assert.Single(sent, message => message.Skill is not null).Content);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        Assert.Equal(sent.Select(message => message.Content), (await DeliverAsync(f, f.Session("large"), f.Input)).Select(message => message.Content));

        await AttachAsync(f, skill);
        var input = AddBoundary(f.Input, await Boundary(f, 1), 1);
        var after = await DeliverAsync(f, session, input, atBoundary: true);
        Assert.Equal([SkillForm.Card, SkillForm.Full], Forms(after).Select(reference => reference.Form));
        Assert.Equal(SkillContextSession.Render(skill), after[^1].Content);
        Assert.Equal(sent.Select(message => message.Content), after.Take(sent.Count).Select(message => message.Content));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        Assert.Equal("card:accepted,full:accepted", await f.Scalar(
            "SELECT string_agg(form || ':' || status,',' ORDER BY form) FROM skill_context_deliveries WHERE skill_id=@skill", ("skill", skill.Id)));
        foreach (var later in new[] { session, f.Session("large") })
            Assert.Equal(after.Select(message => message.Content), (await DeliverAsync(f, later, input, atBoundary: true)).Select(message => message.Content));
    }

    // Admission put the attached skill's card in place of its text: that is what is recorded, used and kept.
    [PostgreSqlFact]
    public async Task AnAttachedSkillThatDoesNotFitIsRecordedAsItsCard()
    {
        await using var f = await Fixture.Create();
        await f.Store.SetModeAsync(f.Owner, SkillMode.Disabled, f.Token);
        var skill = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(60_000), f.Token);
        await AttachAsync(f, skill);
        var session = f.Session("attached");
        var prepared = await session.PrepareAsync(f.Input, f.Token);
        Assert.Equal(SkillContextSession.Render(skill), Assert.Single(prepared, message => message.OptionalSkill).Content);
        Assert.True(SkillForms.GiveWay(prepared));
        var sent = await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal(SkillContextSession.Render(skill, SkillForm.AttachedCard), Assert.Single(sent, message => message.Skill is not null).Content);
        Assert.Equal("attached_card:accepted", await f.Scalar(
            "SELECT string_agg(form || ':' || status,',') FROM skill_context_deliveries WHERE skill_id=@skill", ("skill", skill.Id)));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        Assert.Empty(session.KnownRevisions);
        foreach (var later in new[] { session, f.Session("attached") })
        {
            var again = await DeliverAsync(f, later, f.Input);
            Assert.Equal(sent.Select(message => message.Content), again.Select(message => message.Content));
        }
        // The next window starts again with the whole text.
        Assert.Equal(SkillForm.Full, Assert.Single(Forms(await f.Session("rebuilt").PrepareAsync(f.Input, f.Token))).Form);
    }

    // Attached skills of several messages stay in their window, whatever their number and size; none of it stops a run.
    [PostgreSqlFact]
    public async Task AWindowKeepsEveryAttachedSkillItWasSent()
    {
        await using var f = await Fixture.Create();
        await f.Store.SetModeAsync(f.Owner, SkillMode.Disabled, f.Token);
        var skills = new List<StoredSkill>();
        for (var index = 0; index < 14; index++)
            skills.Add(await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(index < 3 ? 60_000 : 2_000, $"Method {index}"), f.Token));
        var input = f.Input;
        for (var sequence = 0; sequence < 2; sequence++)
        {
            await f.Execute("DELETE FROM message_skill_attachments WHERE message_id=@message");
            await AttachAsync(f, [.. skills.Skip(sequence * 7).Take(7)]);
            if (sequence > 0) input = AddBoundary(input, await Boundary(f, sequence), sequence);
            await DeliverAsync(f, f.Session("many"), input, atBoundary: sequence > 0);
        }
        var kept = await f.Session("many").PrepareAsync(input, f.Token);
        Assert.Equal(skills.Select(skill => skill.Id).Order(), Supplied(kept).Select(item => item.Id).Order());
        Assert.All(kept.Where(message => message.Skill is not null), message => Assert.False(message.OptionalSkill));
    }

    // A channel can switch skill_lookup off. A card would then name a tool the agent does not have.
    [PostgreSqlFact]
    public async Task WithoutSkillLookupNoCardIsChosen()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(60_000), f.Token);
        SkillContextSession Session(string window) => new(f.ConnectionString, f.Store, f.Claim with { DisabledToolSet = ChannelToolSwitches.Set([SkillLookupTool.Name]) },
            f.Claim.AgentId, f.Scope, window, "zebra archive");
        Assert.Empty(Forms(await Session("without").PrepareAsync(f.Input, f.Token)));
        await AttachAsync(f, skill);
        Assert.Equal(SkillForm.Full, Assert.Single(Forms(await Session("attached").PrepareAsync(f.Input, f.Token))).Form);
    }

    private static async Task<Guid> RunningLookupAsync(Fixture f, int sequence)
    {
        var tool = Guid.NewGuid();
        await f.Execute("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,provider_turn_id,
                provider_tool_name,provider_arguments_json,command,status,started_at)
            VALUES(@tool,@owner,@agent,@conversation,@run,@sequence,@sequence,@call,gen_random_uuid(),'skill_lookup','{}','skill_lookup','running',clock_timestamp());
            """, ("tool", tool), ("sequence", sequence), ("call", $"lookup-{sequence}"));
        return tool;
    }

    private static async Task<(JsonElement Result, string Content)> ReadAsync(Fixture f, int sequence, Guid id, int? part = null, long wholeBytes = 0)
    {
        var named = await f.Store.ReadForLookupAsync(f.Owner, f.Claim.ConversationId, id, f.Token);
        var content = await SkillLookupDelivery.CompleteAsync(f.ConnectionString, f.Claim, f.Claim.AgentId, await RunningLookupAsync(f, sequence),
            f.Store, named is null ? [] : [named], f.Token, byId: true, part: part, wholeBytes: wholeBytes);
        return (JsonDocument.Parse(content).RootElement.Clone(), content);
    }

    // Whole where it fits, else part by part: together the parts are the text, each says what to ask next, and a part that does
    // not exist is answered with how many there are. Deleting the skill takes every part back out of the history.
    [PostgreSqlFact]
    public async Task ALookupReadsALargeSkillWholeOrInParts()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(65_536), f.Token);
        var (whole, content) = await ReadAsync(f, 1, skill.Id, wholeBytes: 70_000);
        var item = Assert.Single(whole.GetProperty("skills").EnumerateArray());
        Assert.Equal(("full", skill.Body), (item.GetProperty("delivery").GetString(), item.GetProperty("body").GetString()));
        Assert.Equal("part", (await ReadAsync(f, 2, skill.Id, wholeBytes: System.Text.Encoding.UTF8.GetByteCount(content) - 1))
            .Result.GetProperty("skills")[0].GetProperty("delivery").GetString());

        var text = "";
        var count = SkillForms.Parts(skill.Body).Count;
        for (var part = 1; part <= count; part++)
        {
            var (result, sent) = await ReadAsync(f, 2 + part, skill.Id, part == 1 ? null : part);
            item = Assert.Single(result.GetProperty("skills").EnumerateArray());
            Assert.Equal((part, count), (item.GetProperty("part").GetInt32(), item.GetProperty("parts").GetInt32()));
            text += item.GetProperty("body").GetString();
            var next = SkillForms.ReadCall(skill.Id, part + 1);
            Assert.Equal(part < count ? $"Part {part} of {count}. Next: {next}." : $"Part {part} of {count}. This is the last one.", result.GetProperty("note").GetString());
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(sent), 1, SkillLookupTool.MaximumResponseBytes);
        }
        Assert.Equal(skill.Body, text);
        Assert.Equal(count + 2L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));

        var beyond = (await ReadAsync(f, 20, skill.Id, count + 1)).Result;
        Assert.Equal(("unavailable", $"This skill has {count} parts; ask for one of them."), (beyond.GetProperty("status").GetString(), beyond.GetProperty("note").GetString()));
        Assert.Empty(beyond.GetProperty("skills").EnumerateArray());

        await f.Execute("DELETE FROM skills WHERE id=@skill", ("skill", skill.Id));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM tool_executions WHERE run_id=@run AND provider_result_content LIKE '%Step 1:%'"));
    }

    // By its id a skill is read in every mode when a message of the conversation carries it, and otherwise only in Active mode.
    [PostgreSqlFact]
    public async Task AnAttachedSkillIsReadInEveryModeAndNoOtherOne()
    {
        await using var f = await Fixture.Create();
        var (attached, other) = (await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(20_000), f.Token),
            await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(4_000, "Another method"), f.Token));
        await AttachAsync(f, attached);
        Assert.Equal("matched", (await ReadAsync(f, 1, other.Id)).Result.GetProperty("status").GetString());
        await f.Store.SetModeAsync(f.Owner, SkillMode.Disabled, f.Token);
        Assert.Equal("part", (await ReadAsync(f, 2, attached.Id)).Result.GetProperty("skills")[0].GetProperty("delivery").GetString());
        foreach (var (sequence, id) in new[] { (3, other.Id), (4, Guid.NewGuid()) })
        {
            var missing = (await ReadAsync(f, sequence, id)).Result;
            Assert.Equal(("no_match", "No skill with this id can be read here; look for one with a query."),
                (missing.GetProperty("status").GetString(), missing.GetProperty("note").GetString()));
        }
        // A search stays off.
        var search = JsonDocument.Parse(await SkillLookupDelivery.CompleteAsync(f.ConnectionString, f.Claim, f.Claim.AgentId, await RunningLookupAsync(f, 5),
            f.Store, [attached], f.Token)).RootElement;
        Assert.Equal("disabled", search.GetProperty("status").GetString());
        // Retired after it was attached: gone.
        await f.Execute("UPDATE skills SET active_revision=NULL,status='retired',retirement_reason='operator' WHERE id=@skill", ("skill", attached.Id));
        Assert.Equal("no_match", (await ReadAsync(f, 6, attached.Id)).Result.GetProperty("status").GetString());
    }

    // Several matches: the small ones come whole as before, a large one is described and counts as no use. Alone it is read.
    [PostgreSqlFact]
    public async Task ASearchDescribesALargeSkillAmongOthersAndReadsItAlone()
    {
        await using var f = await Fixture.Create();
        var large = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(60_000), f.Token);
        var small = await f.Store.CreateUserSkillAsync(f.Owner, SkillFormsTests.Sized(4_000, "Another method"), f.Token);
        async Task<JsonElement> SearchAsync(int sequence, params StoredSkill[] found) => JsonDocument.Parse(await SkillLookupDelivery.CompleteAsync(
            f.ConnectionString, f.Claim, f.Claim.AgentId, await RunningLookupAsync(f, sequence), f.Store, found, f.Token)).RootElement;
        var items = (await SearchAsync(1, large, small)).GetProperty("skills");
        Assert.Equal(["card", "full"], items.EnumerateArray().Select(item => item.GetProperty("delivery").GetString()));
        Assert.Equal(("59 KiB", SkillForms.ReadCall(large.Id)), (items[0].GetProperty("size").GetString(), items[0].GetProperty("read").GetString()));
        Assert.False(items[0].TryGetProperty("body", out _));
        Assert.Equal(small.Body, items[1].GetProperty("body").GetString());
        Assert.Equal((0L, 1L), (await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", large.Id)),
            await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", small.Id))));
        Assert.Equal("part", (await SearchAsync(2, large)).GetProperty("skills")[0].GetProperty("delivery").GetString());
    }
}
