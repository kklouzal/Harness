using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Skill delivery driven through a whole run (claim, provider turns, tool execution, settlement) for the states the
// narrower store and session tests leave unobserved end to end: what a run receives at its start and from
// skill_lookup in each owner mode and for a retired or deleted skill, and what Show Injections records of it.
public sealed partial class RunWorkerContextToolsTests
{
    private const string ZebraTask = "Inspect the zebra archive before extraction";

    private sealed record SkillRunObservation(int GuidanceAtStart, string? GuidanceText, JsonElement[] Lookups,
        (string Kind, string Label, string Carrier, string Content)[] SkillInjections, long Deliveries, long UseReceipts);

    // One deferred-provider run over the zebra task: the first turn asks skill_lookup for the named query, for the
    // current task ({}) and with an empty query; the second turn reads the three results.
    private static async Task<SkillRunObservation> ObserveSkillRunAsync(Fixture fixture, SkillStore skills, NpgsqlConnection connection)
    {
        var token = TestContext.Current.CancellationToken;
        var guidanceAtStart = -1;
        string? guidanceText = null;
        JsonElement[] lookups = [];
        var turns = 0;
        var executor = new Executor(fixture.Claim.ProviderType, request =>
        {
            if (++turns == 1)
            {
                var guidance = request.Messages.Where(message => message.Kind == HarnessMessageKind.SkillGuidance).ToArray();
                guidanceAtStart = guidance.Length;
                guidanceText = guidance.FirstOrDefault()?.Content;
                return Task.FromResult(Tools(
                    new HarnessToolCall("lookup-named", SkillLookupTool.Name, "{\"query\":\"zebra archive\"}"),
                    new HarnessToolCall("lookup-task", SkillLookupTool.Name, "{}"),
                    new HarnessToolCall("lookup-empty", SkillLookupTool.Name, "{\"query\":\"\"}")));
            }
            lookups = [.. request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult)
                .Select(message => JsonDocument.Parse(message.Content!).RootElement.Clone())];
            return Task.FromResult(Done());
        });
        await fixture.ExecuteAsync(executor, new Metrics(fixture.Claim.ProviderType), skillStore: skills);
        Assert.Equal(2, turns);
        Assert.Equal("succeeded", await fixture.RunStatusAsync());
        var injections = new List<(string, string, string, string)>();
        await using (var read = new NpgsqlCommand(
            "SELECT kind,label,carrier,content FROM context_injections WHERE run_id=@run AND kind='skill' ORDER BY sequence", connection))
        {
            read.Parameters.AddWithValue("run", fixture.Claim.Id);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                injections.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        await using var counts = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM skill_context_deliveries WHERE run_id=@run AND status='accepted'),
                   (SELECT count(*) FROM skill_use_receipts WHERE run_id=@run)
            """, connection);
        counts.Parameters.AddWithValue("run", fixture.Claim.Id);
        await using var row = await counts.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        return new(guidanceAtStart, guidanceText, lookups, [.. injections], row.GetInt64(0), row.GetInt64(1));
    }

    private static async Task<(StoredSkill Skill, NpgsqlConnection Connection, SkillStore Store)> PublishZebraSkillAsync(Fixture fixture, string task = ZebraTask)
    {
        var token = TestContext.Current.CancellationToken;
        var skills = new SkillStore(fixture.ConnectionString);
        await skills.SetModeAsync(fixture.User.Id, SkillMode.Active, token);
        var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(token);
        await using var source = new NpgsqlCommand("UPDATE messages SET content=@task WHERE run_id=@run RETURNING id", connection);
        source.Parameters.AddWithValue("task", task);
        source.Parameters.AddWithValue("run", fixture.Claim.Id);
        var sourceId = (Guid)(await source.ExecuteScalarAsync(token))!;
        await using var transaction = await connection.BeginTransactionAsync(token);
        var skill = Assert.IsType<StoredSkill>(await skills.PublishAsync(connection, transaction, fixture.User.Id, fixture.AgentId,
            SkillContractTests.Example, [new SkillSourceProof("message", sourceId, SkillContract.HashContent(task))], false, token));
        await transaction.CommitAsync(token);
        return (skill, connection, skills);
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public sealed class RunWorkerSkillDeliveryStateCases
    {
        // Active: the matching skill arrives before the first provider call as the exact reviewed text, each lookup
        // form finds it and says it is already there instead of repeating the body, the empty query says it searched
        // for the current task, and Show Injections holds one row with the skill's title and the text that was sent.
        [PostgreSqlFact]
        public async Task ActiveRunReceivesTheSkillAtItsStartAndEveryLookupFormFindsIt()
        {
            await using var fixture = await Fixture.CreateAsync();
            var (skill, connection, skills) = await PublishZebraSkillAsync(fixture);
            await using var owned = connection;

            var seen = await ObserveSkillRunAsync(fixture, skills, connection);

            Assert.Equal(1, seen.GuidanceAtStart);
            Assert.Equal(SkillContextSession.Render(skill), seen.GuidanceText);
            Assert.Equal(3, seen.Lookups.Length);
            Assert.All(seen.Lookups, lookup =>
            {
                Assert.Equal("matched", Text(lookup, "status"));
                var item = Assert.Single(lookup.GetProperty("skills").EnumerateArray());
                Assert.Equal(skill.Id, item.GetProperty("id").GetGuid());
                Assert.Equal("already_available", Text(item, "delivery"));
                Assert.False(item.TryGetProperty("body", out JsonElement ignored));
            });
            Assert.Null(Text(seen.Lookups[0], "note"));
            Assert.Null(Text(seen.Lookups[1], "note"));
            Assert.Equal(SkillLookupTool.EmptyQueryNote, Text(seen.Lookups[2], "note"));
            var injection = Assert.Single(seen.SkillInjections);
            Assert.Equal(("skill", "Skill guidance: Validate a zebra archive", "guidance", SkillContextSession.Render(skill)), injection);
            Assert.Equal(1, seen.Deliveries);
            // One qualifying use for the automatic delivery and one per explicit lookup.
            Assert.Equal(4, seen.UseReceipts);
        }

        // A task the skill does not match: nothing arrives at the start, the named query delivers the whole body, and
        // the two current-task forms search the task and find nothing. A lookup result is the tool's own output, so
        // Show Injections records no skill row for it.
        [PostgreSqlFact]
        public async Task UnrelatedTaskReceivesNothingAtStartAndOnlyTheNamedLookupDeliversTheBody()
        {
            await using var fixture = await Fixture.CreateAsync();
            var (skill, connection, skills) = await PublishZebraSkillAsync(fixture, "Perform the requested operation");
            await using var owned = connection;

            var seen = await ObserveSkillRunAsync(fixture, skills, connection);

            Assert.Equal(0, seen.GuidanceAtStart);
            Assert.Equal("matched", Text(seen.Lookups[0], "status"));
            var item = Assert.Single(seen.Lookups[0].GetProperty("skills").EnumerateArray());
            Assert.Equal(("full", skill.Body), (Text(item, "delivery"), Text(item, "body")));
            Assert.Equal(("no_match", (string?)null), (Text(seen.Lookups[1], "status"), Text(seen.Lookups[1], "note")));
            Assert.Equal(("no_match", SkillLookupTool.EmptyQueryNote), (Text(seen.Lookups[2], "status"), Text(seen.Lookups[2], "note")));
            Assert.Empty(seen.SkillInjections);
            Assert.Equal(0, seen.Deliveries);
            Assert.Equal(1, seen.UseReceipts);
        }

        // Shadow and Disabled: an active skill that matches the task is neither supplied at the start nor returned by
        // any lookup form; each lookup says delivery is off (and an empty query does not claim a search), nothing is
        // counted as a use, and Show Injections records no skill.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ShadowAndDisabledSupplyNothingAndEveryLookupSaysDeliveryIsOff(bool shadow)
        {
            await using var fixture = await Fixture.CreateAsync();
            var (_, connection, skills) = await PublishZebraSkillAsync(fixture);
            await using var owned = connection;
            await skills.SetModeAsync(fixture.User.Id, shadow ? SkillMode.Shadow : SkillMode.Disabled, TestContext.Current.CancellationToken);

            var seen = await ObserveSkillRunAsync(fixture, skills, connection);

            Assert.Equal(0, seen.GuidanceAtStart);
            Assert.Equal(3, seen.Lookups.Length);
            Assert.All(seen.Lookups, lookup =>
            {
                Assert.Equal("disabled", Text(lookup, "status"));
                Assert.Empty(lookup.GetProperty("skills").EnumerateArray());
                Assert.Contains("disabled or in shadow mode", Text(lookup, "note"));
            });
            Assert.DoesNotContain("Searched for the current task", Text(seen.Lookups[2], "note"));
            Assert.StartsWith(SkillLookupTool.EmptyQueryNoSearchNote, Text(seen.Lookups[2], "note"));
            Assert.Empty(seen.SkillInjections);
            Assert.Equal(0, seen.Deliveries);
            Assert.Equal(0, seen.UseReceipts);
        }

        // A skill retired in the Library (kept, listed as retired) or deleted from it before the run starts is
        // neither supplied nor found, in Active mode, and leaves nothing in Show Injections.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RetiredOrDeletedSkillIsNeitherSuppliedNorFound(bool delete)
        {
            await using var fixture = await Fixture.CreateAsync();
            var (skill, connection, skills) = await PublishZebraSkillAsync(fixture);
            await using var owned = connection;
            // The statements the Library's Retire and Delete run (SkillEndpoints).
            await using (var withdraw = new NpgsqlCommand(delete ? "DELETE FROM skills WHERE id=@id AND owner_user_id=@owner"
                : "UPDATE skills SET active_revision=NULL,status='retired',retirement_reason=COALESCE(retirement_reason,'operator') WHERE id=@id AND owner_user_id=@owner", connection))
            {
                withdraw.Parameters.AddWithValue("id", skill.Id);
                withdraw.Parameters.AddWithValue("owner", fixture.User.Id);
                Assert.Equal(1, await withdraw.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            }

            var seen = await ObserveSkillRunAsync(fixture, skills, connection);

            Assert.Equal(0, seen.GuidanceAtStart);
            Assert.All(seen.Lookups, lookup =>
            {
                Assert.Equal("no_match", Text(lookup, "status"));
                Assert.Empty(lookup.GetProperty("skills").EnumerateArray());
            });
            Assert.Empty(seen.SkillInjections);
            Assert.Equal(0, seen.Deliveries);
            Assert.Equal(0, seen.UseReceipts);
        }
    }
}
