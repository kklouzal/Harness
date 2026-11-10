using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerTimerComputeCases
    {
        // AC39 end to end, spec 13.3: the model schedules a timer through the real tool in a real run, so nothing it holds pins the
        // Pod and a reconcile stops it. The real wake worker then delivers the timer as a queued run, which starts nothing by itself:
        // a new generation comes only when that run reaches a tool that needs one. Only the Pod is a stand-in (staging proves a real one).
        // A schema of its own: another class's coordinator in the shared one would retire this owner's generation on its pass.
        [PostgreSqlFact]
        public async Task AC39_AFutureTimerReleasesComputeThroughAStopAndLaterWakesANewGeneration()
        {
            var token = TestContext.Current.CancellationToken;
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreatePrivateInstanceFixture(schema);
            var workspaces = Workspace(fixture);
            await using var rig = new OwnerRuntimeCoordinatorPostgreSqlTests.WorkRig(fixture.ConnectionString,
                new InProcessExecRuntime(root => workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId)));
            await rig.StartAsync();
            var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            using var wakeSignal = new ConversationWakeSignal();
            var wakeStore = new ConversationWakeStore(configuration, wakeSignal);
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", """{"command":"printf first > first.txt","background":false}""")),
                    2 => Sse(HttpStatusCode.OK, ToolStream("call_2", YieldUntilTool.Name, """{"delay_seconds":4,"reason":"Check back."}""")),
                    3 => Sse(HttpStatusCode.OK, ToolStream("call_3", "exec", """{"command":"cat first.txt > second.txt","background":false}""")),
                    _ => Sse(HttpStatusCode.OK, TextStream("Done", 7, 3, 3))
                })));
                async Task RunOnceAsync()
                {
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    // The run's own hold, released when its resources close, as RunWorker does.
                    await using var runtime = new RetainedExecRuntime(rig.Coordinator, claim.OwnerUserId, OwnerRuntimePurpose.Run);
                    await ExecuteClaimedRunAsync(fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(30)),
                        workspaces, client, claim,
                        providerContextService: CreateProviderContextService(),
                        execRuntime: runtime,
                        conversationWakeStore: wakeStore,
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(4096, interactiveSessionLimit: 5));
                }
                async Task<T> ReadAsync<T>(string sql)
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync(token);
                    await using var command = new NpgsqlCommand(sql, connection);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    return (T)(await command.ExecuteScalarAsync(token))!;
                }

                await RunOnceAsync();
                Assert.Equal(1, rig.Pods.Creates);
                var workspace = workspaces.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(workspace, "first.txt"), token));
                Assert.Equal(1L, await ReadAsync<long>(
                    "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@conversation AND kind='timer' AND delivered_at IS NULL AND wake_at > clock_timestamp()"));

                // Waiting on a timer is no work: the run ended, nothing pins it, and the next pass stops the Pod before the timer is due.
                await rig.ReviewAsync();
                Assert.Equal(OwnerRuntimeStates.Draining, await rig.StateAsync(fixture.UserId));
                Assert.Empty(rig.Pods.Pods);
                await rig.ReviewAsync();
                Assert.Equal(OwnerRuntimeStates.Stopped, await rig.StateAsync(fixture.UserId));
                Assert.Null(rig.Coordinator.TryRunning(fixture.UserId));
                Assert.Equal(1L, await ReadAsync<long>(
                    "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@conversation AND kind='timer' AND delivered_at IS NULL"));

                // The real wake worker delivers it when due, with no Pod running.
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var runSignal = new RunWorkerWakeSignal();
                var readiness = new DatabaseInitializationReadiness();
                readiness.MarkReady();
                var recovered = new ServerRecoveryReadiness();
                recovered.MarkRunsRecovered();
                recovered.MarkJobsRecovered();
                using var worker = new ConversationWakeWorker(wakeStore, wakeSignal, runSignal, new RunSteeringCoordinator(),
                    new ProviderPluginDescriptorCatalog([new ConversationWakePostgreSqlTests.TestChatPlugin()]), broadcaster, readiness, recovered,
                    TimeProvider.System, NullLogger<ConversationWakeWorker>.Instance);
                await worker.StartAsync(token);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    while (await ReadAsync<long>("SELECT count(*) FROM runs WHERE conversation_id=@conversation AND status='queued'") == 0)
                        await Task.Delay(100, deadline.Token);
                }
                finally { await worker.StopAsync(CancellationToken.None); }
                Assert.Equal(1, rig.Pods.Creates);
                Assert.Equal(OwnerRuntimeStates.Stopped, await rig.StateAsync(fixture.UserId));

                // Its run's first tool starts a new generation, and what the old one wrote is still there.
                await RunOnceAsync();
                Assert.Equal(2, rig.Pods.Creates);
                Assert.Equal(OwnerRuntimeStates.Ready, await rig.StateAsync(fixture.UserId));
                Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(workspace, "second.txt"), token));
                Assert.Equal(1L, await ReadAsync<long>(
                    "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@conversation AND kind='timer' AND delivered_at IS NOT NULL"));
                Assert.Equal(4, providerCalls);
                await rig.ReviewAsync();
                Assert.Equal(OwnerRuntimeStates.Draining, await rig.StateAsync(fixture.UserId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
