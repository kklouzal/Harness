using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A skill the person attached to their message, delivered by a whole run through the automatic delivery path: in
// every mode, once, in the same format, recorded in Show Injections and counted as a use; and a skill of the owner's
// own picked by automatic selection in Active mode.
public sealed partial class RunWorkerContextToolsTests
{
    private sealed record AttachedRunObservation(string[] GuidanceAtStart, string[] SkillInjectionLabels, long Deliveries, long UseReceipts);

    private static async Task<AttachedRunObservation> ObserveRunStartAsync(Fixture fixture, SkillStore skills, NpgsqlConnection connection)
    {
        var token = TestContext.Current.CancellationToken;
        string[] guidance = [];
        var executor = new Executor(fixture.Claim.ProviderType, request =>
        {
            guidance = [.. request.Messages.Where(message => message.Kind == HarnessMessageKind.SkillGuidance).Select(message => message.Content!)];
            return Task.FromResult(Done());
        });
        await fixture.ExecuteAsync(executor, new Metrics(fixture.Claim.ProviderType), skillStore: skills);
        Assert.Equal("succeeded", await fixture.RunStatusAsync());
        var labels = new List<string>();
        await using (var read = new NpgsqlCommand("SELECT label FROM context_injections WHERE run_id=@run AND kind='skill' ORDER BY sequence", connection))
        {
            read.Parameters.AddWithValue("run", fixture.Claim.Id);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) labels.Add(reader.GetString(0));
        }
        await using var counts = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM skill_context_deliveries WHERE run_id=@run AND status='accepted'),
                   (SELECT count(*) FROM skill_use_receipts WHERE run_id=@run)
            """, connection);
        counts.Parameters.AddWithValue("run", fixture.Claim.Id);
        await using var row = await counts.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        return new(guidance, [.. labels], row.GetInt64(0), row.GetInt64(1));
    }

    private static async Task AttachToRunAsync(NpgsqlConnection connection, Guid run, params Guid[] skills)
    {
        await using var attach = new NpgsqlCommand(
            "SELECT harness_attach_message_skills(id,@skills) FROM messages WHERE run_id=@run AND role='user' AND run_sequence=0", connection);
        attach.Parameters.AddWithValue("run", run);
        attach.Parameters.AddWithValue("skills", skills);
        Assert.Equal(skills.Length, (int)(await attach.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
    }

    public sealed class RunWorkerAttachedSkillCases
    {
        // Disabled: a skill of the owner's own that has nothing to do with the task arrives with the message anyway,
        // in the automatic delivery's exact format, is recorded in Show Injections, and counts as a use.
        [PostgreSqlFact]
        public async Task AnAttachedSkillIsDeliveredWithItsMessageInDisabledMode()
        {
            await using var fixture = await Fixture.CreateAsync();
            var token = TestContext.Current.CancellationToken;
            var skills = new SkillStore(fixture.ConnectionString);
            var own = await skills.CreateUserSkillAsync(fixture.User.Id, SkillContractTests.Example with { Title = "Zebra intake checklist" }, token);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(token);
            await AttachToRunAsync(connection, fixture.Claim.Id, own.Id);
            Assert.Equal(SkillMode.Disabled, await skills.GetModeAsync(fixture.User.Id, token));

            var seen = await ObserveRunStartAsync(fixture, skills, connection);

            Assert.Equal([SkillContextSession.Render(own)], seen.GuidanceAtStart);
            Assert.StartsWith($"[Harness procedural guidance: {own.Id} revision 1; user_authored;", seen.GuidanceAtStart[0]);
            Assert.Equal(["Skill guidance: Zebra intake checklist"], seen.SkillInjectionLabels);
            Assert.Equal((1L, 1L), (seen.Deliveries, seen.UseReceipts));
        }

        // A learned shadow skill whose inactivity date has passed can be attached: it is delivered and its clock renews.
        [PostgreSqlFact]
        public async Task AnAttachedLearnedShadowSkillIsDeliveredAndRenewed()
        {
            await using var fixture = await Fixture.CreateAsync();
            var (skill, connection, skills) = await PublishZebraSkillAsync(fixture, "Perform the requested operation");
            await using var owned = connection;
            await using (var age = new NpgsqlCommand(
                "UPDATE skills SET status='shadow',activated_at=clock_timestamp()-interval '130 days',last_used_at=NULL WHERE id=@id", connection))
            {
                age.Parameters.AddWithValue("id", skill.Id);
                await age.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            await skills.SetModeAsync(fixture.User.Id, SkillMode.Shadow, TestContext.Current.CancellationToken);
            await AttachToRunAsync(connection, fixture.Claim.Id, skill.Id);

            var seen = await ObserveRunStartAsync(fixture, skills, connection);

            Assert.Equal([SkillContextSession.Render(skill)], seen.GuidanceAtStart);
            Assert.Equal((1L, 1L), (seen.Deliveries, seen.UseReceipts));
            await using var renewed = new NpgsqlCommand("SELECT last_used_at>clock_timestamp()-interval '1 minute' FROM skills WHERE id=@id", connection);
            renewed.Parameters.AddWithValue("id", skill.Id);
            Assert.True((bool)(await renewed.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }

        // Active: a skill of the owner's own that fits the task is picked by automatic selection like a learned one,
        // and attached as well it is still sent once.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ActiveModePicksTheOwnersSkillAndSendsItOnceWhenAlsoAttached(bool attached)
        {
            await using var fixture = await Fixture.CreateAsync();
            var token = TestContext.Current.CancellationToken;
            var skills = new SkillStore(fixture.ConnectionString);
            await skills.SetModeAsync(fixture.User.Id, SkillMode.Active, token);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(token);
            await using (var task = new NpgsqlCommand("UPDATE messages SET content=@task WHERE run_id=@run", connection))
            {
                task.Parameters.AddWithValue("task", ZebraTask);
                task.Parameters.AddWithValue("run", fixture.Claim.Id);
                await task.ExecuteNonQueryAsync(token);
            }
            var own = await skills.CreateUserSkillAsync(fixture.User.Id, SkillContractTests.Example, token);
            if (attached) await AttachToRunAsync(connection, fixture.Claim.Id, own.Id);

            var seen = await ObserveRunStartAsync(fixture, skills, connection);

            Assert.Equal([SkillContextSession.Render(own)], seen.GuidanceAtStart);
            Assert.Equal((1L, 1L), (seen.Deliveries, seen.UseReceipts));
        }
    }
}
