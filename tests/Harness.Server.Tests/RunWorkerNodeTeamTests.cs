using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Server.Tests;

// Devices in coding conversations and in subagents (docs/execution.md#nodes) on the real run loop and PostgreSQL with a fake
// device: a project stays on Harness while the chosen device is used beside it, and a subagent uses the device exactly as the
// agent it works for, whose turns at the desktop and whose owner's approvals it shares.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static int _teamCalls;

    private static NodeToolService TeamService(NodeRig rig, WorkspaceSettings? workspaces = null, DeviceConfirmationService? confirmations = null)
    {
        var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
        workspaces ??= rig.Workspaces;
        return new(rig.Router, new PostgresDeviceCallJournal(configuration), rig.Books, configuration, workspaces, TimeProvider.System,
            new MediaAdmission(workspaces, new TestOwnerRuntimes(), configuration, TimeProvider.System),
            options: new NodeToolOptions
            {
                ReconnectGrace = TimeSpan.FromMilliseconds(50),
                PollInterval = TimeSpan.FromMilliseconds(5),
                DesktopKeepalive = TimeSpan.FromHours(1),
                DesktopTurnIdle = TimeSpan.FromMilliseconds(100),
                DesktopTurnWait = TimeSpan.FromSeconds(10)
            }, confirmations: confirmations);
    }

    // The desktop belongs to one run at a time, as the companion keeps it. Counts the runs it turned away.
    private static Func<int> ScriptOwnedDesktop(NodeRig rig)
    {
        ScriptDesktop(rig, TinyPng());
        var answer = rig.Router.OnCall;
        var gate = new Lock();
        Guid? owner = null;
        var busy = 0;
        rig.Router.OnCall = (call, token) =>
        {
            lock (gate)
                switch (call.Method)
                {
                    case CompanionProtocol.Methods.DesktopAcquire when owner is { } other && other != call.RunId:
                        busy++;
                        return new(call.CallId ?? Guid.NewGuid(), "error", null, new(CompanionProtocol.Errors.DesktopBusy, "Held by another run.", false, true), true);
                    case CompanionProtocol.Methods.DesktopAcquire:
                        owner = call.RunId;
                        break;
                    case CompanionProtocol.Methods.DesktopRelease when owner == call.RunId:
                        owner = null;
                        break;
                }
            return answer(call, token);
        };
        return () => busy;
    }

    // A subagent of a claimed run, at any depth, with its queued work claimed. Isolated: with a worktree of its own.
    private static async Task<RunWorker.RunClaim> SubagentAsync(NodeRig rig, RunWorker.RunClaim parent, int number, CodingRig? isolatedIn = null)
    {
        var (child, run) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.SqlAsync("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                SELECT @child,@owner,@agent,@title,provider_id,selected_model FROM conversations WHERE id=@parent;
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@child,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@child,@run,0,'user','Delegated work.');
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,parent_member_id,depth,conversation_id,handle,title,isolation)
                SELECT @run,@owner,@conversation,@parent,above.id,COALESCE(above.depth,0)+1,@child,@handle,@title,@isolation
                FROM (VALUES(1)) one(n) LEFT JOIN team_members above ON above.conversation_id=@parent;
            INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,child_conversation_id,member_id)
                SELECT @run,@owner,@parent,@parent_run,execution_scope_id,@child,@run FROM runs WHERE id=@parent_run;
            """, ("child", child), ("run", run), ("parent", parent.ConversationId), ("parent_run", parent.Id), ("handle", $"task-{number}"),
            ("title", $"Task {number}"), ("isolation", isolatedIn is null ? "shared" : "worktree"));
        if (isolatedIn is not null)
            await rig.SqlAsync("""
                INSERT INTO project_branches(conversation_id,project_id,owner_user_id,agent_id,branch_name,base_commit,worktree_state,source_conversation_id)
                    SELECT @child,project_id,@owner,@agent,@branch,base_commit,'pending',@conversation FROM project_branches WHERE conversation_id=@conversation;
                INSERT INTO coding_conversations(conversation_id,owner_user_id,project_id) VALUES(@child,@owner,@project);
                """, ("child", child), ("branch", $"harness/sub/lead-12345678/task-{number}"), ("project", isolatedIn.ProjectId));
        var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
        Assert.Equal(run, claim.Id);
        Assert.True(claim.IsSubagent);
        Assert.Equal((parent.DefaultNodeId, parent.NodeScope), (claim.DefaultNodeId, claim.NodeScope));
        return claim;
    }

    // One native turn of a claimed run whose model does this.
    private static Task ActAsync(NodeRig rig, RunWorker.RunClaim claim, NodeToolService service, CodingRig? coding,
        Func<HarnessTurnRequest, Func<string, object, Task<HarnessToolResult>>, Task> act, IExecRuntime? runtime = null, ToolCallPolicyChain? policy = null,
        McpToolExecutor? mcp = null)
    {
        var workspaces = coding?.Workspaces ?? rig.Workspaces;
        var executor = new DelegateTurnExecutor(async (_, request, token) =>
        {
            await act(request, (tool, arguments) => request.OrderedToolCallback!(
                new(new($"team-call-{Interlocked.Increment(ref _teamCalls)}", tool, JsonSerializer.Serialize(arguments)), []), token));
            return new($"thread-{claim.ConversationId:N}", $"turn-{claim.Id:N}", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
        }, supportsImageToolResults: true, supportsVideoToolResults: true);
        return ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, workspaces, null, claim, providerTurnExecutor: executor,
            providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution, nodeTools: service, toolPolicy: policy,
            execRuntime: runtime ?? new RecordingExecRuntime(workspaces), runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100),
            executionRoots: coding?.Roots, coding: coding?.Hooks, mcpTools: mcp);
    }

    private static string? Code(HarnessToolResult result) => (string?)JsonNode.Parse(result.Content)!["code"];

    private static void SkipWithoutGit() =>
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerNodeTeamCases
    {
        // The desktop tools of a subagent, at any depth, are its parent's, on its parent's device, its screenshots reach its own
        // model, and it gets the desktop while the parent's run still works.
        [PostgreSqlTheory]
        [InlineData("chat")]
        [InlineData("coding")]
        [InlineData("coding with a worktree of its own")]
        public async Task ASubagentUsesTheDesktopAsItsParentDoesAndTheyTakeTurns(string where)
        {
            if (where != "chat") SkipWithoutGit();
            await using var rig = await NodeRigAsync();
            await InsertDeviceAsync(rig.Fixture, "other-01");
            using var coding = where == "chat" ? null : await CodingRigAsync(rig.Fixture);
            var isolated = where.EndsWith("its own", StringComparison.Ordinal);
            var service = TeamService(rig, coding?.Workspaces);
            var busy = ScriptOwnedDesktop(rig);
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var parent = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, where == "chat" ? NodeScopes.AnyDevice : NodeScopes.Project), (parent.DefaultNodeId, parent.NodeScope));
            var act = new { frame_id = "frame-1", actions = new object[] { new { op = "click", x = 0, y = 0 } } };
            await ActAsync(rig, parent, service, coding, async (parentRequest, parentCall) =>
            {
                Assert.True((await parentCall(NodeTools.DesktopViewName, new { })).Success);

                var child = await SubagentAsync(rig, parent, 1, isolated ? coding : null);
                await ActAsync(rig, child, service, coding, async (request, call) =>
                {
                    foreach (var name in new[] { NodeTools.DesktopViewName, NodeTools.DesktopActName, NodeTools.DesktopRecordName })
                        Assert.Same(parentRequest.Tools!.Single(tool => tool.Name == name), request.Tools!.Single(tool => tool.Name == name));
                    var view = await call(NodeTools.DesktopViewName, new { });
                    Assert.True(view.Success, view.Content);
                    Assert.NotNull(view.Image);
                    var receipt = JsonNode.Parse(view.Content)!;
                    Assert.Equal("dev-01", (string)receipt["node"]!);
                    var root = coding is null ? rig.WorkspaceOf : isolated
                        ? Path.Combine(Path.GetDirectoryName(coding.Worktree)!, child.ConversationId.ToString("D")) : coding.Worktree;
                    Assert.True(File.Exists(Path.Combine(root, (string)receipt["workspace_path"]!)));
                    Assert.True((await call(NodeTools.DesktopActName, act)).Success);

                    var nested = await SubagentAsync(rig, child, 2);
                    await ActAsync(rig, nested, service, coding, async (_, nestedCall) =>
                    {
                        var nestedView = await nestedCall(NodeTools.DesktopViewName, new { });
                        Assert.True(nestedView.Success, nestedView.Content);
                        Assert.NotNull(nestedView.Image);
                        Assert.True((await nestedCall(NodeTools.DesktopActName, act)).Success);
                    });
                    Assert.Equal(CompanionProtocol.Errors.FrameUnknown, Code(await call(NodeTools.DesktopActName, act)));
                    Assert.True((await call(NodeTools.DesktopViewName, new { })).Success);
                });

                // What the parent last saw is no longer the screen: it looks before it acts, and nothing went to the device.
                var performed = rig.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.DesktopPerform);
                var stale = await parentCall(NodeTools.DesktopActName, act);
                Assert.False(stale.Success);
                Assert.Equal(CompanionProtocol.Errors.FrameUnknown, Code(stale));
                Assert.Contains("Call desktop_view", stale.Content, StringComparison.Ordinal);
                Assert.Equal(performed, rig.Router.Calls.Count(call => call.Method == CompanionProtocol.Methods.DesktopPerform));
                Assert.True((await parentCall(NodeTools.DesktopViewName, new { })).Success);
                Assert.True((await parentCall(NodeTools.DesktopActName, act)).Success);
            });
            Assert.Equal(0, busy());
            Assert.Equal(3L, await rig.ScalarAsync<long>("SELECT count(*) FROM runs WHERE owner_user_id=@owner AND status='succeeded'"));
        }

        [PostgreSqlFact]
        public async Task TwoSubagentsAtWorkAtOnceShareOneDesktopWithoutBeingTurnedAway()
        {
            await using var rig = await NodeRigAsync();
            var service = TeamService(rig);
            var busy = ScriptOwnedDesktop(rig);
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var parent = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await ActAsync(rig, parent, service, null, async (_, _) =>
            {
                var children = new[] { await SubagentAsync(rig, parent, 1), await SubagentAsync(rig, parent, 2) };
                await Task.WhenAll(children.Select(child => ActAsync(rig, child, service, null, async (_, call) =>
                {
                    for (var round = 0; round < 3; round++)
                    {
                        // On a busy machine the other one may get its turn between the look and the click: then it looks again, as told.
                        for (var look = 0; ; look++)
                        {
                            var view = await call(NodeTools.DesktopViewName, new { });
                            Assert.True(view.Success, view.Content);
                            var acted = await call(NodeTools.DesktopActName, new { frame_id = "frame-1", actions = new object[] { new { op = "click", x = 0, y = 0 } } });
                            if (acted.Success) break;
                            Assert.Equal(CompanionProtocol.Errors.FrameUnknown, Code(acted));
                            Assert.True(look < 20, "The desktop changed hands before every click.");
                        }
                        // Its model thinks for longer than a turn is kept for it.
                        await Task.Delay(150, rig.Token);
                    }
                })));
            });
            Assert.Equal(0, busy());
        }

        // A subagent's owner is in the conversation of its main agent: the approval is asked there, whatever the depth, and one
        // for this conversation counts for all of them.
        [PostgreSqlFact]
        public async Task ASubagentsDeviceCallIsApprovedInTheConversationOfItsMainAgent()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            ScriptExec(rig);
            var confirmations = Confirmations(rig.Fixture.ConnectionString);
            var service = TeamService(rig, confirmations: confirmations);
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var owner = rig.Fixture.UserId;
            async Task<IReadOnlyList<DeviceConfirmationService.View>> PendingAsync(Guid conversation)
            {
                await using var scope = await OwnerDb.ScopeAsync(rig.Fixture.ConnectionString, owner, rig.Token);
                return await DeviceConfirmationService.ListPendingAsync(scope.Connection, null, owner, conversation, rig.Token);
            }
            var parent = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await ActAsync(rig, parent, service, null, async (_, parentCall) =>
            {
                var child = await SubagentAsync(rig, parent, 1);
                await ActAsync(rig, child, service, null, async (_, childCall) =>
                {
                    var nested = await SubagentAsync(rig, child, 2);
                    await ActAsync(rig, nested, service, null, async (_, call) =>
                    {
                        var asked = call(ExecTool.Name, new { command = OutsideDelete });
                        var card = await PendingConfirmationAsync(rig);
                        Assert.Equal((nested.Id, "Task 2", OutsideDelete), (card.RunId, card.Subagent, card.Summary));
                        // Also at the call in the subagent's own transcript, and nowhere between.
                        Assert.Equal(card.Id, Assert.Single(await PendingAsync(nested.ConversationId)).Id);
                        Assert.Empty(await PendingAsync(child.ConversationId));
                        Assert.Equal(1L, await rig.ScalarAsync<long>(
                            "SELECT count(*) FROM user_notification_events WHERE conversation_id=@conversation AND device_confirmation_id=@id", ("id", card.Id)));
                        Assert.Equal(0, Starts(rig));
                        Assert.Equal("approved_conversation",
                            await confirmations.AnswerAsync(owner, rig.Fixture.ConversationId, card.Id, "conversation", null, "web", null, rig.Token));
                        Assert.True((await asked).Success);
                        Assert.Equal(1, Starts(rig));

                        // Another folder asks again; it may be answered in the subagent's transcript.
                        var other = call(ExecTool.Name, new { command = "rm /srv/other/new.log" });
                        var second = await PendingConfirmationAsync(rig);
                        Assert.Equal("declined", await confirmations.AnswerAsync(owner, nested.ConversationId, second.Id, "decline", null, "web", null, rig.Token));
                        Assert.Equal(NodeErrors.ConfirmationDeclined, Code(await other));
                        Assert.Equal(1, Starts(rig));
                    });
                    Assert.True((await childCall(ExecTool.Name, new { command = OutsideDelete })).Success);
                });
                Assert.True((await parentCall(ExecTool.Name, new { command = OutsideDelete })).Success);
                Assert.Equal(3, Starts(rig));
                Assert.Empty(await PendingAsync(rig.Fixture.ConversationId));
            });
        }

        [PostgreSqlFact]
        public async Task NobodyIsAskedForASubagentOfAScheduledRun()
        {
            await using var rig = await NodeRigAsync();
            await HelloAsync(rig);
            ScriptExec(rig);
            var service = TeamService(rig, confirmations: Confirmations(rig.Fixture.ConnectionString));
            await rig.SqlAsync("""
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,next_run_at,node_id)
                VALUES(@job,@owner,@agent,@conversation,'p',3600,60,FALSE,FALSE,clock_timestamp()+interval '1 day',@device);
                INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                VALUES(@job,@run,@owner,@agent,@conversation,clock_timestamp());
                """, ("job", Guid.NewGuid()), ("run", rig.Fixture.RunId));
            var parent = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            await ActAsync(rig, parent, service, null, async (_, _) =>
                await ActAsync(rig, await SubagentAsync(rig, parent, 1), service, null, async (_, call) =>
                {
                    var refused = await call(ExecTool.Name, new { command = OutsideDelete });
                    Assert.Equal(NodeErrors.ConfirmationUnavailable, Code(refused));
                    Assert.Contains("a scheduled run, or a subagent of one", refused.Content, StringComparison.Ordinal);
                }));
            Assert.Equal(0, Starts(rig));
            Assert.Equal(0L, await rig.ScalarAsync<long>("SELECT count(*) FROM device_action_confirmations WHERE owner_user_id=@owner"));
        }

        // computer-use__screenshot is an MCP server's tool: a server named computer-use with a tool named screenshot. The root's
        // selection is its subagents', at any depth, and a picture it returns reaches the subagent's model. Until 2026-12-30 no
        // agent could take one (the call failed after the server had answered, because its picture was not saved with it), and a
        // subagent's own subagents had no MCP tools (the selection was looked for in their parent's conversation, which has none).
        [PostgreSqlFact]
        public async Task AnMcpServersComputerUseToolsReachSubagentsAtAnyDepth()
        {
            await using var rig = await NodeRigAsync();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            reference.Tools = [McpReferenceServer.Tool("screenshot")];
            reference.Call = (_, _, _) => ValueTask.FromResult(new CallToolResult { Content = [ImageContentBlock.FromBytes(TinyPng(), "image/png")] });
            var (store, connections, server) = await McpServerAsync(rig.Fixture, reference, name: "computer-use");
            try
            {
                await EnableAsync(rig.Fixture, server.Id, "screenshot");
                const string Screenshot = "computer-use__screenshot";
                var parent = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
                await ActAsync(rig, parent, rig.Service, null, async (parentRequest, parentCall) =>
                {
                    var own = await parentCall(Screenshot, new { text = "x" });
                    Assert.True(own.Success, own.Content);
                    Assert.NotNull(own.Image);
                    var offered = JsonSerializer.Serialize(parentRequest.Tools!.Single(tool => tool.Name == Screenshot).InputSchema);
                    var child = await SubagentAsync(rig, parent, 1);
                    await ActAsync(rig, child, rig.Service, null, async (childRequest, childCall) =>
                    {
                        Assert.Equal(offered, JsonSerializer.Serialize(childRequest.Tools!.Single(tool => tool.Name == Screenshot).InputSchema));
                        var shot = await childCall(Screenshot, new { text = "x" });
                        Assert.True(shot.Success, shot.Content);
                        Assert.NotNull(shot.Image);
                        await ActAsync(rig, await SubagentAsync(rig, child, 2), rig.Service, null, async (_, call) =>
                        {
                            var nested = await call(Screenshot, new { text = "x" });
                            Assert.True(nested.Success, nested.Content);
                            Assert.NotNull(nested.Image);
                        }, mcp: McpTestServices.Executor(store, connections));
                    }, mcp: McpTestServices.Executor(store, connections));
                }, mcp: McpTestServices.Executor(store, connections));
                // Each of the three is shown in its transcript as well.
                Assert.Equal(3L, await rig.ScalarAsync<long>("SELECT count(*) FROM tool_media_previews p JOIN tool_executions t ON t.id=p.tool_execution_id WHERE t.owner_user_id=@owner"));

                // A picture beside an error the tool reports: a failed call, as the server said, not one Harness could not save.
                reference.Call = (_, _, _) => ValueTask.FromResult(new CallToolResult { IsError = true, Content = [ImageContentBlock.FromBytes(TinyPng(), "image/png")] });
                await QueueRunAsync(rig.Fixture, "Again");
                await ActAsync(rig, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!, rig.Service, null, async (_, call) =>
                {
                    var failed = await call(Screenshot, new { text = "x" });
                    Assert.False(failed.Success);
                    Assert.Contains("\"status\":\"tool_error\"", failed.Content, StringComparison.Ordinal);
                    Assert.NotNull(failed.Image);
                }, mcp: McpTestServices.Executor(store, connections));
            }
            finally { await McpTestServices.RemoveServerAsync(rig.Fixture.ConnectionString, "computer-use"); }
        }

        // The project is where commands and files without a node are, whatever device is chosen; the desktop tools go to the
        // chosen device; and a choice made while the run works counts from the next one.
        [PostgreSqlFact]
        public async Task ACodingConversationKeepsItsProjectOnHarnessAndUsesTheChosenDeviceBesideIt()
        {
            SkipWithoutGit();
            await using var rig = await NodeRigAsync();
            await InsertDeviceAsync(rig.Fixture, "other-01");
            using var coding = await CodingRigAsync(rig.Fixture);
            var service = TeamService(rig, coding.Workspaces);
            ScriptOwnedDesktop(rig);
            var desktop = rig.Router.OnCall;
            rig.Router.OnCall = (call, token) => call.Method switch
            {
                CompanionProtocol.Methods.ProcessStart => FakeDeviceRouter.Ok(call, new CompanionStartResult("job-1", 7)),
                CompanionProtocol.Methods.ProcessInspect => FakeDeviceRouter.Ok(call,
                    new CompanionInspectResult("exited", 0, null, null, ((CompanionInspectParams)call.Params!).StdoutOffset is > 0 and var read
                        ? Stream("", read) : Stream("on the device"), Stream(""), "2026-11-02T18:00:00Z", "2026-11-02T18:00:01Z")),
                _ => desktop(call, token)
            };
            var runtime = new RecordingExecRuntime(coding.Workspaces)
            {
                ExecutionOverride = _ => Task.FromResult(new ExecTool.ExecResult("succeeded", "in the worktree", "", 0, null, ProcessSettlementConfirmed: true))
            };
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.Project), (claim.DefaultNodeId, claim.NodeScope));
            await ActAsync(rig, claim, service, coding, async (request, call) =>
            {
                Assert.Contains(request.Messages, message => message.Content?.Contains("The user chose dev-01 for everything that is not the project's own files",
                    StringComparison.Ordinal) == true);
                Assert.Contains("in the worktree", (await call(ExecTool.Name, new { command = "make test" })).Content, StringComparison.Ordinal);
                Assert.Equal((1, 0), (runtime.CallCount, Starts(rig)));
                Assert.True((await call(FileTools.CreateName, new { path = "notes.md", content = "# Notes\n" })).Success);
                Assert.Equal("# Notes\n", await File.ReadAllTextAsync(Path.Combine(coding.Worktree, "notes.md"), rig.Token));

                var there = await call(ExecTool.Name, new { command = "make test", node = "dev-01" });
                Assert.Contains("on the device", there.Content, StringComparison.Ordinal);
                Assert.Equal((1, 1), (runtime.CallCount, Starts(rig)));
                await rig.SqlAsync("UPDATE conversations SET default_node_id=NULL WHERE id=@conversation");
                var view = await call(NodeTools.DesktopViewName, new { });
                Assert.True(view.Success, view.Content);
                Assert.Equal("dev-01", (string)JsonNode.Parse(view.Content)!["node"]!);
            }, runtime);

            // With none chosen any device can still be named, and a desktop tool that names none says so.
            await QueueRunAsync(rig.Fixture, "Next");
            var next = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((null, NodeScopes.Project), (next.DefaultNodeId, next.NodeScope));
            await ActAsync(rig, next, service, coding, async (request, call) =>
            {
                Assert.Contains(request.Messages, message => message.Content?.Contains("The user chose no device.", StringComparison.Ordinal) == true);
                Assert.Equal(NodeErrors.NodeRequired, Code(await call(NodeTools.DesktopViewName, new { })));
                Assert.True((await call(NodeTools.DesktopViewName, new { node = "dev-01" })).Success);
            }, runtime);
        }

        // A project's channel binding held to its device allows Harness and that device, and no other.
        [PostgreSqlFact]
        public async Task ACodingBindingHeldToItsDeviceAllowsThatDeviceAndHarnessOnly()
        {
            SkipWithoutGit();
            await using var rig = await NodeRigAsync();
            await InsertDeviceAsync(rig.Fixture, "other-01");
            using var coding = await CodingRigAsync(rig.Fixture);
            var service = TeamService(rig, coding.Workspaces);
            ScriptExec(rig);
            await rig.SqlAsync("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Node account','cloak','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,node_id,project_id)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Room','group','server','room',@device,@project);
                """, ("account", Guid.NewGuid()), ("project", coding.ProjectId));
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.ProjectFixed), (claim.DefaultNodeId, claim.NodeScope));
            await ActAsync(rig, claim, service, coding, async (_, call) =>
            {
                Assert.True((await call(FileTools.CreateName, new { path = "notes.md", content = "x", node = "harness" })).Success);
                Assert.True((await call(ExecTool.Name, new { command = "ls", node = "dev-01" })).Success);
                var refused = await call(ExecTool.Name, new { command = "ls", node = "other-01" });
                Assert.Equal(NodeErrors.NodeNotPermitted, Code(refused));
                Assert.DoesNotContain("other-01", JsonNode.Parse(refused.Content)!["available_nodes"]!.ToJsonString());
            });

            await rig.SqlAsync("UPDATE channel_bindings SET node_restricted=FALSE WHERE owner_user_id=@owner");
            await QueueRunAsync(rig.Fixture, "Next");
            var open = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString, rig.Token))!;
            Assert.Equal((rig.Device, NodeScopes.Project), (open.DefaultNodeId, open.NodeScope));
            await RunWorker.MarkFailedAsync(rig.Fixture.ConnectionString, open.OwnerUserId, open.Id, "Fixture run is not executed.");
        }

        // A file copied from a device into the worktree is a change of the project like any other; and Plan mode allows on the
        // device what only reads.
        [PostgreSqlFact]
        public async Task ACopyFromADeviceIsCheckpointedAndPlanModeOnlyReadsThere()
        {
            SkipWithoutGit();
            var fixture = await CreateFixture();
            await using var rig = await NodeRigOfAsync(fixture);
            using var coding = await CodingRigAsync(fixture);
            var service = TeamService(rig, coding.Workspaces);
            var payload = Encoding.UTF8.GetBytes("measured");
            var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            ScriptOwnedDesktop(rig);
            var desktop = rig.Router.OnCall;
            rig.Router.OnCall = (call, token) => call.Method switch
            {
                CompanionProtocol.Methods.ArtifactFromPath => FakeDeviceRouter.Ok(call, new CompanionArtifactInfo("artifact-2", payload.Length, digest, "text/plain", "2026-11-03T00:00:00Z")),
                CompanionProtocol.Methods.FileStat => FakeDeviceRouter.Ok(call, new CompanionStatResult("/home/me/a", "file", 2, null, null)),
                CompanionProtocol.Methods.FileRead => FakeDeviceRouter.Ok(call, new CompanionReadResult("/home/me/a", Convert.ToBase64String("hi"u8), 0, 2, new string('0', 64))),
                _ => desktop(call, token)
            };
            var capture = rig.Router.OnDownload!;
            rig.Router.OnDownload = async (artifact, destination) =>
            {
                if (artifact != "artifact-2") return await capture(artifact, destination);
                await destination.WriteAsync(payload);
                return new(new(Guid.NewGuid(), "ok", null, null, true), null, payload.Length);
            };
            string? uploaded = null;
            rig.Router.OnUpload = async (path, content, _, _, _) =>
            {
                using var reader = new StreamReader(content);
                uploaded = path + ": " + await reader.ReadToEndAsync();
                return new(Guid.NewGuid(), "ok", null, null, true);
            };
            await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation");

            async Task<List<JsonElement>> TurnAsync(params object[] calls)
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return requests.Count == 1 ? Sse(HttpStatusCode.OK, ToolCallsStream(calls)) : Sse(HttpStatusCode.OK, TextStream("Done."));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, coding.Workspaces, client, claim,
                    providerContextService: CreateProviderContextService(contextMaximum: 65_536), execRuntime: coding.Runtime,
                    toolPolicy: new([new PlanModeToolPolicy()]), executionRoots: coding.Roots, coding: coding.Hooks, nodeTools: service);
                await coding.Hooks.CommitTurnAsync(claim, rig.Token);
                return requests;
            }

            // The other side of a copy into the worktree is the chosen device, and a copy out of it names the device.
            var built = await TurnAsync(FunctionCall(0, "in", NodeTools.CopyName, new { from_path = "/home/me/a.txt", to_path = "data/a.txt" }));
            Assert.Contains("\"status\":\"copied\"", ToolMessageContent(built[1], "in"), StringComparison.Ordinal);
            Assert.Equal("measured", await File.ReadAllTextAsync(Path.Combine(coding.Worktree, "data", "a.txt"), rig.Token));
            Assert.Single(await coding.Store.ListCheckpointsAsync(fixture.UserId, fixture.ConversationId, 10, null, rig.Token),
                checkpoint => checkpoint.Kind == CodingCheckpointKind.Snapshot);
            await QueueRunAsync(fixture, "Send it back");
            var back = await TurnAsync(FunctionCall(0, "out", NodeTools.CopyName, new { from_path = "data/a.txt", to_node = "dev-01", to_path = "b.txt" }));
            Assert.Contains("\"status\":\"copied\"", ToolMessageContent(back[1], "out"), StringComparison.Ordinal);
            Assert.Equal("/home/me/b.txt: measured", uploaded);
            // A copy onto a device changed nothing in the worktree, so it made no checkpoint.
            Assert.Single(await coding.Store.ListCheckpointsAsync(fixture.UserId, fixture.ConversationId, 10, null, rig.Token),
                checkpoint => checkpoint.Kind == CodingCheckpointKind.Snapshot);

            await coding.Store.SetModeAsync(fixture.UserId, fixture.ConversationId, CodingMode.Plan, null, rig.Token);
            await QueueRunAsync(fixture, "Plan it");
            uploaded = null;
            var sent = rig.Router.Calls.Count;
            var plan = await TurnAsync(
                FunctionCall(0, "run", ExecTool.Name, new { command = "ls", node = "dev-01" }),
                FunctionCall(1, "edit", FileTools.CreateName, new { path = "/home/me/x", content = "x", node = "dev-01" }),
                FunctionCall(2, "click", NodeTools.DesktopActName, new { frame_id = "frame-1", actions = new object[] { new { op = "click", x = 0, y = 0 } } }),
                FunctionCall(3, "copy", NodeTools.CopyName, new { from_path = "/home/me/a.txt", to_path = "data/b.txt" }),
                FunctionCall(4, "send", NodeTools.CopyName, new { from_path = "data/a.txt", to_node = "dev-01", to_path = "c.txt" }));
            var notice = plan[0].GetProperty("messages").EnumerateArray().Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            Assert.Contains("On a device, file_read, file_list, file_search, desktop_view and desktop_record work", notice, StringComparison.Ordinal);
            foreach (var id in new[] { "run", "edit", "click", "copy", "send" })
                Assert.Contains("\"policy\":\"plan_mode\"", ToolMessageContent(plan[1], id));
            Assert.Contains("a shell command on a device cannot be held to reading only", ToolMessageContent(plan[1], "run"));
            Assert.Equal(sent, rig.Router.Calls.Count);
            Assert.Null(uploaded);
            Assert.False(File.Exists(Path.Combine(coding.Worktree, "data", "b.txt")));

            await QueueRunAsync(fixture, "Look");
            var look = await TurnAsync(
                FunctionCall(0, "read", FileTools.ReadName, new { path = "/home/me/a", node = "dev-01" }),
                FunctionCall(1, "view", NodeTools.DesktopViewName, new { }),
                FunctionCall(2, "keep", NodeTools.CopyName, new { from_path = "/home/me/a.txt", to_path = ".harness/plans/a.txt" }));
            Assert.Contains("hi", ToolMessageContent(look[1], "read"), StringComparison.Ordinal);
            Assert.Contains("frame-1", ToolMessageContent(look[1], "view"), StringComparison.Ordinal);
            Assert.Equal("measured", await File.ReadAllTextAsync(Path.Combine(coding.Worktree, ".harness", "plans", "a.txt"), rig.Token));
        }
    }
}
