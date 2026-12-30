using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Server.Tests;

// Calls that this server follows itself and that move to the background (ForegroundCommands.HoldAsync): a command on a device or on
// SSH hosts, and an MCP call. The move itself is RunWorkerMovedCommandTests' subject.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task<string> NoticeAsync(MoveRig rig, Guid id) => await ScalarAsync<string>(rig.Fixture.ConnectionString,
        "SELECT content FROM conversation_wakes WHERE source_id=@id AND kind='exec_job'", id) ?? "";

    private static string LogOf(MoveRig rig, Guid id, string name) =>
        File.ReadAllText(rig.PathOf(ExecJobStore.JobOutputPath(rig.Fixture.ConversationId, id, name)));

    /// <summary>The call of the fixture's run that is running and can move now.</summary>
    private static async Task<Guid> MovableCallAsync(MoveRig rig)
    {
        Guid id = default;
        await TestWait.UntilAsync(async () =>
        {
            id = await ScalarAsync<Guid>(rig.Fixture.ConnectionString, """
                SELECT COALESCE((SELECT id FROM tool_executions WHERE run_id=@id AND status='running'),'00000000-0000-0000-0000-000000000000')
                """, rig.Fixture.RunId);
            return rig.Commands.IsRunning(rig.Fixture.UserId, rig.Fixture.ConversationId, id);
        });
        return id;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class HeldCallPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AMovedCallGoesOnAfterItsRunAndItsWholeResultComesOnce(bool succeeds)
        {
            await using var rig = await MoveRig.StartAsync();
            using var run = new CancellationTokenSource();
            var end = new TaskCompletionSource<string>();
            IHeldCall? held = null;
            var (id, outcome) = await rig.HoldAsync(call => { held = call; return end.Task; }, run: run.Token, succeeds: succeeds);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);

            var receipt = JsonNode.Parse((await outcome.WaitAsync(MoveDeadline)).Receipt!)!;
            Assert.Equal(("running", id), ((string?)receipt["status"], (Guid)receipt["job_id"]!));
            await run.CancelAsync(); // Its run's Stop is no longer its own.
            Assert.False(held!.Token.IsCancellationRequested);
            Assert.False(await held.AnsweredAsync());
            Assert.Equal(1, rig.Owners.LiveLeases); // The job's own hold on the Pod.
            Assert.Equal("running", await rig.JobStatusAsync(id));
            // No process of it is in the Pod, so it holds no lane there.
            Assert.Equal(1L, await rig.CountAsync("""
                SELECT count(*) FROM exec_jobs WHERE id=@id AND moved AND process_settled_at IS NOT NULL AND execution_runtime_instance_id IS NULL
                """, id));

            var result = "first line\n" + new string('x', 20_000) + "\nlast line";
            end.SetResult(result);
            await TestWait.UntilAsync(async () => await rig.JobStatusAsync(id) != "running");
            Assert.Equal(succeeds ? "succeeded" : "execution_failed", await rig.JobStatusAsync(id));
            Assert.Equal(result, LogOf(rig, id, "stdout.log"));
            var notice = await NoticeAsync(rig, id);
            Assert.Contains("\nlast line", notice, StringComparison.Ordinal);
            Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            await TestWait.UntilAsync(() => rig.Owners.LiveLeases == 0);
        }

        [PostgreSqlFact]
        public async Task ACallThatEndsFirstKeepsItsResultAndCannotMoveAfterItsAnswer()
        {
            await using var rig = await MoveRig.StartAsync();
            var answered = new TaskCompletionSource();
            var end = new TaskCompletionSource<string>();
            var (id, outcome) = await rig.HoldAsync(async held =>
            {
                Assert.True(await held.AnsweredAsync());
                answered.SetResult();
                return await end.Task;
            }, runtime: false);
            await answered.Task.WaitAsync(MoveDeadline);

            Assert.Equal(ForegroundCommands.MoveState.Finished, (await rig.MoveAsync(id)).State);
            end.SetResult("whole");

            Assert.Equal(("whole", null), await outcome.WaitAsync(MoveDeadline));
            Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            Assert.False(rig.Commands.IsRunning(rig.Fixture.UserId, rig.Fixture.ConversationId, id));
        }

        // Before the move the run's Stop ends the call, after it the job's cancellation or the end of the server.
        [PostgreSqlTheory]
        [InlineData("run")]
        [InlineData("job")]
        [InlineData("server")]
        public async Task WhoeverAnswersForTheCallEndsIt(string by)
        {
            await using var rig = await MoveRig.StartAsync();
            using var run = new CancellationTokenSource();
            var ended = false;
            var (id, outcome) = await rig.HoldAsync(async held =>
            {
                try { await Task.Delay(Timeout.Infinite, held.Token); }
                catch (OperationCanceledException) when (by == "server") { return "one of two hosts answered"; } // As a call on several hosts reports it.
                finally { ended = true; }
                return "";
            }, run: run.Token, succeeds: false, runtime: false);
            if (by == "run")
            {
                await run.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outcome.WaitAsync(MoveDeadline));
                Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            }
            else
            {
                Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
                if (by == "job") rig.Cancellations.Cancel(id);
                else await rig.Worker.StopAsync(CancellationToken.None);
                await rig.SettledAsync(id);
                Assert.Equal((by == "job" ? "cancelled" : "interrupted", 1L), (await rig.JobStatusAsync(id), await rig.NoticesAsync()));
                if (by == "server") Assert.Equal("one of two hosts answered", LogOf(rig, id, "stdout.log"));
            }
            Assert.True(ended);
        }

        [PostgreSqlFact]
        public async Task TheAgentsSettingMovesACallAndItCountsTowardTheOwnersMost()
        {
            await using var rig = await MoveRig.StartAsync(policy: new(1, 1, 8, 1));
            var (first, second) = (new TaskCompletionSource<string>(), new TaskCompletionSource<string>());
            var (id, moved) = await rig.HoldAsync(_ => first.Task, TimeSpan.FromMilliseconds(50), runtime: false);
            Assert.Contains("as this agent is set up", (await moved.WaitAsync(MoveDeadline)).Receipt, StringComparison.Ordinal);

            var (other, outcome) = await rig.HoldAsync(_ => second.Task, runtime: false);
            var refused = await rig.MoveAsync(other);
            Assert.Equal(ForegroundCommands.MoveState.Refused, refused.State);
            Assert.Contains("1 is the most", refused.Error, StringComparison.Ordinal);
            second.SetResult("own");
            Assert.Equal(("own", null), await outcome.WaitAsync(MoveDeadline));
            first.SetResult("later");
            await TestWait.UntilAsync(async () => await rig.JobStatusAsync(id) == "succeeded");
        }

        // Steer, as for a command on Harness.
        [PostgreSqlFact]
        public async Task ACallMakesWayForAMessageToTheWorkingAgent()
        {
            await using var rig = await MoveRig.StartAsync();
            var end = new TaskCompletionSource<string>();
            var (id, outcome) = await rig.HoldAsync(_ => end.Task, runtime: false);
            await ExecuteAsync(rig.Fixture.ConnectionString, """
                INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,id,'steer','Change of plan','boundary','pending' FROM runs WHERE id=@id;
                """, rig.Fixture.RunId);
            rig.Steering.NotifyMessageAccepted(rig.Fixture.RunId);
            Assert.Contains("The user sent a message for this turn", (await outcome.WaitAsync(MoveDeadline)).Receipt, StringComparison.Ordinal);
            end.SetResult("later");
            await TestWait.UntilAsync(async () => await rig.JobStatusAsync(id) == "succeeded");
            Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
        }

        [PostgreSqlFact]
        public async Task AMoveThatCannotBeSavedEndsTheCallInsteadOfLosingIt()
        {
            await using var proxy = new DatabaseConnectionProxy(PostgreSqlFactAttribute.ConnectionString!);
            await using var rig = await MoveRig.StartAsync(serverConnection: proxy.ConnectionString);
            var ended = new TaskCompletionSource();
            var (id, outcome) = await rig.HoldAsync(async held =>
            {
                try { await Task.Delay(Timeout.Infinite, held.Token); }
                finally { ended.SetResult(); }
                return "";
            });
            rig.Owners.AfterAcquire = () => proxy.Refusing = true;

            var move = await rig.MoveAsync(id);

            Assert.Equal(ForegroundCommands.MoveState.Ended, move.State);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => outcome.WaitAsync(MoveDeadline));
            Assert.Contains("could not be saved. It was not run again.", failure.Message, StringComparison.Ordinal);
            Assert.True(ended.Task.IsCompleted);
            proxy.Refusing = false;
            Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            Assert.Equal(0, rig.Owners.LiveLeases);
        }

        // The output before the move and after it is one log on Harness, and the device's command is started once.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACommandOnADeviceMovesWithItsWholeOutput(bool cancelled)
        {
            await using var rig = await MoveRig.StartAsync();
            var node = await NodeRigAsync(of: rig.Fixture);
            var (sent, last, go) = (0, 0, false);
            node.Router.OnCall = (call, _) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call, Interlocked.Exchange(ref sent, 1) == 0 ? Terminal("running", "before ")
                    : Volatile.Read(ref go) ? new CompanionInspectResult("exited", 3, null, null, Interlocked.Exchange(ref last, 1) == 0 ? Stream("after", 7) : Stream("", 12), Stream(""),
                        "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")
                    : Terminal("running", "", 7)),
                _ => FakeDeviceRouter.Ok(call, new { })
            };
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, node.Token))!;
            var turn = NodeTurnAsync(node, claim, [(ExecTool.Name, new { command = "make", node = "dev-01" })], commands: rig.Commands);
            var id = await MovableCallAsync(rig);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
            var receipt = JsonNode.Parse((await turn.WaitAsync(MoveDeadline)).Single().Content)!;
            Assert.Equal(("running", true), ((string?)receipt["status"], (bool)receipt["background"]!));
            Assert.Equal("succeeded", await RunStatusAsync(node)); // The turn is over and the command is not.
            Assert.Equal(1L, await rig.CountAsync("SELECT count(*) FROM exec_jobs WHERE id=@id AND device_id IS NOT NULL AND device_job_id IS NULL", id));

            if (cancelled) rig.Cancellations.Cancel(id);
            else Volatile.Write(ref go, true);
            await TestWait.UntilAsync(async () => await rig.JobStatusAsync(id) != "running");
            Assert.Equal(cancelled ? "cancelled" : "failed", await rig.JobStatusAsync(id));
            Assert.Equal(cancelled ? "before " : "before after", LogOf(rig, id, "stdout.log"));
            Assert.Equal(cancelled ? 1 : 0, node.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.ProcessCancel));
            Assert.Single(node.Router.Calls, call => call.Method == CompanionProtocol.Methods.ProcessStart);
            Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            if (!cancelled) Assert.Contains("before after", await NoticeAsync(rig, id), StringComparison.Ordinal);
        }

        // The device ends its commands when the server's connection goes. Whoever starts next says so, once, and wakes the agent.
        [PostgreSqlFact]
        public async Task AServerThatStartsAgainReportsACommandOnADeviceItNoLongerFollows()
        {
            await using var node = await NodeRigAsync();
            var claim = (await RunWorker.ClaimAsync(node.Fixture.ConnectionString, node.Token))!;
            var id = await InsertSessionAsync(node, claim.Id, "unused");
            await node.SqlAsync("""
                UPDATE exec_jobs SET pty_rows=NULL,pty_columns=NULL,device_job_id=NULL,moved=TRUE,steer_on_complete=TRUE,timeout_policy='default',timeout_seconds=60 WHERE id=@id;
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                """, ("id", id), ("run", claim.Id));
            var (supervisor, _, _) = JobRig(node);
            using var stop = new CancellationTokenSource();
            await supervisor.StartAsync(stop.Token);
            try
            {
                await EventuallyAsync(() => node.ScalarAsync<string>("SELECT status FROM exec_jobs WHERE id=@id", ("id", id)), status => status == "interrupted", "the command");
                Assert.Equal(1L, await node.ScalarAsync<long>($"""
                    SELECT count(*) FROM conversation_wakes wake WHERE wake.source_id=@id AND wake.content LIKE '%restarted while this command was running%'
                        AND {ConversationWakeStore.AutonomousWakeSql}
                    """, ("id", id)));
                Assert.Empty(node.Router.Calls);
            }
            finally
            {
                await stop.CancelAsync();
                await supervisor.StopAsync(CancellationToken.None);
            }
        }

        // An image of a call that the model waited for is shown to it. One of a call in the background is saved and named.
        [PostgreSqlFact]
        public async Task AnMcpCallMovesAndItsImageIsSavedInsteadOfShown()
        {
            var token = TestContext.Current.CancellationToken;
            await using var rig = await MoveRig.StartAsync();
            await ConfigureCodexProvider(rig.Fixture);
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            var go = new TaskCompletionSource();
            var png = GeneratedImageSanitizerTests.CreatePng(false);
            reference.Tools = [McpReferenceServer.Tool("quick"), McpReferenceServer.Tool("slow")];
            reference.Call = async (request, _, _) =>
            {
                if (request.Name == "slow") await go.Task;
                return new CallToolResult { Content = [new TextContentBlock { Text = request.Name + " result" }, ImageContentBlock.FromBytes(png, "image/png")] };
            };
            var (store, connections, server) = await McpServerAsync(rig.Fixture, reference);
            await EnableAsync(rig.Fixture, server.Id, "quick", "slow");
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, token))!;
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, cancel) =>
            {
                foreach (var tool in new[] { "quick", "slow" })
                    results.Add(await request.OrderedToolCallback!(new(new(tool, "ref__" + tool, """{"text":"x"}"""), []), cancel));
                return new("t", "t", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
            }, supportsImageToolResults: true);
            var turn = ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspace, null, claim, providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                mcpTools: McpTestServices.Executor(store, connections), execRuntime: rig.Runtime, foregroundCommands: rig.Commands,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
            await TestWait.UntilAsync(() => reference.CalledTools.Contains("slow"));
            var id = await MovableCallAsync(rig);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
            await turn.WaitAsync(MoveDeadline);

            Assert.True(results[0].Image is not null, results[0].Content);
            Assert.Null(results[1].Image);
            Assert.Equal(("running", id), ((string?)JsonNode.Parse(results[1].Content)!["status"], (Guid)JsonNode.Parse(results[1].Content)!["job_id"]!));
            go.SetResult();
            await TestWait.UntilAsync(async () => await rig.JobStatusAsync(id) == "succeeded");
            var notice = await NoticeAsync(rig, id);
            Assert.Contains("slow result", notice, StringComparison.Ordinal);
            Assert.Contains("the call ran in the background", notice, StringComparison.Ordinal);
            Assert.Contains($".harness/mcp-output/{id:N}/", notice, StringComparison.Ordinal);
            Assert.Contains("MCP call ref/slow", notice, StringComparison.Ordinal);
            Assert.Single(Directory.GetFiles(rig.PathOf($".harness/mcp-output/{id:N}")));
            Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            Assert.Equal(["quick", "slow"], reference.CalledTools);
        }

        [PostgreSqlFact]
        public async Task ACommandOnAnSshHostMovesAndGoesOnThroughTheJobsPod()
        {
            Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
            await using var rig = await MoveRig.StartAsync();
            await ConfigureCodexProvider(rig.Fixture);
            await using var server = await SshdServer.StartAsync();
            await using var relayRuntime = await RelayRuntime.StartAsync();
            rig.Runtime.Relay = relayRuntime;
            var (ssh, _, relay) = SshServices(rig.Fixture.ConnectionString);
            await using var _ = relay;
            await RegisterHostAsync(ssh, rig.Fixture.UserId, server, "box", [], relayRuntime);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, SshToken))!;
            var command = $"echo before; while [ ! -e {rig.PathOf("go")} ]; do sleep 0.02; done; echo after";
            var turn = SshTurnAsync(rig.Fixture, claim, ssh, rig.Runtime, [(SshTool.Name, new { action = "run", targets = new[] { "box" }, command })],
                commands: rig.Commands);
            var id = await MovableCallAsync(rig);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
            var receipt = JsonNode.Parse((await turn.WaitAsync(MoveDeadline)).Single().Content)!;
            Assert.Equal("running", (string?)receipt["status"]);
            Assert.Equal(1, rig.Owners.LiveLeases);
            rig.Go();
            await TestWait.UntilAsync(async () => await rig.JobStatusAsync(id) == "succeeded");
            var result = JsonNode.Parse(LogOf(rig, id, "stdout.log"))!["results"]!.AsArray().Single()!;
            Assert.Equal((SshStatuses.Ok, 0, "before\nafter\n"), ((string)result["status"]!, (int)result["exit_code"]!, (string)result["stdout"]!));
            Assert.Contains("ssh box: echo before", await NoticeAsync(rig, id), StringComparison.Ordinal);
            await TestWait.UntilAsync(() => rig.Owners.LiveLeases == 0);
        }
    }
}
