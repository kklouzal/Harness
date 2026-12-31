using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Coding conversations through the real run loop: the overlay prompt and git tools reach the
// provider, a mutating tool group records a checkpoint, the git tools execute, the run's settlement
// commits the turn, and plan mode refuses writes outside the plan directory with a notice frame.
public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed record CodingRig(WorkspaceSettings Workspaces, CodingStore Store, CodingService Service, CodingRunHooks Hooks,
        ExecutionRootResolver Roots, ManagedGitRuntime Runtime, Guid ProjectId, string Worktree) : IDisposable
    {
        public void Dispose()
        {
            if (!Directory.Exists(Workspaces.ManagedRootPath)) return;
            foreach (var file in Directory.EnumerateFiles(Workspaces.ManagedRootPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Workspaces.ManagedRootPath, recursive: true);
        }
    }

    private static async Task<CodingRig> CodingRigAsync(Fixture fixture)
    {
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-run-coding-" + fixture.RunId.ToString("N"));
        Directory.CreateDirectory(root);
        var workspaces = TestWorkspaces.Create(root);
        var runtime = new ManagedGitRuntime(workspaces);
        var store = new CodingStore(fixture.ConnectionString);
        var service = new CodingService(store, new GitEngine(new GitRunnerClient(new TestOwnerRuntimes(runtime)), TimeProvider.System), workspaces,
            new CodingConversationGates(), NullLogger<CodingService>.Instance);
        var token = TestContext.Current.CancellationToken;
        var project = (await service.CreateProjectAsync(fixture.UserId, "Run project " + fixture.RunId.ToString("N")[..6], "main",
            fixture.AgentId, null, null, null, null, token)).Project;
        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var bind = new NpgsqlCommand("""
                INSERT INTO project_branches(conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                VALUES (@conversation, @project, @owner, @agent, @branch, @base, 'pending');
                INSERT INTO coding_conversations(conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
                """, connection);
            bind.Parameters.AddWithValue("conversation", fixture.ConversationId);
            bind.Parameters.AddWithValue("project", project.Id);
            bind.Parameters.AddWithValue("owner", fixture.UserId);
            bind.Parameters.AddWithValue("agent", fixture.AgentId);
            bind.Parameters.AddWithValue("branch", CodingSchema.BranchName("Conversation", fixture.ConversationId));
            bind.Parameters.AddWithValue("base", project.MainCommit!);
            await bind.ExecuteNonQueryAsync(token);
        }
        var hooks = new CodingRunHooks(service, NullLogger<CodingRunHooks>.Instance);
        var worktree = Path.Combine(root, WorkspaceSettings.UsersDirectory, fixture.UserId.ToString("D"), "projects", project.Id.ToString("D"), "worktrees", fixture.ConversationId.ToString("D"));
        return new(workspaces, store, service, hooks, new ExecutionRootResolver(workspaces, store), runtime, project.Id, worktree);
    }

    private static async Task<List<JsonElement>> RunCodingTurnAsync(Fixture fixture, CodingRig rig, ToolCallPolicyChain? policy,
        params object[] calls)
    {
        var requests = new List<JsonElement>();
        using var client = new HttpClient(new StubHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            requests.Add(body.RootElement.Clone());
            return requests.Count == 1
                ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                : Sse(HttpStatusCode.OK, TextStream("Done."));
        }));
        var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
        await ExecuteClaimedRunAsync(fixture.ConnectionString, null, rig.Workspaces, client, claim,
            providerContextService: CreateProviderContextService(contextMaximum: 65_536), execRuntime: rig.Runtime, toolPolicy: policy,
            executionRoots: rig.Roots, coding: rig.Hooks);
        await rig.Hooks.CommitTurnAsync(claim, TestContext.Current.CancellationToken);
        return requests;
    }

    private static async Task<Guid> QueueRunAsync(Fixture fixture, string content)
    {
        var run = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', @content);
            """, connection);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("content", content);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return run;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCodingCases
    {
        // The lead's role is in the prompt, its rule in the turn's status, and after a long stretch of its own calls a tool result
        // carries the reminder from then on, which is no part of the stored result (CodingLead).
        [PostgreSqlFact]
        public async Task ALeadThatWorksAloneIsRemindedOnceAndTheReminderStays()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var bodies = new List<string>();
                object List(int index) => FunctionCall(index, $"list-{bodies.Count}-{index}", FileTools.ListName, new { path = "." });
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return bodies.Count switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolCallsStream([.. Enumerable.Range(0, CodingLeadReminder.FirstAfter - 1).Select(List)])),
                        2 or 3 => Sse(HttpStatusCode.OK, ToolCallsStream([List(0)])),
                        _ => Sse(HttpStatusCode.OK, TextStream("Done."))
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, rig.Workspaces, client, claim,
                    providerContextService: CreateProviderContextService(contextMaximum: 65_536), execRuntime: rig.Runtime,
                    executionRoots: rig.Roots, coding: rig.Hooks, runtimeContextStatusService: new RuntimeContextStatusService(),
                    providerRuntimeSystemMessage: new RuntimeStatusCapability(true));
                Assert.Equal(4, bodies.Count);
                using (var first = JsonDocument.Parse(bodies[0]))
                {
                    var messages = first.RootElement.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").ToString()).ToArray();
                    Assert.Contains(CodingLead.Role(ledger: true).ReplaceLineEndings("\n"), messages[0], StringComparison.Ordinal);
                    Assert.Contains(messages, content => content.Contains(CodingLead.TurnRule(), StringComparison.Ordinal));
                }
                Assert.Equal([1, 1, 2, 2], bodies.Select(body => body.Split(CodingLead.ReminderKey).Length));
                Assert.Contains($"you had made {CodingLeadReminder.FirstAfter} tool calls with no subagent at work.", bodies[2], StringComparison.Ordinal);
                AssertEachStartsWithTheOneBefore(bodies);
                Assert.DoesNotContain(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId),
                    tool => tool.ProviderResultContent?.Contains(CodingLead.ReminderKey, StringComparison.Ordinal) == true);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ForkedCodingConversationsAreToldWhereTheyStartedOnTheirFirstTurnOnly()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "create", FileTools.CreateName, new { path = "notes.md", content = "# Notes\n" }));
                var source = Assert.Single(await rig.Store.ListCheckpointsAsync(fixture.UserId, fixture.ConversationId, 10, null, token),
                    checkpoint => checkpoint.Kind == CodingCheckpointKind.Turn);
                var project = (await rig.Store.GetProjectAsync(fixture.UserId, rig.ProjectId, token))!;
                var fork = (await rig.Service.CreateConversationAsync(fixture.UserId, project, fixture.AgentId, "Forked work", source.Id,
                    token)).Branch.ConversationId;
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(token);
                async Task QueueForkRunAsync(string content)
                {
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
                        INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                        VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', @content);
                        """, connection);
                    command.Parameters.AddWithValue("run", Guid.NewGuid());
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fork);
                    command.Parameters.AddWithValue("content", content);
                    await command.ExecuteNonQueryAsync(token);
                }
                string Input(List<JsonElement> requests) => requests[0].GetProperty("messages").EnumerateArray()
                    .Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

                await QueueForkRunAsync("Continue from the fork");
                var first = Input(await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" })));
                Assert.StartsWith("[Harness coding notice]\nThis conversation was forked from the conversation \"", first);
                Assert.Contains($"at its checkpoint {source.Sequence} (turn: {source.Label}, commit {source.CommitSha[..12]})", first);
                Assert.EndsWith("Continue from the fork", first);
                await using (var noted = new NpgsqlCommand("SELECT fork_noted_at IS NOT NULL FROM coding_conversations WHERE conversation_id=@c",
                                 connection))
                {
                    noted.Parameters.AddWithValue("c", fork);
                    Assert.Equal(true, await noted.ExecuteScalarAsync(token));
                }

                await QueueForkRunAsync("Next step");
                Assert.Equal("Next step", Input(await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" }))));
                // The source conversation itself never receives a fork note.
                await using var sourceNoted = new NpgsqlCommand(
                    "SELECT count(*) FROM coding_frames f JOIN runs r ON r.id=f.run_id WHERE r.conversation_id=@c AND f.content LIKE '%forked from%'",
                    connection);
                sourceNoted.Parameters.AddWithValue("c", fixture.ConversationId);
                Assert.Equal(0L, await sourceNoted.ExecuteScalarAsync(token));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TheUsersOwnMilestoneIsNotedAtTheNextTurnsInputOnce()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "create", FileTools.CreateName, new { path = "notes.md", content = "# Notes\n" }));
                // The user edits a file themselves and saves a milestone in the Checkpoints pane, between turns.
                await File.WriteAllTextAsync(Path.Combine(rig.Worktree, "notes.md"), "# Notes\n\nBy the user.\n", token);
                var saved = (await rig.Service.SaveUserMilestoneAsync(fixture.UserId, fixture.ConversationId, "Before the refactor", token))!;
                string Input(List<JsonElement> requests) => requests[0].GetProperty("messages").EnumerateArray()
                    .Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

                await QueueRunAsync(fixture, "Continue");
                var first = Input(await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" })));
                Assert.StartsWith($"[Harness coding notice]\nThe user saved a milestone outside a turn (checkpoint {saved.Sequence}, " +
                    $"\"Before the refactor\", commit {saved.CommitSha[..12]}, ", first);
                Assert.Contains("the 1 file(s) that were uncommitted are committed on this branch. No file content changed.\n[/Harness coding notice]", first);
                Assert.EndsWith("Continue", first);

                await QueueRunAsync(fixture, "Next step");
                Assert.DoesNotContain("saved a milestone", Input(await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "status", GitTools.InspectName, new { action = "status" }))));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CodingRunsAdvertiseGitToolsCheckpointMutatingGroupsCommitTheTurnAndRefuseWritesInPlanMode()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var requests = await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "create", FileTools.CreateName, new { path = "notes.md", content = "# Notes\n" }),
                    FunctionCall(1, "status", GitTools.InspectName, new { action = "status" }));

                // The overlay: lazily created worktree, git tools and the coding block reach the provider.
                Assert.Equal("# Notes\n", await File.ReadAllTextAsync(Path.Combine(rig.Worktree, "notes.md"), token));
                var advertised = requests[0].GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
                Assert.Equal(HarnessToolCatalog.ForConversation(false, false, coding: true).Select(tool => tool.Name), advertised);
                var system = requests[0].GetProperty("messages")[0].GetProperty("content").GetString()!;
                Assert.Contains(CodingOverlay.BlockOpen, system);
                // Not the branch's name: a conversation branched from this one begins with the same bytes.
                Assert.DoesNotContain("harness/conversation-", system);
                var status = JsonDocument.Parse(ToolMessageContent(requests[1], "status")).RootElement;
                Assert.Equal(CodingSchema.BranchName("Conversation", fixture.ConversationId), status.GetProperty("branch").GetString());
                Assert.Contains(status.GetProperty("changed").EnumerateArray(), entry => entry.GetProperty("path").GetString() == "notes.md");

                var checkpoints = await rig.Store.ListCheckpointsAsync(fixture.UserId, fixture.ConversationId, 10, null, token);
                var snapshot = Assert.Single(checkpoints, checkpoint => checkpoint.Kind == CodingCheckpointKind.Snapshot);
                Assert.Equal(fixture.RunId, snapshot.RunId);
                Assert.Equal(2, snapshot.RunSequence); // The group's last tool result.
                var turn = Assert.Single(checkpoints, checkpoint => checkpoint.Kind == CodingCheckpointKind.Turn);
                Assert.Equal(snapshot.TreeSha, turn.TreeSha);
                var branch = (await rig.Store.GetBranchAsync(fixture.UserId, fixture.ConversationId, token))!;
                var subject = await rig.Service.Engine.RunAsync(branch.BuildRoot, ["log", "-1", "--format=%s"], token: token);
                Assert.Equal("Worker: Second user", System.Text.Encoding.UTF8.GetString(subject.Stdout).Trim());

                // Plan mode: one notice frame at the input, writes refused except in the plan directory.
                await rig.Store.SetModeAsync(fixture.UserId, fixture.ConversationId, CodingMode.Plan, null, token);
                var planRun = await QueueRunAsync(fixture, "Plan the parser");
                var planPath = CodingOverlay.PlanPath(fixture.ConversationId);
                var planRequests = await RunCodingTurnAsync(fixture, rig, new ToolCallPolicyChain([new PlanModeToolPolicy()]),
                    FunctionCall(0, "edit", FileTools.CreateName, new { path = "src/parser.c", content = "int x;\n" }),
                    FunctionCall(1, "plan", FileTools.CreateName, new { path = planPath, content = "1. Parse\n" }),
                    FunctionCall(2, "save", GitTools.CheckpointName, new { action = "save", message = "Milestone" }));
                var input = planRequests[0].GetProperty("messages").EnumerateArray()
                    .Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
                Assert.StartsWith("[Harness coding notice: Plan mode]", input);
                Assert.EndsWith("Plan the parser", input);
                Assert.Contains("Plan mode", ToolMessageContent(planRequests[1], "edit"));
                Assert.Contains("\"policy\":\"plan_mode\"", ToolMessageContent(planRequests[1], "save"));
                Assert.False(File.Exists(Path.Combine(rig.Worktree, "src", "parser.c")));
                Assert.Equal("1. Parse\n", await File.ReadAllTextAsync(Path.Combine(rig.Worktree, planPath), token));
                // The notice is recorded once and replayed unchanged; it does not alter the system prompt.
                Assert.Equal(system, planRequests[0].GetProperty("messages")[0].GetProperty("content").GetString());
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(token);
                await using var frames = new NpgsqlCommand("SELECT count(*) FROM coding_frames WHERE run_id = @run AND mode = 'plan'", connection);
                frames.Parameters.AddWithValue("run", planRun);
                Assert.Equal(1L, await frames.ExecuteScalarAsync(token));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The browser runs in the agent workspace while a coding run's file tools, media_view and exec use the
        // worktree (production 2026-11-08: screenshots the model could not find). Each file a succeeded action
        // saved is copied to .playwright-cli/ in the worktree, which info/exclude keeps out of the project.
        [PostgreSqlFact]
        public async Task BrowserFilesOfACodingRunAreCopiedIntoTheWorktreeWhereItsFileToolsLook()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                var agentWorkspace = rig.Workspaces.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                const string defaultArtifact = ".playwright-cli/page-2026-11-08T02-12-48-901Z.png";
                // The pinned CLI saves into the agent workspace and reports the file as a markdown link, "./name"
                // for a top-level path (the shapes of the production receipts).
                rig.Runtime.Playwright = arguments =>
                {
                    var relative = arguments.Path ?? defaultArtifact;
                    var file = Path.Combine(agentWorkspace, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllBytes(file, arguments.Path is null ? [1, 2, 3] : [4, 5]);
                    var link = relative.Contains('/') ? relative : "./" + relative;
                    return new PlaywrightPageResult("succeeded", arguments.Action, "default",
                        JsonSerializer.SerializeToElement($"- [Screenshot of viewport]({link})"), null);
                };
                var requests = await RunCodingTurnAsync(fixture, rig, null,
                    FunctionCall(0, "default", PlaywrightPageTool.Name, new { action = "screenshot" }),
                    FunctionCall(1, "named", PlaywrightPageTool.Name, new { action = "screenshot", path = "shots/full.png" }),
                    FunctionCall(2, "top", PlaywrightPageTool.Name, new { action = "screenshot", path = "meridian9-shot.png" }),
                    FunctionCall(3, "list", FileTools.ListName, new { path = ".playwright-cli/shots" }));

                Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(rig.Worktree, defaultArtifact), token));
                Assert.Equal([4, 5], await File.ReadAllBytesAsync(Path.Combine(rig.Worktree, ".playwright-cli", "shots", "full.png"), token));
                Assert.Equal([4, 5], await File.ReadAllBytesAsync(Path.Combine(rig.Worktree, ".playwright-cli", "meridian9-shot.png"), token));
                foreach (var (call, path) in new[] { ("default", defaultArtifact), ("named", ".playwright-cli/shots/full.png"),
                             ("top", ".playwright-cli/meridian9-shot.png") })
                {
                    var result = JsonDocument.Parse(ToolMessageContent(requests[1], call)).RootElement;
                    Assert.Equal("succeeded", result.GetProperty("status").GetString());
                    Assert.Equal(path, result.GetProperty("worktree_path").GetString());
                    Assert.False(result.TryGetProperty("mirror_error", out _));
                }
                Assert.Contains("full.png", ToolMessageContent(requests[1], "list"));
                // Not project content: the worktree's git status (info/exclude applied) shows none of it.
                var branch = (await rig.Store.GetBranchAsync(fixture.UserId, fixture.ConversationId, token))!;
                var status = await rig.Service.Engine.RunAsync(branch.BuildRoot, ["status", "--porcelain", "--untracked-files=all"], token: token);
                Assert.DoesNotContain(".playwright", System.Text.Encoding.UTF8.GetString(status.Stdout));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A turn in a merged conversation whose worktree reconciliation removed is refused as such
        // before its root is prepared (nothing reaches the provider), not as a worktree to repair.
        [PostgreSqlFact]
        public async Task ATurnAfterTheWorktreeWasRemovedIsRefusedAsRemovedNotAsAWorktreeToRepair()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                using var rig = await CodingRigAsync(fixture);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var removed = new NpgsqlCommand(
                        "UPDATE project_branches SET status = 'merged', worktree_state = 'removed' WHERE conversation_id = @conversation;",
                        connection);
                    removed.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await removed.ExecuteNonQueryAsync(token);
                }
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    return Task.FromResult(Sse(HttpStatusCode.OK, TextStream("Done.")));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var refusal = await Assert.ThrowsAsync<CodingWorktreeUnavailableException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, rig.Workspaces, client, claim,
                    providerContextService: CreateProviderContextService(contextMaximum: 65_536), execRuntime: rig.Runtime,
                    executionRoots: rig.Roots, coding: rig.Hooks));

                // The hosted worker records exactly this text as the failed run's error.
                Assert.Equal(0, requests);
                Assert.Equal(CodingWorktreeUnavailableException.RemovedCode, refusal.Code);
                var error = RunWorker.FailureText(refusal);
                Assert.Contains("merged or abandoned", error, StringComparison.Ordinal);
                Assert.DoesNotContain("repair", error, StringComparison.OrdinalIgnoreCase);
                Assert.False(Directory.Exists(rig.Worktree));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
