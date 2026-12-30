using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A skill of more than 8 KiB through whole runs, on a small and on a large context, before and after a compaction.
public sealed partial class RunWorkerContextToolsTests
{
    public sealed class RunWorkerLargeSkillCases
    {
        private static async Task<(StoredSkill Skill, SkillStore Store)> OwnSkillAsync(Fixture fixture, int bytes, SkillMode mode, bool attach)
        {
            var token = TestContext.Current.CancellationToken;
            var store = new SkillStore(fixture.ConnectionString);
            await store.SetModeAsync(fixture.User.Id, mode, token);
            var skill = await store.CreateUserSkillAsync(fixture.User.Id, SkillFormsTests.Sized(bytes, filler: "lorem ipsum "), token);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(token);
            if (attach) await AttachToRunAsync(connection, fixture.Claim.Id, skill.Id);
            else
            {
                await using var task = new NpgsqlCommand("UPDATE messages SET content=@task WHERE run_id=@run", connection);
                task.Parameters.AddWithValue("task", ZebraTask);
                task.Parameters.AddWithValue("run", fixture.Claim.Id);
                await task.ExecuteNonQueryAsync(token);
            }
            return (skill, store);
        }

        private static string[] Guidance(HarnessTurnRequest request) =>
            [.. request.Messages.Where(message => message.Kind == HarnessMessageKind.SkillGuidance).Select(message => message.Content!)];

        private static bool Compacted(HarnessTurnRequest request) =>
            request.Messages.Any(message => message.Content?.Contains(Metrics.Summary, StringComparison.Ordinal) == true);

        // Until the compaction each request only adds to the one before it.
        private static void AssertAppended(List<string?[]> sent, HarnessTurnRequest request)
        {
            string?[] contents = [.. request.Messages.Select(message => message.Content)];
            if (sent.Count > 0) Assert.Equal(sent[^1], contents.Take(sent[^1].Length));
            sent.Add(contents);
        }

        // Attached and within a quarter of the context: whole from the first request, kept there through every step, and offered
        // whole again in the context that a compaction rebuilt.
        [PostgreSqlTheory]
        [InlineData(32_768, 24_000, 20_000)]
        [InlineData(200_000, 65_536, 60_000)]
        public async Task AnAttachedSkillStaysWholeThroughACompaction(int context, int bytes, int resultBytes)
        {
            await using var fixture = await Fixture.CreateAsync();
            var (skill, store) = await OwnSkillAsync(fixture, bytes, SkillMode.Disabled, attach: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, requireHint: false, countDivisor: 4, contextMaximum: context);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var sent = new List<string?[]>();
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                Assert.Equal([SkillContextSession.Render(skill)], Guidance(request));
                Assert.True(Metrics.Count(request.Messages) / 4 + 16 < context);
                if (Compacted(request)) return Task.FromResult(Done());
                AssertAppended(sent, request);
                Assert.InRange(sent.Count, 1, 15);
                return Task.FromResult(LargeToolIteration(sent.Count, resultBytes));
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster), skillStore: store);

            Assert.True(sent.Count > 2, $"{sent.Count} requests before the compaction");
            Assert.Equal(1, await fixture.SuccessfulCompactionCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // Attached and too large for a 32K context: the card, which the model reads part by part. A compaction takes the parts
        // out and leaves which ones were read; the new context has the card again.
        [PostgreSqlFact]
        public async Task ASkillTooLargeForASmallContextIsReadInPartsAndSurvivesACompactionAsItsCard()
        {
            const int context = 32_768;
            await using var fixture = await Fixture.CreateAsync();
            var (skill, store) = await OwnSkillAsync(fixture, 60_000, SkillMode.Disabled, attach: true);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, requireHint: false, countDivisor: 4, contextMaximum: context);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var sent = new List<string?[]>();
            var parts = SkillForms.Parts(skill.Body).Count;
            var read = "";
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                Assert.Equal([SkillContextSession.Render(skill, SkillForm.AttachedCard)], Guidance(request));
                Assert.True(Metrics.Count(request.Messages) / 4 + 16 < context);
                if (Compacted(request))
                {
                    Assert.DoesNotContain(request.Messages, message => message.Content?.Contains(skill.Body[1000..1200], StringComparison.Ordinal) == true);
                    return Task.FromResult(Done());
                }
                AssertAppended(sent, request);
                Assert.InRange(sent.Count, 1, 15);
                if (sent.Count is > 1 && sent.Count <= parts + 1)
                {
                    var item = JsonDocument.Parse(request.Messages[^1].Content!).RootElement.GetProperty("skills")[0];
                    Assert.Equal(("part", sent.Count - 1), (item.GetProperty("delivery").GetString(), item.GetProperty("part").GetInt32()));
                    read += item.GetProperty("body").GetString();
                }
                return Task.FromResult(sent.Count > parts ? LargeToolIteration(sent.Count, 20_000) : Tools(new HarnessToolCall($"read-{sent.Count}", SkillLookupTool.Name,
                    sent.Count == 1 ? $"{{\"id\":\"{skill.Id}\"}}" : $"{{\"id\":\"{skill.Id}\",\"part\":{sent.Count}}}")));
            });

            await fixture.ExecuteAsync(executor, metrics, fixture.Maintenance(metrics, broadcaster), skillStore: store);

            Assert.Equal(skill.Body, read);
            Assert.Equal(1, await fixture.SuccessfulCompactionCountAsync());
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }

        // Not attached: a matching task brings the card only. On a large context one call returns the whole text, and the next
        // one says that it is already there.
        [PostgreSqlFact]
        public async Task AMatchingLargeSkillIsNamedAndReadWholeOnALargeContext()
        {
            await using var fixture = await Fixture.CreateAsync();
            var (skill, store) = await OwnSkillAsync(fixture, 60_000, SkillMode.Active, attach: false);
            var metrics = new Metrics(fixture.Claim.ProviderType, compactable: true, countDivisor: 4, contextMaximum: 200_000);
            var turns = 0;
            var executor = new Executor(fixture.Claim.ProviderType, request =>
            {
                Assert.Equal([SkillContextSession.Render(skill, SkillForm.Card)], Guidance(request));
                if (++turns > 1)
                {
                    var item = JsonDocument.Parse(request.Messages[^1].Content!).RootElement.GetProperty("skills")[0];
                    Assert.Equal(turns == 2 ? "full" : "already_available", item.GetProperty("delivery").GetString());
                    if (turns == 2) Assert.Equal(skill.Body, item.GetProperty("body").GetString());
                    else return Task.FromResult(Done());
                }
                return Task.FromResult(Tools(new HarnessToolCall($"read-{turns}", SkillLookupTool.Name, $"{{\"id\":\"{skill.Id}\"}}")));
            });

            await fixture.ExecuteAsync(executor, metrics, skillStore: store);

            Assert.Equal(3, turns);
            Assert.Equal("succeeded", await fixture.RunStatusAsync());
        }
    }
}
