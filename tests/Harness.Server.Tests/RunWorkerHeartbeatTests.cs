using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// An agent's heartbeat through the real run loop: what a provider is sent for one beat after another, and what the agent's own
// cron tools may do to it.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerHeartbeatCases
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        private sealed record Rig(Fixture Fixture, CronJobStore Jobs, HeartbeatStore Heartbeats, ProviderRegistryStore Registry, ProviderConfig Provider)
        {
            internal async Task<CronJobRecord> SaveAsync(string prompt)
            {
                var saved = await Heartbeats.SaveAsync(Fixture.UserId, Fixture.AgentId, new(true, prompt, 3_600, null, Provider, Provider.Model, null),
                    (await Jobs.GetHeartbeatAsync(Fixture.UserId, Fixture.AgentId, Token))?.Revision, DateTime.UtcNow, Token);
                Assert.Equal(CronMutationStatus.Succeeded, saved.Status);
                return saved.Job!;
            }

            /// <summary>Claims and runs the next queued run against a provider that answers with these, and returns what it was sent.</summary>
            internal async Task<(RunWorker.RunClaim Claim, List<JsonElement> Requests)> RunAsync(params string[] answers)
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(System.Net.HttpStatusCode.OK, answers[requests.Count - 1]);
                }));
                var claim = (await RunWorker.ClaimAsync(Fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(Fixture.ConnectionString, null, Workspace(Fixture), client, claim,
                    providerContextService: CreateProviderContextService(contextMaximum: 65_536), cronJobStore: Jobs, providerRegistry: Registry, cancellationToken: Token);
                return (claim, requests);
            }

            internal async Task<(RunWorker.RunClaim Claim, List<JsonElement> Requests)> BeatAsync(params string[] answers)
            {
                Assert.Equal(CronMutationStatus.Succeeded, (await Heartbeats.RunNowAsync(Fixture.UserId, Fixture.AgentId, DateTime.UtcNow, Token)).Status);
                return await RunAsync(answers);
            }
        }

        private static async Task<Rig> CreateAsync()
        {
            var fixture = await CreateFixture();
            var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused", "http://stub/prefix/", "test-model", "1");
            var jobs = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(),
                new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), NullLogger<ConversationDeletionSettlement>.Instance));
            var registry = new ProviderRegistryStore(configuration);
            return new(fixture, jobs, new(configuration, jobs), registry, (await registry.GetDefaultChatAsync(fixture.UserId, Token))!);
        }

        private static string[] Messages(JsonElement request) => [.. request.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText())];

        [PostgreSqlFact]
        public async Task EveryBeatSendsTheSameToolsAndSystemPromptAndNeverALongerConversation()
        {
            var rig = await CreateAsync();
            try
            {
                // The conversation's own turn first: it is a foreground request with this conversation's history.
                var (ordinary, _) = await rig.RunAsync(TextStream("Hello."));
                Assert.False(ordinary.Heartbeat);
                await rig.SaveAsync("Look at the build server.");

                var (claim, first) = await rig.BeatAsync(TextStream("NO_REPLY"));
                Assert.True(claim.Heartbeat);
                var (_, second) = await rig.BeatAsync(TextStream("Build 7 failed."));
                // A beat that used a tool and found something leaves nothing behind but its report.
                var (_, third) = await rig.BeatAsync(ToolStream("list", CronTools.ListName, "{}"), TextStream("NO_REPLY"));
                var (_, fourth) = await rig.BeatAsync(TextStream("NO_REPLY"));

                var beats = new[] { first[0], second[0], third[0], fourth[0] };
                Assert.Single(beats.Select(request => request.GetProperty("tools").GetRawText()).Distinct());
                Assert.All(beats, request => Assert.Equal(2, request.GetProperty("messages").GetArrayLength()));
                Assert.Single(beats.Select(request => Messages(request)[0]).Distinct());
                // Nothing to compare with yet: the first two requests are the same, byte for byte.
                Assert.Equal(first[0].GetRawText(), second[0].GetRawText());
                // From then on the same prompt with the last report behind it, so what was sent before stays a prefix.
                string Input(JsonElement request) => request.GetProperty("messages")[1].GetProperty("content").GetString()!;
                Assert.Equal(Input(third[0]), Input(fourth[0]));
                Assert.StartsWith(Input(first[0]), Input(third[0]), StringComparison.Ordinal);
                Assert.EndsWith("Build 7 failed.", Input(third[0]), StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TheAgentSeesItsHeartbeatButItsCronToolsCannotChangeIt()
        {
            var rig = await CreateAsync();
            try
            {
                var job = await rig.SaveAsync("Look at the build server.");
                string Edit(string id, object arguments) => ToolStream(id, CronTools.EditName, JsonSerializer.Serialize(arguments));
                await rig.RunAsync(
                    ToolStream("list", CronTools.ListName, JsonSerializer.Serialize(new { job_id = job.Id })),
                    Edit("edit", new { action = "edit", job_id = job.Id, expected_revision = job.Revision, prompt = "Do nothing." }),
                    Edit("pause", new { action = "pause", job_id = job.Id, expected_revision = job.Revision }),
                    Edit("run", new { action = "run_now", job_id = job.Id, expected_revision = job.Revision }),
                    Edit("remove", new { action = "remove", job_id = job.Id, expected_revision = job.Revision }),
                    TextStream("done"));

                var executions = await ReadToolExecutions(rig.Fixture.ConnectionString, rig.Fixture.RunId);
                Assert.Equal(["succeeded", "execution_failed", "execution_failed", "execution_failed", "execution_failed"], executions.Select(execution => execution.Status));
                using var list = JsonDocument.Parse(executions[0].ProviderResultContent!);
                Assert.Contains("only the user changes it", list.RootElement.GetProperty("job").GetProperty("heartbeat").GetString(), StringComparison.Ordinal);
                Assert.All(executions.Skip(1), execution => Assert.Contains("Only the user can change", execution.ProviderResultContent!, StringComparison.Ordinal));
                var kept = (await rig.Jobs.GetHeartbeatAsync(rig.Fixture.UserId, rig.Fixture.AgentId, Token))!;
                Assert.Equal((job.Revision, job.Prompt, null, null), (kept.Revision, kept.Prompt, kept.PausedAt, kept.LastRun));
            }
            finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
        }
    }
}
