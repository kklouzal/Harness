using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// Release 4 of subagent teams (docs/design/subagents.md#isolated-worktree-members):
// isolated worktree members against the test database and real git through the managed sandbox path.
public sealed partial class SubagentStoreTests
{
    private sealed class WorktreeRig(Fixture f, WorkspaceSettings workspaces, CodingService service, CodingRunHooks hooks,
        CodingMaintenance maintenance, Guid project)
    {
        internal CodingService Service => service;
        internal CodingRunHooks Hooks => hooks;
        internal Guid Project => project;
        private Guid Owner => f.Parent.OwnerUserId;
        internal ExecRootDescriptor ProjectRoot => ExecRootDescriptor.Project(Owner, f.Parent.AgentId, project);
        internal WorkspaceSettings Workspaces => workspaces;
        internal required ManagedGitRuntime Runtime { get; init; }

        internal async Task<CodingBranch> Branch(Guid conversation) => (await service.Store.GetBranchAsync(Owner, conversation, f.Token))!;

        internal async Task<CodingWorktree> Worktree(Guid conversation) => service.Worktree(await Branch(conversation));

        internal async Task<string> File(Guid conversation, string path) =>
            await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine((await Worktree(conversation)).ServerPath, path), f.Token);

        internal async Task Write(Guid conversation, params (string Path, string Content)[] files)
        {
            var root = (await Worktree(conversation)).ServerPath;
            foreach (var (path, content) in files) await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root, path), content, f.Token);
        }

        internal async Task<string?> Resolve(string reference) => await service.Engine.ResolveAsync(ProjectRoot, reference, f.Token);

        // An isolated member, created as subagent create with isolation worktree does it, and its first activation admitted
        // with its worktree (RunWorker creates it before the run).
        internal async Task<(Child Child, JsonElement Receipt)> CreateIsolated(string title = "Parser fix")
        {
            var fork = await service.ForkForSubagentAsync(await Worktree(f.Parent.ConversationId), Owner, f.Parent.Id, null, f.Token);
            using var receipt = JsonDocument.Parse(await f.Store.CreateAsync(f.Parent, await f.Tool(f.Parent),
                new(SubagentTools.Create, title, "Fix it on your branch.", Isolation: SubagentWorktrees.Worktree), null, f.Token, fork));
            var handle = receipt.RootElement.GetProperty("handle").GetString()!;
            var conversation = (Guid)(await f.Scalar("SELECT conversation_id FROM team_members WHERE handle=@h AND team_conversation_id=@conversation",
                ("h", handle)))!;
            var run = (await f.Activate(conversation))!;
            await service.EnsureWorktreeAsync(await Branch(conversation), f.Token);
            return (run with { Handle = handle }, receipt.RootElement.Clone());
        }

        // One activation that edits files: they are written, the activation's turn is committed (CodingRunHooks), and it ends.
        internal async Task Work(Child activation, string summary, params (string Path, string Content)[] files)
        {
            var claim = await f.Running(activation);
            await Write(activation.Conversation, files);
            await hooks.CommitTurnAsync(claim, f.Token);
            await f.Complete(activation, summary);
        }

        // The member's next activation (resumed by a message).
        internal async Task<Child> Resume(Child member, string message)
        {
            await f.NextParentRun();
            await f.Send(f.Parent, member.Handle, message);
            return (await f.Activate(member.Conversation))! with { Handle = member.Handle };
        }

        internal async Task<GitSyncOutcome> Merge(string handle) => await service.SquashAsync(await Worktree(f.Parent.ConversationId),
            f.Parent.ConversationId, handle, f.Parent.Id, null, "Lead", f.Token);

        internal async Task<GitSyncOutcome> Sync(Guid conversation, string action, string strategy = "rebase") => await service.SyncAsync(
            await Worktree(conversation), action, strategy, f.Parent.Id, null, "Lead", f.Token);

        // A change committed on the parent's branch, as its turn commit would be.
        internal async Task CommitParent(string message, params (string Path, string Content)[] files)
        {
            await Write(f.Parent.ConversationId, files);
            Assert.NotNull(await service.SaveMilestoneAsync(await Worktree(f.Parent.ConversationId), f.Parent.Id, null, message, "Lead", f.Token));
        }

        internal async Task<SubagentWorktrees.Unmerged?> Unmerged(Guid conversation) => SubagentWorktrees.Unmerged.Parse(
            await f.Scalar("SELECT unmerged::text FROM project_branches WHERE conversation_id=@c", ("c", conversation)) as string);

        internal async Task<string> Status(Guid conversation) =>
            (string)(await f.Scalar("SELECT status FROM project_branches WHERE conversation_id=@c", ("c", conversation)))!;

        // The member's last activity an hour (or the given minutes) ago, as if it had been idle since.
        internal async Task Age(Guid conversation, int minutes) => await f.Execute("""
            UPDATE team_members SET created_at=clock_timestamp()-make_interval(mins=>@m) WHERE conversation_id=@c;
            UPDATE subagent_tasks SET created_at=clock_timestamp()-make_interval(mins=>@m),reported_at=clock_timestamp()-make_interval(mins=>@m)
                WHERE child_conversation_id=@c;
            UPDATE runs SET completed_at=clock_timestamp()-make_interval(mins=>@m) WHERE conversation_id=@c;
            UPDATE project_branches SET reminded_at=NULL WHERE conversation_id=@c;
            """, ("c", conversation), ("m", minutes));

        internal async Task Reconcile() => await maintenance.ReconcileAsync(Owner, project, ProjectRoot, DateTime.UtcNow, f.Token);

        internal async Task<(bool Sent, TimeSpan? Next)> Remind() => await SubagentWorktrees.RemindDueAsync(f.ConnectionString, Owner, f.Token);

        internal async Task<string[]> Notices(bool? wake = null) => [.. (await Rows(
            "SELECT w.content FROM conversation_wakes w JOIN team_notices n ON n.id=w.source_id WHERE w.conversation_id=@conversation AND w.kind='team_notice'"
            + (wake is null ? "" : " AND n.wake=" + (wake.Value ? "TRUE" : "FALSE")) + " ORDER BY w.created_at"))];

        private async Task<List<string>> Rows(string sql)
        {
            await using var connection = await f.Open();
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", f.Parent.ConversationId);
            var rows = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(f.Token);
            while (await reader.ReadAsync(f.Token)) rows.Add(reader.GetString(0));
            return rows;
        }
    }

    // settings: instance-wide subagent settings to change, in a private schema (as WithSettings).
    private static async Task WithWorktrees(Func<Fixture, WorktreeRig, Task> test, string? settings = null)
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        await using var schema = settings is null ? null : new PrivatePostgresSchema();
        if (schema is not null) await schema.InitializeAsync();
        await WithStore(async f =>
        {
            if (settings is not null) await f.Execute($"UPDATE subagent_settings SET {settings}");
            var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-subworktree-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var workspaces = TestWorkspaces.Create(root);
                var runtime = new ManagedGitRuntime(workspaces);
                var owners = new TestOwnerRuntimes(runtime);
                var service = new CodingService(new CodingStore(f.ConnectionString), new GitEngine(new GitRunnerClient(owners), TimeProvider.System),
                    workspaces, new CodingConversationGates(), NullLogger<CodingService>.Instance, broadcaster: f.Broadcaster);
                var project = (await service.CreateProjectAsync(f.Parent.OwnerUserId, "Team project " + Guid.NewGuid().ToString("N")[..8], "main",
                    f.Parent.AgentId, null, null, null, null, f.Token)).Project;
                await f.Execute("""
                    INSERT INTO project_branches(conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                    VALUES (@conversation, @project, @owner, @agent, @branch, @base, 'pending');
                    INSERT INTO coding_conversations(conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
                    """, ("project", project.Id), ("branch", CodingSchema.BranchName("Lead work", f.Parent.ConversationId)), ("base", project.MainCommit!));
                await service.EnsureWorktreeAsync((await service.Store.GetBranchAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token))!, f.Token);
                var maintenance = new CodingMaintenance(service, workspaces, TimeProvider.System, owners, NullLogger<CodingMaintenance>.Instance);
                await test(f, new(f, workspaces, service, new CodingRunHooks(service, NullLogger<CodingRunHooks>.Instance), maintenance, project.Id)
                { Runtime = runtime });
            }
            finally
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
            }
        }, schema?.ConnectionString);
    }

    [PostgreSqlFact]
    public async Task AnIsolatedMemberForksTheParentsWorktreeOntoItsOwnBranchAndReportsItsUnmergedWork()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var parent = await rig.Branch(f.Parent.ConversationId);
            var parentTip = await rig.Resolve($"refs/heads/{parent.BranchName}");
            await rig.Write(f.Parent.ConversationId, ("draft.txt", "uncommitted parent work\n"));
            var (member, receipt) = await rig.CreateIsolated();
            var branch = await rig.Branch(member.Conversation);
            Assert.Equal($"harness/sub/{parent.BranchName["harness/".Length..]}/{member.Handle}", branch.BranchName);
            Assert.Equal(branch.BranchName, receipt.GetProperty("branch").GetString());
            Assert.Equal(parent.BranchName, branch.BaseBranch);
            Assert.Equal(f.Parent.ConversationId, branch.SourceConversationId);
            // The conversation snapshot's coding section names the same base as GET .../coding: the parent's branch for
            // the member, the default branch for the parent.
            await using (var connection = await f.Open())
            await using (var transaction = await connection.BeginTransactionAsync(f.Token))
            {
                Assert.Equal(parent.BranchName, (await CodingStateSnapshot.ReadAsync(connection, transaction, f.Parent.OwnerUserId, member.Conversation, f.Token))!.Base);
                Assert.Equal(parent.BaseBranch, (await CodingStateSnapshot.ReadAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token))!.Base);
                Assert.NotEqual(parent.BranchName, parent.BaseBranch);
            }
            Assert.Equal("worktree", await f.Scalar("SELECT isolation FROM team_members WHERE conversation_id=@c", ("c", member.Conversation)));
            // The snapshot carries the parent's uncommitted files; the parent's branch did not move.
            Assert.Equal("uncommitted parent work\n", await rig.File(member.Conversation, "draft.txt"));
            Assert.Equal(parentTip, await rig.Resolve($"refs/heads/{parent.BranchName}"));
            // The member works on its own branch only: the parent's worktree does not see it.
            await rig.Work(member, "Parser fixed.", ("parser.txt", "fixed\n"));
            Assert.False(File.Exists(Path.Combine((await rig.Worktree(f.Parent.ConversationId)).ServerPath, "parser.txt")));
            Assert.NotEqual(branch.BaseCommit, await rig.Resolve($"refs/heads/{branch.BranchName}"));
            Assert.Equal(new SubagentWorktrees.Unmerged(1, 1, 1, 0), await rig.Unmerged(member.Conversation));
            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r", ("r", member.Id)))!;
            Assert.Contains($"Branch: {branch.BranchName}, not merged: 1 commit, 1 file +1 -0. Review with git_inspect diff ref: {member.Handle}; " +
                $"merge with git_sync start source: {member.Handle}.", report, StringComparison.Ordinal);
            var status = (await f.Status(member.Handle)).EnumerateArray().Single();
            Assert.Equal(branch.BranchName, status.GetProperty("branch").GetString());
            Assert.Equal("1 commit, 1 file +1 -0", status.GetProperty("unmerged").GetString());
            // git_inspect diff ref: what a merge would bring (the member's work since its fork, not the parent's draft).
            var (diff, from, _) = await rig.Service.MemberDiffAsync(await rig.Worktree(f.Parent.ConversationId), f.Parent.ConversationId, member.Handle,
                null, false, 32_768, f.Token);
            Assert.Equal(branch.BaseCommit, from);
            Assert.Equal(1, diff.Stats.FilesChanged);
            Assert.Contains("parser.txt", diff.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("draft.txt", diff.Text, StringComparison.Ordinal);
        });
    }

    // Shared members at any depth work in the nearest worktree owner up their parent chain: the root for shared members of
    // shared members (depths 1-3), an isolated member for its own shared child. Their coding block (overlay) and coding
    // catalogue name the same owner ExecutionRootResolver resolves.
    [PostgreSqlFact]
    public async Task SharedMembersCodeInTheNearestWorktreeOwnersWorktreeAtAnyDepth()
    {
        await WithWorktrees(async (f, rig) =>
        {
            async Task<Child> CreateBelow(RunWorker.RunClaim claim, string title)
            {
                var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, claim,
                    await f.Tool(claim), title, "Check one file.", f.Token);
                return new(started.RunId, started.ConversationId, started.Handle);
            }
            async Task AssertOwner(Guid member, Guid owner, bool isolated)
            {
                var root = await new ExecutionRootResolver(rig.Workspaces, rig.Service.Store).ResolveAsync(f.Parent.OwnerUserId, f.Parent.AgentId,
                    member, f.Token);
                Assert.Equal(ExecutionRootKind.Worktree, root.Kind);
                Assert.Equal(owner, root.CodingConversationId);
                Assert.Equal((await rig.Worktree(owner)).ServerPath, root.ServerPath);
                await using var connection = new Npgsql.NpgsqlConnection(f.ConnectionString);
                await connection.OpenAsync(f.Token);
                var overlay = await CodingOverlay.LoadAsync(connection, null, member, null, f.Token);
                Assert.NotNull(overlay);
                Assert.Equal(root.CodingConversationId, overlay.CodingConversationId);
                Assert.Equal(member != owner, overlay.Child);
                Assert.Equal(isolated && member == owner, overlay.Member);
                var branch = await rig.Branch(owner);
                Assert.Equal(branch.BranchName, overlay.Branch);
                Assert.Equal(branch.BaseBranch, overlay.BaseBranch);
                // Coding, and a worktree of its own only for the owner itself.
                Assert.Equal((true, member == owner), await CodingStore.CodingCatalogAsync(f.ConnectionString, f.Parent.OwnerUserId, member,
                    f.Token));
            }

            // Root -> shared -> shared -> shared (depth 3).
            var lead = await f.Create("Lead part");
            await f.Running(lead);
            var leadClaim = Below(f.Parent, lead, delegates: true);
            var middle = await CreateBelow(leadClaim, "Middle part");
            await f.Running(middle);
            var middleClaim = Below(leadClaim, middle, delegates: true);
            var leaf = await CreateBelow(middleClaim, "Leaf part");
            foreach (var member in new[] { lead.Conversation, middle.Conversation, leaf.Conversation })
                await AssertOwner(member, f.Parent.ConversationId, false);

            // Root -> isolated -> shared: the isolated member is the nearest owner, not the root.
            var (isolated, _) = await rig.CreateIsolated("Isolated part");
            await f.Running(isolated);
            var shared = await CreateBelow(Below(f.Parent, isolated, delegates: true), "Shared part");
            await AssertOwner(isolated.Conversation, isolated.Conversation, true);
            await AssertOwner(shared.Conversation, isolated.Conversation, false);
        }, "max_depth=3");
    }

    // Root -> lead -> worker. A lead that waits for its worker has ended its activation, so only the worker's own work shows
    // that the worktree they share is in use: the root's (rewind, Plan, removal), or an isolated lead's (its merge).
    [PostgreSqlFact]
    public async Task WorkBelowAWaitingSubagentKeepsItsWorktreeBusy()
    {
        await WithWorktrees(async (f, rig) =>
        {
            async Task<Child> Worker(Child lead, string title)
            {
                await f.Running(lead);
                var claim = Below(f.Parent, lead, delegates: true);
                var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, claim,
                    await f.Tool(claim), title, "Do the lead's part.", f.Token);
                var worker = new Child(started.RunId, started.ConversationId, started.Handle);
                await f.Running(worker);
                await End(lead);
                return worker;
            }
            async Task End(Child child)
            {
                await f.Finish(child, "succeeded", "Done.");
                await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            }
            async Task<bool> Busy() => (bool)(await f.Scalar($"SELECT {CodingStore.ActiveWorkSql("@conversation")}"))!;
            Task Plan() => rig.Service.Store.SetModeAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, CodingMode.Plan, null, f.Token);

            var (isolated, _) = await rig.CreateIsolated("Isolated lead");
            var below = await Worker(isolated, "Isolated worker");
            await rig.Write(isolated.Conversation, ("half.txt", "half\n"));
            await Assert.ThrowsAsync<CodingConflictException>(() => rig.Merge(isolated.Handle));
            await End(below);
            Assert.Equal("completed", (await rig.Merge(isolated.Handle)).Status);

            var worker = await Worker(await f.Create("Shared lead"), "Shared worker");
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            Assert.True(await Busy());
            await Assert.ThrowsAsync<CodingConflictException>(Plan);
            await End(worker);
            Assert.False(await Busy());
            // A background command it left running counts in the worktree it shares, not in an isolated member's own.
            await Job(below);
            Assert.False(await Busy());
            var job = await Job(worker);
            Assert.True(await Busy());
            await Assert.ThrowsAsync<CodingConflictException>(Plan);
            await f.Execute("UPDATE exec_jobs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@job", ("job", job));
            await Plan();

            async Task<Guid> Job(Child child)
            {
                var id = await f.Tool(f.Parent with { Id = child.Id, ConversationId = child.Conversation }, "exec");
                await f.Execute("""
                    INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,
                        timeout_policy,timeout_seconds,steer_on_complete,status)
                    VALUES(@job,@owner,@agent,@member,@activation,@job,'make watch','override',60,true,'queued');
                    """, ("job", id), ("member", child.Conversation), ("activation", child.Id));
                return id;
            }
        }, "max_depth=3");
    }

    // A rewound conversation (or one a rewind is moving) holds its subagents' starts like its own wakes: one started now
    // would write into the rewound worktree, for a turn that may be among the rewound ones.
    [PostgreSqlFact]
    public async Task AMemberDoesNotStartWhileItsRootIsRewound()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var member = await f.Create("Shared part");
            await f.Running(member);
            await f.Complete(member, "Done.");
            await f.NextParentRun();
            await f.Send(f.Parent, member.Handle, "One more thing.");
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            await f.Execute("""
                INSERT INTO coding_rewinds(id,conversation_id,checkpoint_id,scope,origin,target_run_id,safety_ref,safety_commit,previous_tip,restored_paths,state)
                SELECT gen_random_uuid(),@conversation,id,'files_and_conversation','user',@run,'refs/harness/safety/a/b',commit_sha,commit_sha,1,'pending'
                FROM coding_checkpoints WHERE conversation_id=@conversation LIMIT 1;
                """);
            Assert.Null(await f.Activate(member.Conversation));
            await f.Execute("UPDATE coding_rewinds SET state='redone',settled_at=clock_timestamp() WHERE conversation_id=@conversation");
            await f.Execute("UPDATE coding_conversations SET git_operation_id=gen_random_uuid() WHERE conversation_id=@conversation");
            Assert.Null(await f.Activate(member.Conversation));
            await f.Execute("UPDATE coding_conversations SET git_operation_id=NULL WHERE conversation_id=@conversation");
            Assert.NotNull(await f.Activate(member.Conversation));
        });
    }

    // A merge stopped before its commit (the run's Stop, a failure) leaves the parent as it was, and the member's work unmerged.
    // One a crash interrupted before it was applied has nothing to continue.
    [PostgreSqlFact]
    public async Task AnInterruptedMergeIsUndoneAndNeverMarksTheWorkMerged()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "First part.", ("a.txt", "one\n"));
            var parent = await rig.Worktree(f.Parent.ConversationId);
            // Stopped as the change is applied, and once it is in the files.
            foreach (var command in new[] { "cherry-pick", "write-tree" })
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
                var applied = false;
                rig.Runtime.Intercept = arguments =>
                {
                    applied |= arguments[0] == "cherry-pick";
                    if (applied && arguments[0] == command) stop.Cancel();
                    return null;
                };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Service.SquashAsync(parent, f.Parent.ConversationId, member.Handle,
                    f.Parent.Id, null, "Lead", stop.Token));
                rig.Runtime.Intercept = null;
                Assert.False(File.Exists(Path.Combine(parent.ServerPath, "a.txt")));
                Assert.Null((await rig.Branch(f.Parent.ConversationId)).SyncOperation);
                Assert.NotNull(await rig.Unmerged(member.Conversation));
            }

            await f.Execute("""
                UPDATE coding_conversations SET sync_operation='squash',sync_started_at=clock_timestamp(),sync_source_conversation_id=@member
                WHERE conversation_id=@conversation
                """, ("member", member.Conversation));
            await Assert.ThrowsAsync<CodingConflictException>(() => rig.Sync(f.Parent.ConversationId, "continue"));
            Assert.NotNull(await rig.Unmerged(member.Conversation));
            Assert.Equal("aborted", (await rig.Sync(f.Parent.ConversationId, "abort")).Status);
            Assert.Equal("completed", (await rig.Merge(member.Handle)).Status);
            Assert.Equal("one\n", await rig.File(f.Parent.ConversationId, "a.txt"));
            Assert.Null(await rig.Unmerged(member.Conversation));
        });
    }

    [PostgreSqlFact]
    public async Task ASquashMergeBringsOnlyNewChangesAndAResumedMemberContinuesInItsWorktree()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "First part.", ("a.txt", "one\n"));
            var merged = await rig.Merge(member.Handle);
            Assert.Equal("completed", merged.Status);
            Assert.Equal("one\n", await rig.File(f.Parent.ConversationId, "a.txt"));
            Assert.Null(await rig.Unmerged(member.Conversation));
            Assert.Equal("sync", await f.Scalar("SELECT kind FROM coding_checkpoints WHERE conversation_id=@conversation ORDER BY sequence DESC LIMIT 1"));
            Assert.Equal("up_to_date", (await rig.Merge(member.Handle)).Status);
            // The parent goes on changing what it merged; the resumed member adds something else in the same worktree.
            await rig.CommitParent("Polish a", ("a.txt", "ONE\n"));
            var resumed = await rig.Resume(member, "Now add b.");
            Assert.Equal("one\n", await rig.File(member.Conversation, "a.txt")); // Same worktree, its own state.
            await rig.Work(resumed, "Second part.", ("b.txt", "two\n"));
            Assert.Equal(new SubagentWorktrees.Unmerged(1, 1, 1, 0), await rig.Unmerged(member.Conversation));
            // Only b comes: a three-way merge from the fork would conflict on a.txt (one against ONE).
            var second = await rig.Merge(member.Handle);
            Assert.Equal("completed", second.Status);
            Assert.Equal("ONE\n", await rig.File(f.Parent.ConversationId, "a.txt"));
            Assert.Equal("two\n", await rig.File(f.Parent.ConversationId, "b.txt"));
            Assert.Null(await rig.Unmerged(member.Conversation));
        });
    }

    [PostgreSqlFact]
    public async Task MergeConflictsGoThroughContinueOrAbortAndOnlyAnIdleMemberMergesIntoACleanParent()
    {
        await WithWorktrees(async (f, rig) =>
        {
            await rig.CommitParent("Base c", ("c.txt", "base\n"));
            var (member, _) = await rig.CreateIsolated();
            // A running member cannot be merged.
            await f.Running(member);
            await Assert.ThrowsAsync<CodingConflictException>(() => rig.Merge(member.Handle));
            await f.Execute("UPDATE runs SET status='queued',started_at=NULL WHERE id=@r", ("r", member.Id));
            await rig.Work(member, "Changed c.", ("c.txt", "member\n"));
            await rig.CommitParent("Parent c", ("c.txt", "parent\n"));
            // Uncommitted parent changes refuse the merge.
            await rig.Write(f.Parent.ConversationId, ("scratch.txt", "dirty\n"));
            await Assert.ThrowsAsync<CodingConflictException>(() => rig.Merge(member.Handle));
            File.Delete(Path.Combine((await rig.Worktree(f.Parent.ConversationId)).ServerPath, "scratch.txt"));
            var conflicted = await rig.Merge(member.Handle);
            Assert.Equal("conflicts", conflicted.Status);
            Assert.Equal(["c.txt"], conflicted.Conflicts);
            Assert.Equal("squash", (await rig.Branch(f.Parent.ConversationId)).SyncOperation);
            // Retirement waits while the parent merges from it.
            await rig.Age(member.Conversation, 120);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(false, await f.Scalar("SELECT retired_at IS NOT NULL FROM team_members WHERE conversation_id=@c", ("c", member.Conversation)));
            Assert.Equal("aborted", (await rig.Sync(f.Parent.ConversationId, "abort")).Status);
            Assert.Equal("parent\n", await rig.File(f.Parent.ConversationId, "c.txt"));
            Assert.Null((await rig.Branch(f.Parent.ConversationId)).SyncOperation);
            await rig.Age(member.Conversation, 0);
            Assert.Equal("conflicts", (await rig.Merge(member.Handle)).Status);
            Assert.Equal("conflicts", (await rig.Sync(f.Parent.ConversationId, "continue")).Status); // Markers remain.
            await rig.Write(f.Parent.ConversationId, ("c.txt", "parent and member\n"));
            Assert.Equal("completed", (await rig.Sync(f.Parent.ConversationId, "continue")).Status);
            Assert.Null((await rig.Branch(f.Parent.ConversationId)).SyncOperation);
            Assert.Null(await rig.Unmerged(member.Conversation));
            Assert.Equal("parent and member\n", await rig.File(f.Parent.ConversationId, "c.txt"));
        });
    }

    [PostgreSqlFact]
    public async Task AMemberSyncsItsParentsCurrentBranchIntoItsOwn()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("m.txt", "member\n"));
            await rig.CommitParent("Parent work", ("p.txt", "parent\n"));
            var synced = await rig.Sync(member.Conversation, "start");
            Assert.Equal("completed", synced.Status);
            Assert.Equal("parent\n", await rig.File(member.Conversation, "p.txt"));
            Assert.Equal("member\n", await rig.File(member.Conversation, "m.txt"));
            Assert.Contains((await rig.Branch(f.Parent.ConversationId)).BranchName, synced.Message, StringComparison.Ordinal);
            // The parent's work it brought in is not the member's unmerged work.
            await rig.Service.RefreshMemberAsync(await rig.Branch(member.Conversation), f.Token);
            Assert.Equal(1, (await rig.Unmerged(member.Conversation))!.Files);
        });
    }

    [PostgreSqlFact]
    public async Task RetiringUnmergedWorkNeedsDiscardAndADiscardedOrMergedBranchIsDeleted()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (kept, _) = await rig.CreateIsolated("Kept work");
            await rig.Work(kept, "Done.", ("k.txt", "k\n"));
            var (merged, _) = await rig.CreateIsolated("Merged work");
            await rig.Work(merged, "Done.", ("g.txt", "g\n"));
            Assert.Equal("completed", (await rig.Merge(merged.Handle)).Status);
            async Task<JsonElement> Retire(bool discard, params string[] handles)
            {
                using var result = JsonDocument.Parse(await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), handles, f.Token, discard));
                return result.RootElement.Clone();
            }
            var refused = await Retire(false, kept.Handle, merged.Handle);
            Assert.StartsWith($"not retired: {kept.Handle}'s unmerged work (1 commit, 1 file +1 -0)", refused.GetProperty(kept.Handle).GetString(), StringComparison.Ordinal);
            Assert.Equal("retired", refused.GetProperty(merged.Handle).GetString());
            Assert.Equal(false, await f.Scalar("SELECT retired_at IS NOT NULL FROM team_members WHERE conversation_id=@c", ("c", kept.Conversation)));
            Assert.Equal("retired", (await Retire(true, kept.Handle)).GetProperty(kept.Handle).GetString());
            Assert.Equal("abandoned", await rig.Status(kept.Conversation));
            Assert.Equal("abandoned", await rig.Status(merged.Conversation));
            var keptBranch = await rig.Branch(kept.Conversation);
            var tip = await rig.Resolve($"refs/heads/{keptBranch.BranchName}");
            await rig.Reconcile();
            foreach (var conversation in new[] { kept.Conversation, merged.Conversation })
            {
                var branch = await rig.Branch(conversation);
                Assert.Equal("removed", branch.WorktreeState);
                Assert.Null(await rig.Resolve($"refs/heads/{branch.BranchName}"));
            }
            // The deleted branch is archived as any abandoned branch (retention removes it after 30 days).
            Assert.Equal(tip, await rig.Resolve(GitEngine.ArchiveRef(kept.Conversation)));
            Assert.Empty(await rig.Notices());
        });
    }

    [PostgreSqlFact]
    public async Task AtExpiryUnmergedWorkIsParkedForTheUserAndTheParentIsToldOnce()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Done.", ("x.txt", "x\n"));
            // Left uncommitted after its turn commit (a failed one, or a later write): parking commits it to the branch.
            await rig.Write(member.Conversation, ("late.txt", "late\n"));
            // Uncommitted work is unmerged work too.
            await rig.Service.RefreshMemberAsync(await rig.Branch(member.Conversation), f.Token);
            Assert.Equal(2, (await rig.Unmerged(member.Conversation))!.Files);
            var (done, _) = await rig.CreateIsolated("Merged part");
            await rig.Work(done, "Done.", ("y.txt", "y\n"));
            Assert.Equal("completed", (await rig.Merge(done.Handle)).Status);
            await rig.Age(member.Conversation, 61);
            await rig.Age(done.Conversation, 61);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(true, await f.Scalar("SELECT retired_at IS NOT NULL FROM team_members WHERE conversation_id=@c", ("c", member.Conversation)));
            Assert.Equal("parked", await rig.Status(member.Conversation));
            Assert.Equal("abandoned", await rig.Status(done.Conversation));
            // Told once, at its next delivery: a passive notice that does not wake the parent.
            var notice = Assert.Single(await rig.Notices());
            Assert.StartsWith($"[Harness worktree notice] {member.Handle} retired with unmerged work.", notice, StringComparison.Ordinal);
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes wake WHERE wake.kind='team_notice' AND wake.conversation_id=@conversation AND "
                + ConversationWakeStore.AutonomousWakeSql));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Single(await rig.Notices());
            var branch = await rig.Branch(member.Conversation);
            await rig.Reconcile();
            Assert.Equal("removed", (await rig.Branch(member.Conversation)).WorktreeState);
            Assert.False(Directory.Exists((await rig.Worktree(member.Conversation)).ServerPath));
            var tip = (await rig.Resolve($"refs/heads/{branch.BranchName}"))!;
            Assert.NotNull(await rig.Resolve($"{tip}:late.txt"));
            Assert.Null(await rig.Resolve($"refs/heads/{(await rig.Branch(done.Conversation)).BranchName}"));
            // The Coding inspector lists it; the user merges it into the conversation, which retires the branch.
            await using (var connection = await f.Open())
            {
                var parked = Assert.Single(await rig.Service.ParkedBranchesAsync(connection, null, f.Parent.ConversationId, f.Token));
                Assert.Equal(member.Handle, parked.Handle);
                Assert.Equal(member.Conversation, parked.ConversationId);
            }
            var (diff, _, _) = await rig.Service.ParkedDiffAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, member.Conversation, 32_768, f.Token);
            Assert.Equal(2, diff.Stats.FilesChanged);
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            // In Plan mode the user's merge is refused like their sync and milestone: nothing changes.
            await f.Execute("UPDATE coding_conversations SET mode='plan' WHERE conversation_id=@conversation");
            var planned = await Assert.ThrowsAsync<CodingConflictException>(() =>
                rig.Service.MergeParkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, member.Conversation, f.Token));
            Assert.Equal("Plan mode changes no files or history, so it cannot merge a parked branch. Switch to Build first.", planned.Message);
            Assert.Equal("parked", await rig.Status(member.Conversation));
            await f.Execute("UPDATE coding_conversations SET mode='build' WHERE conversation_id=@conversation");
            // Once claimed it runs to its end, whatever becomes of the request.
            using var request = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
            rig.Runtime.Intercept = arguments =>
            {
                if (arguments[0] == "cherry-pick") request.Cancel();
                return null;
            };
            var merged = await rig.Service.MergeParkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, member.Conversation, request.Token);
            rig.Runtime.Intercept = null;
            Assert.Equal("merged", merged.Status);
            // A checkpoint without a run, as for the user's own sync: editing the next message restores files to it, not to before it.
            Assert.Equal(merged.Commit, await f.Scalar("""
                SELECT commit_sha FROM (SELECT kind,run_id,commit_sha FROM coding_checkpoints WHERE conversation_id=@conversation
                    ORDER BY sequence DESC LIMIT 1) latest WHERE kind='sync' AND run_id IS NULL
                """));
            Assert.Equal("late\n", await rig.File(f.Parent.ConversationId, "late.txt"));
            Assert.Equal(merged.Commit, await rig.Resolve($"refs/heads/{(await rig.Branch(f.Parent.ConversationId)).BranchName}"));
            Assert.Equal("abandoned", await rig.Status(member.Conversation));
            await rig.Reconcile();
            Assert.Null(await rig.Resolve($"refs/heads/{branch.BranchName}"));
        });
    }

    [PostgreSqlFact]
    public async Task ADeletedParkedBranchIsRemovedAndOneAbandonedWithUnmergedWorkIsParkedInstead()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Done.", ("x.txt", "x\n"));
            // A stale record (merged, it said) never deletes work: maintenance checks git and parks the branch instead.
            await f.Execute("UPDATE project_branches SET unmerged=NULL WHERE conversation_id=@c", ("c", member.Conversation));
            await rig.Age(member.Conversation, 61);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("abandoned", await rig.Status(member.Conversation));
            await rig.Reconcile();
            Assert.Equal("parked", await rig.Status(member.Conversation));
            var branch = await rig.Branch(member.Conversation);
            Assert.NotNull(await rig.Resolve($"refs/heads/{branch.BranchName}"));
            Assert.Single(await rig.Notices(wake: false));
            await rig.Service.DeleteParkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, member.Conversation, f.Token);
            Assert.Equal("abandoned", await rig.Status(member.Conversation));
            await rig.Reconcile();
            Assert.Null(await rig.Resolve($"refs/heads/{branch.BranchName}"));
            Assert.NotNull(await rig.Resolve(GitEngine.ArchiveRef(member.Conversation)));
        });
    }

    // The parent's branch is gone (merged into the default branch and deleted) while its member still holds work: the
    // member's branch is parked, not deleted, and branch maintenance does not fail on the missing source.
    [PostgreSqlFact]
    public async Task WorkWhoseSourceBranchIsGoneIsParkedAndMaintenanceGoesOn()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Done.", ("x.txt", "x\n"));
            await f.Execute("UPDATE project_branches SET unmerged=NULL WHERE conversation_id=@c", ("c", member.Conversation));
            var source = (await rig.Branch(f.Parent.ConversationId)).BranchName;
            Assert.Equal("succeeded", (await rig.Service.Engine.RunAsync(rig.ProjectRoot, ["update-ref", "-d", $"refs/heads/{source}"],
                token: f.Token)).Status);
            await rig.Age(member.Conversation, 61);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("abandoned", await rig.Status(member.Conversation));
            await rig.Reconcile();
            Assert.Equal("parked", await rig.Status(member.Conversation));
            Assert.Equal(1, (await rig.Unmerged(member.Conversation))?.Files);
            Assert.NotNull(await rig.Resolve($"refs/heads/{(await rig.Branch(member.Conversation)).BranchName}"));
        });
    }

    [PostgreSqlFact]
    public async Task RemindersComeAtTheMarksOnlyForUnmergedIsolatedMembersAndNearbyMarksShareOne()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (first, _) = await rig.CreateIsolated("First part");
            await rig.Work(first, "Done.", ("1.txt", "1\n"));
            var (second, _) = await rig.CreateIsolated("Second part");
            await rig.Work(second, "Done.", ("2.txt", "2\n"));
            var (merged, _) = await rig.CreateIsolated("Merged part");
            await rig.Work(merged, "Done.", ("3.txt", "3\n"));
            Assert.Equal("completed", (await rig.Merge(merged.Handle)).Status);
            var shared = await f.Create("Shared part");
            await f.Complete(shared, "Done in the shared worktree.");
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            // The parent took its reports.
            await f.Execute("UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='observed',delivered_run_id=@run WHERE conversation_id=@conversation");
            await rig.Age(first.Conversation, 31);
            await rig.Age(second.Conversation, 27); // Its 30-minute mark is 3 minutes away: it shares the reminder.
            await rig.Age(merged.Conversation, 31);
            await rig.Age(shared.Conversation, 31);
            // In Plan mode the parent could not merge (git_sync is refused): no reminder wakes it, and the sweep looks again
            // after a while. Back in Build mode the mark that passed is sent.
            await f.Execute("UPDATE coding_conversations SET mode='plan' WHERE conversation_id=@conversation");
            var (heldSent, heldNext) = await rig.Remind();
            Assert.False(heldSent);
            Assert.Empty(await rig.Notices(wake: true));
            Assert.InRange(heldNext!.Value, TimeSpan.FromSeconds(1), SubagentStore.DeferredRetirementInterval + TimeSpan.FromSeconds(5));
            await f.Execute("UPDATE coding_conversations SET mode='build' WHERE conversation_id=@conversation");
            var (sent, next) = await rig.Remind();
            Assert.True(sent);
            var reminder = Assert.Single(await rig.Notices(wake: true));
            Assert.StartsWith("[Harness worktree reminder]", reminder, StringComparison.Ordinal);
            Assert.Contains($"- {first.Handle} (", reminder, StringComparison.Ordinal);
            Assert.Contains($"- {second.Handle} (", reminder, StringComparison.Ordinal);
            Assert.DoesNotContain(merged.Handle, reminder, StringComparison.Ordinal);
            Assert.DoesNotContain(shared.Handle, reminder, StringComparison.Ordinal);
            Assert.Contains("retires in 29 min", reminder, StringComparison.Ordinal);
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId)); // It wakes the idle parent.
            // The next mark is the first member's 45 minutes.
            Assert.InRange(next!.Value, TimeSpan.FromMinutes(13), TimeSpan.FromMinutes(15));
            Assert.False((await rig.Remind()).Sent);
            // A missed mark is not sent late: at 46 minutes only the 45-minute one comes, once.
            await rig.Age(first.Conversation, 46);
            Assert.True((await rig.Remind()).Sent);
            Assert.False((await rig.Remind()).Sent);
            var second45 = (await rig.Notices(wake: true))[^1];
            Assert.Contains(first.Handle, second45, StringComparison.Ordinal);
            Assert.DoesNotContain(second.Handle, second45, StringComparison.Ordinal);
            // A parent waiting in subagent wait gets it with whatever ends the wait, not as a wake of its own.
            await f.Execute("UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='observed',delivered_run_id=@run WHERE kind='team_notice'");
            await f.Execute("INSERT INTO team_waits(conversation_id,owner_user_id,run_id,tool_execution_id,mode) VALUES(@conversation,@owner,@run,@tool,'any')",
                ("tool", await f.Tool(f.Parent, "subagent")));
            await rig.Age(second.Conversation, 46);
            Assert.True((await rig.Remind()).Sent);
            Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));
            // Merged work ends the reminders.
            await f.Execute("UPDATE project_branches SET unmerged=NULL,reminded_at=NULL WHERE conversation_id IN (@a,@b)",
                ("a", first.Conversation), ("b", second.Conversation));
            await rig.Age(first.Conversation, 56);
            Assert.False((await rig.Remind()).Sent);
        });
    }

    // The team lock before any row (SubagentStore.LockTeamAsync; SubagentLockOrderTests): a merge claim and the reminder
    // sweep decide under it, so the retirement sweep and the scheduler, which decide under it too, never interleave with them.
    [PostgreSqlFact]
    public async Task AMergeClaimAndTheReminderSweepDecideUnderTheTeamLock()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Done.", ("x.txt", "x\n"));
            await using (var control = await f.Open())
            await using (var transaction = await control.BeginTransactionAsync(f.Token))
            {
                await SubagentStore.LockTeamAsync(control, transaction, f.Parent.ConversationId, f.Token);
                var merge = rig.Merge(member.Handle);
                await Task.Delay(500, f.Token);
                Assert.False(merge.IsCompleted);
                await transaction.CommitAsync(f.Token);
                Assert.Equal("completed", (await merge).Status);
            }
            var resumed = await rig.Resume(member, "More.");
            await rig.Work(resumed, "Done again.", ("y.txt", "y\n"));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            await rig.Age(member.Conversation, 31);
            var waitTool = await f.Tool(f.Parent with
            {
                Id = resumed.Id,
                ConversationId = member.Conversation,
                ParentConversationId = f.Parent.ConversationId
            }, "team");
            await using (var control = await f.Open())
            await using (var transaction = await control.BeginTransactionAsync(f.Token))
            {
                await SubagentStore.LockTeamAsync(control, transaction, f.Parent.ConversationId, f.Token);
                var remind = rig.Remind();
                await Task.Delay(500, f.Token);
                Assert.False(remind.IsCompleted);
                // Work for the member arrives under the lock (a wait; a message or an activation alike): no reminder.
                await using (var wait = new Npgsql.NpgsqlCommand(
                    "INSERT INTO team_waits(conversation_id,owner_user_id,run_id,tool_execution_id,mode) VALUES(@c,@owner,@r,@t,'any');", control, transaction))
                {
                    wait.Parameters.AddWithValue("c", member.Conversation);
                    wait.Parameters.AddWithValue("owner", f.Parent.OwnerUserId);
                    wait.Parameters.AddWithValue("r", resumed.Id);
                    wait.Parameters.AddWithValue("t", waitTool);
                    await wait.ExecuteNonQueryAsync(f.Token);
                }
                await transaction.CommitAsync(f.Token);
                Assert.False((await remind).Sent);
            }
            Assert.Empty(await rig.Notices(wake: true));
        });
    }

    // With nesting (release 3): an isolated member that delegates forks its own isolated members from its branch and merges
    // them into it; the root's worktree sees nothing until the member is merged in turn.
    [PostgreSqlFact]
    public async Task ANestedIsolatedMemberForksFromAndMergesIntoItsParentMembersBranch()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (lead, _) = await rig.CreateIsolated("Lead part");
            var leadClaim = Below(f.Parent, lead, delegates: true);
            await f.Running(lead);
            await rig.Write(lead.Conversation, ("lead.txt", "lead draft\n"));
            var leadWorktree = await rig.Worktree(lead.Conversation);
            var fork = await rig.Service.ForkForSubagentAsync(leadWorktree, f.Parent.OwnerUserId, lead.Id, null, f.Token);
            using var receipt = JsonDocument.Parse(await f.Store.CreateAsync(leadClaim, await f.Tool(leadClaim),
                new(SubagentTools.Create, "Leaf part", "Add the leaf.", Isolation: SubagentWorktrees.Worktree), null, f.Token, fork));
            var handle = receipt.RootElement.GetProperty("handle").GetString()!;
            var conversation = (Guid)(await f.Scalar("SELECT conversation_id FROM team_members WHERE handle=@h AND team_conversation_id=@conversation",
                ("h", handle)))!;
            var leaf = (await f.Activate(conversation))! with { Handle = handle };
            await rig.Service.EnsureWorktreeAsync(await rig.Branch(leaf.Conversation), f.Token);
            var leafBranch = await rig.Branch(leaf.Conversation);
            var root = await rig.Branch(f.Parent.ConversationId);
            Assert.Equal($"harness/sub/{root.BranchName["harness/".Length..]}/{handle}", leafBranch.BranchName);
            Assert.Equal(lead.Conversation, leafBranch.SourceConversationId);
            Assert.Equal((await rig.Branch(lead.Conversation)).BranchName, leafBranch.BaseBranch);
            Assert.Equal("lead draft\n", await rig.File(leaf.Conversation, "lead.txt"));
            await rig.Work(leaf, "Leaf added.", ("leaf.txt", "leaf\n"));
            // The lead merges its leaf into its own branch (clean first: its draft becomes a milestone).
            Assert.NotNull(await rig.Service.SaveMilestoneAsync(leadWorktree, lead.Id, null, "Lead draft", "Lead", f.Token));
            var merged = await rig.Service.SquashAsync(leadWorktree, lead.Conversation, handle, lead.Id, null, "Lead", f.Token);
            Assert.Equal("completed", merged.Status);
            Assert.Equal("leaf\n", await rig.File(lead.Conversation, "leaf.txt"));
            Assert.False(File.Exists(Path.Combine((await rig.Worktree(f.Parent.ConversationId)).ServerPath, "leaf.txt")));
            Assert.Null(await rig.Unmerged(leaf.Conversation));
            // The root cannot merge its grandchild directly: the leaf merges into the lead's branch.
            await Assert.ThrowsAsync<KeyNotFoundException>(() => rig.Merge(handle));
        }, settings: "max_depth=2");
    }

    // Member-side sync (release verification, live run): the member rebases its branch onto its parent's, resolves the
    // conflict and continues. The conflict wrote CHERRY_PICK_HEAD, which git cannot delete under the worktree's sandbox
    // (packed-refs is read-only there); the guard reported it as a git operation in progress and told the member to abort a
    // rebase that had finished. The server now deletes it where the rebase stops.
    [PostgreSqlFact]
    public async Task AMemberResolvesAConflictWithItsParentsBranchAndLeavesNoOperationInProgress()
    {
        await WithWorktrees(async (f, rig) =>
        {
            await rig.CommitParent("Base", ("numbers.py", "LIMIT = 10\n"));
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("numbers.py", "LIMIT = 15\n\n\ndef square(x):\n    return x * x\n"));
            await rig.CommitParent("Parent work", ("numbers.py", "LIMIT = 20\n"));
            var administration = (await rig.Worktree(member.Conversation)).ServerAdministration;
            Assert.Equal("conflicts", (await rig.Sync(member.Conversation, "start")).Status);
            var cherryPick = Path.Combine(administration, "CHERRY_PICK_HEAD");
            Assert.False(File.Exists(cherryPick));
            await rig.Write(member.Conversation, ("numbers.py", "LIMIT = 20\n\n\ndef square(x):\n    return x * x\n"));
            Assert.Equal("completed", (await rig.Sync(member.Conversation, "continue")).Status);
            Assert.False(File.Exists(cherryPick));
            Assert.Empty(await rig.Service.CheckInvariantsAsync(await rig.Worktree(member.Conversation), f.Token));
            // A cherry-pick of its own (another commit) is still reported; an agent's own rebase leaves one naming
            // REBASE_HEAD's commit, which is not.
            await File.WriteAllTextAsync(cherryPick, (await rig.Resolve("HEAD"))! + "\n", f.Token);
            Assert.Equal("operation_in_progress", Assert.Single(await rig.Service.CheckInvariantsAsync(await rig.Worktree(member.Conversation), f.Token)).Code);
            File.Copy(Path.Combine(administration, "REBASE_HEAD"), cherryPick, overwrite: true);
            Assert.Empty(await rig.Service.CheckInvariantsAsync(await rig.Worktree(member.Conversation), f.Token));
        });
    }

    // The member resolved a conflict with its parent's branch (git_sync, by rebase or merge); the parent's merge of it then
    // starts from the parent state the member synced (RecordSyncedSourceAsync), not from its fork, so it neither raises that
    // conflict again nor shows the parent's own change as the member's work. From the live GB10 conflict scenario: here the
    // member's new lines sit next to the conflicted one, which a base at the fork turns into a second conflict.
    [PostgreSqlTheory]
    [InlineData("rebase")]
    [InlineData("merge")]
    public async Task AMemberThatResolvedItsConflictWithItsParentMergesWithoutRaisingItAgain(string strategy)
    {
        await WithWorktrees(async (f, rig) =>
        {
            const string resolved = "LIMIT = 20\n\n\ndef square(x):\n    return x * x\n";
            await rig.CommitParent("Base", ("numbers.py", "LIMIT = 10\n"));
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("numbers.py", "LIMIT = 15\n\n\ndef square(x):\n    return x * x\n"));
            await rig.CommitParent("Parent work", ("numbers.py", "LIMIT = 20\n"));
            Assert.Equal("conflicts", (await rig.Sync(member.Conversation, "start", strategy)).Status);
            await rig.Write(member.Conversation, ("numbers.py", resolved));
            Assert.Equal("completed", (await rig.Sync(member.Conversation, "continue", strategy)).Status);
            // The review shows only the member's own change: square, not the parent's LIMIT = 20.
            var (diff, _, _) = await rig.Service.MemberDiffAsync(await rig.Worktree(f.Parent.ConversationId), f.Parent.ConversationId,
                member.Handle, null, false, 32_768, f.Token);
            Assert.Equal("completed", (await rig.Merge(member.Handle)).Status);
            Assert.Equal((1, 4, 0), (diff.Stats.FilesChanged, diff.Stats.Insertions, diff.Stats.Deletions));
            Assert.Equal(resolved, await rig.File(f.Parent.ConversationId, "numbers.py"));
            await rig.Service.RefreshMemberAsync(await rig.Branch(member.Conversation), f.Token);
            Assert.Null(await rig.Unmerged(member.Conversation));
            // Syncing again brings the merge commit in; nothing is unmerged after it and the next merge has nothing new.
            Assert.Contains((await rig.Sync(member.Conversation, "start", strategy)).Status, new[] { "completed", "up_to_date" });
            await rig.Service.RefreshMemberAsync(await rig.Branch(member.Conversation), f.Token);
            Assert.Null(await rig.Unmerged(member.Conversation));
            Assert.Contains((await rig.Merge(member.Handle)).Status, new[] { "up_to_date", "completed" });
            Assert.Equal(resolved, await rig.File(f.Parent.ConversationId, "numbers.py"));
        });
    }

    // While the parent's merge of a member sits in conflicts, the member (resumed by a message) cannot sync: the merge records
    // the member's merged state when it completes, which a sync's base would otherwise leave behind (D13 r5 F1: the parent's
    // changes then came back as the member's work). After the merge ends, the member syncs and its state moves forward.
    [PostgreSqlFact]
    public async Task AMemberCannotSyncWhileItsParentMergesItAndSyncsAfterward()
    {
        await WithWorktrees(async (f, rig) =>
        {
            await rig.CommitParent("Base", ("numbers.py", "LIMIT = 10\n"));
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("numbers.py", "LIMIT = 15\n"));
            await rig.CommitParent("Parent work", ("numbers.py", "LIMIT = 20\n"));
            Assert.Equal("conflicts", (await rig.Merge(member.Handle)).Status);
            var resumed = await rig.Resume(member, "Bring my branch in.");
            await f.Running(resumed);
            var refused = await Assert.ThrowsAsync<CodingConflictException>(() => rig.Sync(member.Conversation, "start"));
            Assert.Contains("Your parent is merging your branch", refused.Message, StringComparison.Ordinal);
            Assert.IsType<DBNull>(await f.Scalar("SELECT squashed_commit FROM project_branches WHERE conversation_id=@c", ("c", member.Conversation)));
            await f.Complete(resumed, "Waiting for the merge.");
            await rig.Write(f.Parent.ConversationId, ("numbers.py", "LIMIT = 20\n"));
            Assert.Equal("completed", (await rig.Sync(f.Parent.ConversationId, "continue")).Status);
            var merged = (string)(await f.Scalar("SELECT squashed_commit FROM project_branches WHERE conversation_id=@c", ("c", member.Conversation)))!;
            Assert.Equal(merged, await rig.Resolve(SubagentWorktrees.SquashRef(member.Conversation)));
            // The merge is over: the member syncs, and its state moves to the parent commit it now contains, ref included.
            var again = await rig.Resume(member, "Sync now.");
            await f.Running(again);
            Assert.Equal("conflicts", (await rig.Sync(member.Conversation, "start")).Status);
            await rig.Write(member.Conversation, ("numbers.py", "LIMIT = 20\nSTEP = 5\n"));
            Assert.Equal("completed", (await rig.Sync(member.Conversation, "continue")).Status);
            var parentTip = await rig.Resolve($"refs/heads/{(await rig.Branch(f.Parent.ConversationId)).BranchName}");
            Assert.Equal(parentTip, await f.Scalar("SELECT squashed_commit FROM project_branches WHERE conversation_id=@c", ("c", member.Conversation)));
            Assert.Equal(parentTip, await rig.Resolve(SubagentWorktrees.SquashRef(member.Conversation)));
        });
    }

    // A member stopped in its own git_sync (a rebase in conflicts, its run over) holds a half-rebased worktree with conflict
    // markers on a detached HEAD: the parent's merge of it is refused until the member finishes or aborts its sync (D13 r6 N1),
    // and goes through once it has.
    [PostgreSqlFact]
    public async Task AParentCannotMergeAMemberStoppedInItsOwnSync()
    {
        await WithWorktrees(async (f, rig) =>
        {
            await rig.CommitParent("Base", ("numbers.py", "LIMIT = 10\n"));
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("numbers.py", "LIMIT = 15\nSTEP = 1\n"));
            await rig.CommitParent("Parent work", ("numbers.py", "LIMIT = 20\n"));
            var resumed = await rig.Resume(member, "Bring my branch in.");
            await f.Running(resumed);
            Assert.Equal("conflicts", (await rig.Sync(member.Conversation, "start")).Status);
            await f.Complete(resumed, "Stopped in conflicts.");
            var refused = await Assert.ThrowsAsync<CodingConflictException>(() => rig.Merge(member.Handle));
            Assert.Contains($"{member.Handle} is in the middle of its own git_sync (rebase with conflicts)", refused.Message, StringComparison.Ordinal);
            Assert.Contains("subagent send", refused.Message, StringComparison.Ordinal);
            Assert.Null((await rig.Branch(f.Parent.ConversationId)).SyncOperation);
            Assert.Equal("LIMIT = 20\n", await rig.File(f.Parent.ConversationId, "numbers.py"));
            var again = await rig.Resume(member, "Finish your sync.");
            await f.Running(again);
            await rig.Write(member.Conversation, ("numbers.py", "LIMIT = 20\nSTEP = 1\n"));
            Assert.Equal("completed", (await rig.Sync(member.Conversation, "continue")).Status);
            await f.Complete(again, "Synced.");
            Assert.Equal("completed", (await rig.Merge(member.Handle)).Status);
            Assert.Equal("LIMIT = 20\nSTEP = 1\n", await rig.File(f.Parent.ConversationId, "numbers.py"));
        });
    }

    // The source-branch guard rule: a member's raw git that moves its parent's branch to one of its
    // own commits is reported, while the parent was not working, until the branch is put back. The parent's own commits, a
    // move back (a restore), and any move while the parent works are not the member's.
    [PostgreSqlFact]
    public async Task AMemberThatMovesItsParentsBranchIsReportedUntilItIsPutBack()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("m.txt", "member\n"));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            var worktree = await rig.Worktree(member.Conversation);
            var parentBranch = (await rig.Branch(f.Parent.ConversationId)).BranchName;
            var watch = (await rig.Service.WatchSourceAsync(worktree, f.Token))!;
            var before = watch.Tip;
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            // The member's own raw git moves the parent's branch to its tip.
            var memberTip = (await rig.Service.Engine.ResolveAsync(worktree.Root, "HEAD", f.Token))!;
            Assert.Equal("succeeded", (await rig.Service.Engine.RunAsync(worktree.Root, ["update-ref", $"refs/heads/{parentBranch}", memberTip],
                token: f.Token)).Status);
            var moved = Assert.Single(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            Assert.Equal("source_branch_moved", moved.Code);
            Assert.Contains($"git update-ref refs/heads/{parentBranch} {before} {memberTip}", moved.Message, StringComparison.Ordinal);
            Assert.Single(await rig.Service.GuardAsync(worktree, null, f.Token, watch)); // Still moved: still reported.
            // Opening the member's conversation checks its worktree without the run's watch: the report stays open.
            const string open = "SELECT count(*) FROM coding_diagnostics WHERE code='source_branch_moved' AND resolved_at IS NULL";
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token));
            Assert.Equal(1L, await f.Scalar(open));
            Assert.Equal("succeeded", (await rig.Service.Engine.RunAsync(worktree.Root, ["update-ref", $"refs/heads/{parentBranch}", before, memberTip],
                token: f.Token)).Status);
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            Assert.Equal(0L, await f.Scalar(open));
            // The parent's own commit (a new commit, not the member's) is not reported.
            await rig.CommitParent("Parent work", ("p.txt", "parent\n"));
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            // A move to the member's commit while the parent works is not attributed to the member.
            await f.Execute("UPDATE runs SET status='running',completed_at=NULL WHERE id=@run");
            await rig.Service.Engine.RunAsync(worktree.Root, ["update-ref", $"refs/heads/{parentBranch}", memberTip], token: f.Token);
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            Assert.Null(await rig.Service.WatchSourceAsync(await rig.Worktree(f.Parent.ConversationId), f.Token)); // Not a member.
        });
    }

    // D13 (audit3): a user's redo of a rewind of the parent's branch moves it forward, outside any run, to a commit the member
    // already holds (it synced it). That is Harness's move (ReturnToSafetyPointAsync, through GitEngine.MoveRefAsync), so the
    // guard must not tell the member to undo it; the member's own raw move of the same kind is still reported.
    [PostgreSqlFact]
    public async Task AUsersRedoOfTheParentsBranchIsNotTheMembersMove()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await rig.Work(member, "Own work.", ("m.txt", "member\n"));
            var parentBranch = (await rig.Branch(f.Parent.ConversationId)).BranchName;
            var p0 = (await rig.Resolve($"refs/heads/{parentBranch}"))!;
            await rig.CommitParent("Parent work", ("p.txt", "parent\n"));
            var p1 = (await rig.Resolve($"refs/heads/{parentBranch}"))!;
            var resumed = await rig.Resume(member, "Sync.");
            await f.Running(resumed);
            Assert.Equal("completed", (await rig.Sync(member.Conversation, "start")).Status); // The member now holds P1.
            // A clean rebase's picks left CHERRY_PICK_HEAD behind too (git cannot delete it under the sandbox): removed.
            Assert.False(File.Exists(Path.Combine((await rig.Worktree(member.Conversation)).ServerAdministration, "CHERRY_PICK_HEAD")));
            await f.Complete(resumed, "Synced.");
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE conversation_id=@conversation");
            var worktree = await rig.Worktree(member.Conversation);
            var parentRoot = (await rig.Worktree(f.Parent.ConversationId)).Root;
            var watch = (await rig.Service.WatchSourceAsync(worktree, f.Token))!;
            Assert.Equal(p1, watch.Tip);
            // The user restores the parent's branch (a rewind back to P0), then redoes it (forward to P1), both by Harness.
            await rig.Service.Engine.MoveRefAsync(parentRoot, $"refs/heads/{parentBranch}", p0, p1, f.Token);
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            await rig.Service.Engine.MoveRefAsync(parentRoot, $"refs/heads/{parentBranch}", p1, p0, f.Token);
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            Assert.Equal(p1, watch.Tip);
            // The same move by the member's raw git is reported.
            await rig.Service.Engine.MoveRefAsync(parentRoot, $"refs/heads/{parentBranch}", p0, p1, f.Token);
            Assert.Empty(await rig.Service.GuardAsync(worktree, null, f.Token, watch));
            Assert.Equal("succeeded", (await rig.Service.Engine.RunAsync(worktree.Root, ["update-ref", $"refs/heads/{parentBranch}", p1, p0],
                token: f.Token)).Status);
            Assert.Equal("source_branch_moved", Assert.Single(await rig.Service.GuardAsync(worktree, null, f.Token, watch)).Code);
        });
    }
}

