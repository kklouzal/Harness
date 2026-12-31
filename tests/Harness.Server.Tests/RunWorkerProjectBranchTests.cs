using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Branches of project conversations (docs/coding.md "Branch a conversation"): the history of a chat's branch, and the files of the
// point in a worktree and on a git branch of its own. With real git, a scripted provider and the run worker.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class ProjectBranchRig(Fixture fixture, CodingRig rig) : IDisposable
    {
        internal CodingRig Rig => rig;
        internal Fixture Fixture => fixture;
        internal ConversationBranchService Branches { get; } =
            new(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), rig.Service);

        internal static async Task<ProjectBranchRig> CreateAsync()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            return new(fixture, await CodingRigAsync(fixture));
        }

        /// <summary>One turn; each group is the tool calls of one reply. Returns the requests.</summary>
        internal async Task<List<JsonElement>> TurnAsync(Guid conversation, string? input, params object[][] groups)
        {
            if (input is not null) await BranchRig.QueueAsync(fixture, conversation, input);
            var requests = new List<JsonElement>();
            using var client = new HttpClient(new StubHandler(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                requests.Add(body.RootElement.Clone());
                return Sse(HttpStatusCode.OK, requests.Count <= groups.Length ? ToolCallsStream(groups[requests.Count - 1]) : TextStream("Done."));
            }));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            Assert.Equal(conversation, claim.ConversationId);
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, rig.Workspaces, client, claim,
                providerContextService: CreateProviderContextService(contextMaximum: 65_536), execRuntime: rig.Runtime,
                executionRoots: rig.Roots, coding: rig.Hooks, runtimeContextStatusService: new RuntimeContextStatusService(),
                providerRuntimeSystemMessage: new RuntimeStatusCapability(true));
            await rig.Hooks.CommitTurnAsync(claim, Token);
            return requests;
        }

        internal static object[] Create(params (string Path, string Content)[] files) =>
            [.. files.Select((file, index) => FunctionCall(index, $"create-{file.Path}-{file.Content.Length}", FileTools.CreateName, new { path = file.Path, content = file.Content }))];

        internal static object[] Replace(string path, string from, string to) =>
            [FunctionCall(0, $"edit-{path}-{to}", FileTools.EditName, new { path, old_string = from, new_string = to })];

        /// <summary>The runs' messages in order: a person's, and the last reply of each turn.</summary>
        internal async Task<List<(Guid Asked, Guid Reply, Guid Run)>> TurnsAsync(Guid conversation)
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT (SELECT id FROM messages WHERE run_id=r.id AND role='user'),
                       (SELECT id FROM messages WHERE run_id=r.id AND role='assistant' ORDER BY run_sequence DESC LIMIT 1), r.id
                FROM runs r WHERE r.conversation_id=@conversation AND r.transcript_hidden_by IS NULL ORDER BY r.created_at, r.id;
                """, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            var turns = new List<(Guid, Guid, Guid)>();
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) turns.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
            return turns;
        }

        internal async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            return connection;
        }

        internal async Task ExecuteAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal Task<ConversationBranchOutcome> TryAsync(Guid conversation, Guid message, bool accept = false) =>
            Branches.BranchAsync(fixture.UserId, conversation, new BranchPlace(message, null), null, accept, Token);

        internal async Task<CodingBranch> BranchAsync(Guid conversation, Guid message, bool accept = false) =>
            await MadeAsync(await TryAsync(conversation, message, accept));

        /// <summary>The branch once its worktree is made, which the answer does not wait for.</summary>
        internal async Task<CodingBranch> MadeAsync(ConversationBranchOutcome outcome)
        {
            Assert.True(outcome.Status == ConversationBranchStatus.Created, $"{outcome.Status}: {outcome.Message}");
            var branch = (await rig.Store.GetBranchAsync(fixture.UserId, outcome.ConversationId!.Value, Token))!;
            return await rig.Service.EnsureWorktreeAsync(branch, Token);
        }

        internal string PathOf(Guid conversation, string file) => Path.Combine(Path.GetDirectoryName(rig.Worktree)!, conversation.ToString("D"), file);

        internal async Task<string?> ReadAsync(Guid conversation, string file) =>
            File.Exists(PathOf(conversation, file)) ? await File.ReadAllTextAsync(PathOf(conversation, file), Token) : null;

        internal Task<string> GitAsync(CodingBranch branch, params string[] arguments) => GitAsync(branch.BuildRoot, arguments);

        internal Task<string> ProjectGitAsync(CodingBranch branch, params string[] arguments) => GitAsync(branch.ProjectRoot, arguments);

        private async Task<string> GitAsync(ExecRootDescriptor root, string[] arguments)
        {
            var result = await rig.Service.Engine.RunAsync(root, arguments, token: Token);
            Assert.True(result.Status == "succeeded", Encoding.UTF8.GetString(result.Stderr));
            return Encoding.UTF8.GetString(result.Stdout).Trim();
        }

        /// <summary>As a server leaves a branch that stopped while it made the worktree.</summary>
        internal async Task<CodingBranch> InterruptAsync(CodingBranch branch)
        {
            var start = (await CheckpointsAsync(branch.ConversationId))[0];
            await rig.Service.Engine.RemoveWorktreeAsync(branch.ProjectRoot, branch.ConversationId, Token);
            await ProjectGitAsync(branch, "update-ref", "-d", start.RefName!);
            await ExecuteAsync("""
                UPDATE project_branches SET worktree_state='pending' WHERE conversation_id=@id;
                UPDATE coding_checkpoints SET ref_name=NULL WHERE id=@start;
                """, ("id", branch.ConversationId), ("start", start.Id));
            return (await rig.Store.GetBranchAsync(fixture.UserId, branch.ConversationId, Token))!;
        }

        internal Task<IReadOnlyList<CodingCheckpoint>> CheckpointsAsync(Guid conversation) =>
            rig.Store.ListCheckpointsAsync(fixture.UserId, conversation, 100, null, Token);

        public void Dispose() => rig.Dispose();
    }

    private static string LastInput(List<JsonElement> requests) => requests[0].GetProperty("messages").EnumerateArray()
        .Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

    [PostgreSqlFact]
    public async Task AProjectBranchHasTheFilesOfItsPointAndLeavesTheOriginalAlone()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var original = rig.Fixture.ConversationId;
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Replace("parser.txt", "first", "second"), ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            // By hand, after the last turn.
            await File.WriteAllTextAsync(rig.PathOf(original, "notes.txt"), "mine\n", Token);
            await File.WriteAllTextAsync(rig.PathOf(original, "parser.txt"), "third\n", Token);
            var turns = await rig.TurnsAsync(original);
            var source = (await rig.Rig.Store.GetBranchAsync(rig.Fixture.UserId, original, Token))!;
            var tip = await rig.GitAsync(source, "rev-parse", "HEAD");

            // A reply, and the message after it: the files that turn found.
            var afterFirst = await rig.BranchAsync(original, turns[0].Reply);
            var atSecond = await rig.TryAsync(original, turns[1].Asked);
            Assert.Equal("Go on", atSecond.Draft!.Content);
            foreach (var branch in new[] { afterFirst, await rig.MadeAsync(atSecond) })
            {
                Assert.Equal(("first\n", null, null), (await rig.ReadAsync(branch.ConversationId, "parser.txt"),
                    await rig.ReadAsync(branch.ConversationId, "lexer.txt"), await rig.ReadAsync(branch.ConversationId, "notes.txt")));
                // The turn's own commit, on a git branch of the new conversation.
                Assert.Equal("Worker: Second user", await rig.GitAsync(branch, "log", "-1", "--format=%s"));
                Assert.Equal(CodingSchema.BranchName(branch.Title!, branch.ConversationId), await rig.GitAsync(branch, "branch", "--show-current"));
                Assert.Equal("", await rig.GitAsync(branch, "status", "--porcelain"));
            }

            // The newest reply: what is there now, the changes by hand included.
            var now = await rig.BranchAsync(original, turns[1].Reply);
            Assert.Equal(("third\n", "tokens\n", "mine\n"), (await rig.ReadAsync(now.ConversationId, "parser.txt"),
                await rig.ReadAsync(now.ConversationId, "lexer.txt"), await rig.ReadAsync(now.ConversationId, "notes.txt")));
            Assert.Equal(tip, await rig.GitAsync(now, "rev-parse", "HEAD~1"));
            Assert.DoesNotContain("Harness snapshot", await rig.GitAsync(now, "log", "--format=%s"));

            // The original: same branch, same changes by hand.
            Assert.Equal(tip, await rig.GitAsync(source, "rev-parse", "HEAD"));
            Assert.Equal(["M parser.txt", "?? notes.txt"], (await rig.GitAsync(source, "status", "--porcelain")).Split('\n').Select(line => line.Trim()));
            Assert.Equal(2, (await rig.TurnsAsync(original)).Count);

            // The checkpoints came along, with one ref for all of them and the start as the last.
            var copied = await rig.CheckpointsAsync(now.ConversationId);
            var own = await rig.CheckpointsAsync(original);
            Assert.Equal(CodingService.BranchedLabel, copied[0].Label);
            Assert.Equal((2, CodingCheckpointKind.Turn, true), (copied[0].FilesChanged, copied[0].Kind, copied[0].IsBranchStart));
            Assert.Equal(own.Select(point => (point.Sequence, point.Kind, point.CommitSha, (Guid?)point.Id)),
                copied.Skip(1).Select(point => (point.Sequence, point.Kind, point.CommitSha, point.CopiedFromId)));
            Assert.All(copied, point => Assert.False(point.RefDeleted));
            Assert.Equal(2, (await rig.GitAsync(now, "for-each-ref", "--format=%(refname)", $"refs/harness/checkpoints/{now.ConversationId:D}/")).Split('\n').Length);
            // By the ID the copied messages name.
            Assert.Equal(copied[1].Id, (await rig.Rig.Store.GetCheckpointAsync(rig.Fixture.UserId, now.ConversationId, own[0].Id, Token))!.Id);

            // The original's refs go (30 days after a merge, or with it) and git collects: the branch keeps its checkpoints.
            foreach (var reference in (await rig.GitAsync(now, "for-each-ref", "--format=%(refname)", $"refs/harness/checkpoints/{original:D}/",
                         $"refs/harness/snapshots/{original:D}/")).Split('\n'))
                await rig.ProjectGitAsync(now, "update-ref", "-d", reference);
            await rig.ProjectGitAsync(now, "gc", "--quiet", "--prune=now");
            foreach (var point in copied) Assert.Equal(point.TreeSha, await rig.GitAsync(now, "rev-parse", point.CommitSha + "^{tree}"));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task AProjectBranchGoesBackToItsStartAndToCopiedTurnsAndTellsTheAgentOnce()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var original = rig.Fixture.ConversationId;
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Replace("parser.txt", "first", "second"));
            await File.WriteAllTextAsync(rig.PathOf(original, "notes.txt"), "mine\n", Token);
            var branch = await rig.BranchAsync(original, (await rig.TurnsAsync(original))[1].Reply);

            var input = LastInput(await rig.TurnAsync(branch.ConversationId, "Another way", ProjectBranchRig.Replace("parser.txt", "second", "other")));
            Assert.Contains($"a git worktree of its own, /workspaces/projects/{rig.Rig.ProjectId:D}/worktrees/{branch.ConversationId:D}, on branch {branch.BranchName}, " +
                "with the files as they were at this point.", input);
            Assert.DoesNotContain("saved a milestone", input);
            Assert.DoesNotContain("forked", input);
            Assert.DoesNotContain("worktree of its own", LastInput(await rig.TurnAsync(branch.ConversationId, "And on", ProjectBranchRig.Create(("more.txt", "more\n")))));
            Assert.Equal(("other\n", "mine\n"), (await rig.ReadAsync(branch.ConversationId, "parser.txt"), await rig.ReadAsync(branch.ConversationId, "notes.txt")));

            // /undo, twice: the branch's own turns, back to where it started.
            await rig.Rig.Service.UndoAsync(rig.Fixture.UserId, branch.ConversationId, Token);
            var start = (await rig.CheckpointsAsync(branch.ConversationId)).First(point => point.Label == CodingService.BranchedLabel);
            await rig.Rig.Service.UndoAsync(rig.Fixture.UserId, branch.ConversationId, Token);
            Assert.Equal(("second\n", "mine\n", null), (await rig.ReadAsync(branch.ConversationId, "parser.txt"),
                await rig.ReadAsync(branch.ConversationId, "notes.txt"), await rig.ReadAsync(branch.ConversationId, "more.txt")));
            Assert.Equal(start.CommitSha, await rig.GitAsync(branch, "rev-parse", "HEAD"));

            // A copied turn is edited as in the original: its files are those before it.
            await using (var connection = await rig.OpenAsync())
            await using (var transaction = await connection.BeginTransactionAsync(Token))
            {
                var second = (await rig.TurnsAsync(branch.ConversationId))[1];
                var point = await CodingStore.EditRestorePointAsync(connection, transaction, branch.ConversationId, second.Run, Token);
                var before = (await rig.CheckpointsAsync(branch.ConversationId)).Single(checkpoint => checkpoint.Id == point);
                Assert.Equal((CodingCheckpointKind.Turn, "Second user"), (before.Kind, before.Label));
            }
            Assert.Equal(("second\n", "mine\n"), (await rig.ReadAsync(original, "parser.txt"), await rig.ReadAsync(original, "notes.txt")));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task AProjectBranchAtACheckpointHasTheMessagesAndFilesUpToItAlsoInsideATurn()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var original = rig.Fixture.ConversationId;
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Replace("parser.txt", "first", "second"), ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            var checkpoints = await rig.CheckpointsAsync(original);
            var inside = checkpoints.Where(point => point.Kind == CodingCheckpointKind.Snapshot).OrderBy(point => point.Sequence).ElementAt(1);
            var turn = checkpoints.Where(point => point.Kind == CodingCheckpointKind.Turn).OrderBy(point => point.Sequence).First();

            var outcome = await rig.Branches.BranchAsync(rig.Fixture.UserId, original, new BranchPlace(null, inside.Id), null, false, Token);
            Assert.Null(outcome.Draft);
            var middle = await rig.MadeAsync(outcome);
            Assert.Equal(("second\n", null), (await rig.ReadAsync(middle.ConversationId, "parser.txt"), await rig.ReadAsync(middle.ConversationId, "lexer.txt")));
            // Its commits: the first turn's, then the files of the middle of the second, on top of it.
            Assert.Equal(["Files at the branch point", "Worker: Second user"], (await rig.GitAsync(middle, "log", "-2", "--format=%s")).Split('\n'));
            var asked = await rig.TurnAsync(middle.ConversationId, "Only this", ProjectBranchRig.Create(("own.txt", "own\n")));
            var sent = asked[0].GetProperty("messages").GetRawText();
            Assert.Contains("edit-parser.txt-second", sent);
            Assert.DoesNotContain("lexer.txt", sent);
            await rig.Rig.Service.UndoAsync(rig.Fixture.UserId, middle.ConversationId, Token);
            Assert.Equal(("second\n", null), (await rig.ReadAsync(middle.ConversationId, "parser.txt"), await rig.ReadAsync(middle.ConversationId, "own.txt")));

            var atTurn = await rig.MadeAsync(await rig.Branches.BranchAsync(rig.Fixture.UserId, original, new BranchPlace(null, turn.Id), null, false, Token));
            Assert.Equal(turn.CommitSha, await rig.GitAsync(atTurn, "rev-parse", "HEAD"));
            Assert.Single(await rig.TurnsAsync(atTurn.ConversationId));

            // A branch of the branch, at a turn that both have as copies.
            var second = await rig.BranchAsync(atTurn.ConversationId, (await rig.TurnsAsync(atTurn.ConversationId))[0].Reply);
            Assert.Equal(turn.Id, (await rig.CheckpointsAsync(second.ConversationId)).Single(point => point.Label == "Second user").CopiedFromId);
            Assert.Equal("first\n", await rig.ReadAsync(second.ConversationId, "parser.txt"));

            // A message that reached the agent between the two tool calls: what it had by then, and that message as the draft.
            var input = (await rig.TurnsAsync(original))[1].Asked;
            await rig.ExecuteAsync("""
                SELECT set_config('harness.input_origin','user_steering',true), set_config('harness.input_receipt','receipt-1',true);
                UPDATE messages SET content=content || E'\n\nUse tabs' WHERE id=@id;
                UPDATE conversation_input_appends part SET after_sequence=first.run_sequence, delivered_at=first.completed_at + interval '1 microsecond'
                FROM (SELECT t.run_sequence, t.completed_at FROM tool_executions t JOIN messages m ON m.run_id=t.run_id WHERE m.id=@id
                    ORDER BY t.run_sequence LIMIT 1) first WHERE part.message_id=@id;
                UPDATE messages m SET delivered_inputs=jsonb_set(m.delivered_inputs, '{0,0}', to_jsonb(part.after_sequence))
                FROM conversation_input_appends part WHERE part.message_id=m.id AND m.id=@id;
                """, ("id", input));
            await using (var connection = await rig.OpenAsync())
            await using (var part = new NpgsqlCommand("SELECT id FROM conversation_input_appends WHERE message_id=@id", connection))
            {
                part.Parameters.AddWithValue("id", input);
                var steered = await rig.TryAsync(original, (Guid)(await part.ExecuteScalarAsync(Token))!);
                Assert.Equal("Use tabs", steered.Draft!.Content.Trim());
                var cut = await rig.MadeAsync(steered);
                Assert.Equal(("second\n", null), (await rig.ReadAsync(cut.ConversationId, "parser.txt"), await rig.ReadAsync(cut.ConversationId, "lexer.txt")));
            }

            // The branch's start has no messages before it.
            var start = checkpoints.Single(point => point.Kind == CodingCheckpointKind.Base);
            Assert.Equal(ConversationBranchStatus.NotBranchable,
                (await rig.Branches.BranchAsync(rig.Fixture.UserId, original, new BranchPlace(null, start.Id), null, false, Token)).Status);
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task FilesThatCannotBeRestoredAreToldBeforeAnythingIsCreated()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var original = rig.Fixture.ConversationId;
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            var large = rig.PathOf(original, "model.bin");
            await File.WriteAllBytesAsync(large, new byte[GitEngine.LargeFileBytes + 1], Token);
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("last.txt", "last\n")));
            var turns = await rig.TurnsAsync(original);

            // A large file that no checkpoint holds comes along while it is still the same.
            Assert.True(File.Exists(rig.PathOf((await rig.BranchAsync(original, turns[1].Reply)).ConversationId, "model.bin")));
            await File.WriteAllBytesAsync(large, new byte[GitEngine.LargeFileBytes + 2], Token);
            var refused = await rig.TryAsync(original, turns[1].Reply);
            Assert.Equal((ConversationBranchStatus.FilesDiffer, "A large file changed since this message and no checkpoint holds it, so the branch would start without it: model.bin."),
                (refused.Status, refused.Message));
            Assert.Null(refused.ConversationId);
            var without = await rig.BranchAsync(original, turns[1].Reply, accept: true);
            Assert.Equal((false, "tokens\n"), (File.Exists(rig.PathOf(without.ConversationId, "model.bin")), await rig.ReadAsync(without.ConversationId, "lexer.txt")));
            Assert.Contains("Not all files are as they were at this point", LastInput(await rig.TurnAsync(without.ConversationId, "And now")));
            // The newest reply has the file as it is now.
            Assert.Equal(GitEngine.LargeFileBytes + 2, new FileInfo(rig.PathOf((await rig.BranchAsync(original, turns[2].Reply)).ConversationId, "model.bin")).Length);

            // An unfinished sync: the files from before it.
            await rig.ExecuteAsync("UPDATE coding_conversations SET sync_operation='merge', sync_started_at=clock_timestamp() WHERE conversation_id=@id", ("id", original));
            var syncing = await rig.TryAsync(original, turns[2].Reply);
            Assert.StartsWith("This conversation is in the middle of taking over main, so the branch would start with the files from before that", syncing.Message);
            await rig.ExecuteAsync("UPDATE coding_conversations SET sync_operation=NULL, sync_started_at=NULL WHERE conversation_id=@id", ("id", original));

            // Retention removed the merged branch and its checkpoints: only the default branch is left.
            await rig.ExecuteAsync("""
                UPDATE project_branches SET worktree_state='removed', status='merged' WHERE conversation_id=@id;
                UPDATE coding_checkpoints SET ref_deleted_at=clock_timestamp() WHERE conversation_id=@id;
                """, ("id", original));
            var gone = await rig.TryAsync(original, turns[2].Reply);
            Assert.Equal((ConversationBranchStatus.FilesDiffer, "The files of this point are no longer kept, so the branch would start with the files that main has now."),
                (gone.Status, gone.Message));
            var fresh = await rig.BranchAsync(original, turns[2].Reply, accept: true);
            Assert.Null(await rig.ReadAsync(fresh.ConversationId, "parser.txt"));
            Assert.Equal("Branch created", Assert.Single(await rig.CheckpointsAsync(fresh.ConversationId)).Label);
            Assert.Equal(3, (await rig.TurnsAsync(fresh.ConversationId)).Count);
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task RewindsModesAndMilestonesOfTheOriginalCountUpToThePoint()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var (original, owner, service) = (rig.Fixture.ConversationId, rig.Fixture.UserId, rig.Rig.Service);
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Replace("parser.txt", "first", "second"));
            var first = (await rig.CheckpointsAsync(original)).Single(point => point.Label == "Second user");
            // Between the turns: the person goes back to the first files, and the next turn finds those, in Plan mode.
            await service.RewindAsync(owner, original, first.Id, "files", Token);
            await rig.Rig.Store.SetModeAsync(owner, original, CodingMode.Plan, null, Token);
            var plan = CodingOverlay.PlanPath(original);
            await rig.TurnAsync(original, "Plan it", ProjectBranchRig.Create((plan, "1. Parse\n")));
            await rig.Rig.Store.SetModeAsync(owner, original, CodingMode.Build, null, Token);
            await rig.TurnAsync(original, "Build it", ProjectBranchRig.Create(("built.txt", "built\n")));
            var turns = await rig.TurnsAsync(original);

            var beforePlan = await rig.BranchAsync(original, turns[1].Reply);
            Assert.Equal(("first\n", CodingMode.Plan), (await rig.ReadAsync(beforePlan.ConversationId, "parser.txt"), beforePlan.Mode));
            // The note of the rewind had come with the turn that is not copied.
            var told = LastInput(await rig.TurnAsync(beforePlan.ConversationId, "Go on here"));
            Assert.Contains("The user restored this conversation's files to checkpoint", told);
            Assert.Contains("Plan mode", told);

            var planned = await rig.BranchAsync(original, turns[2].Reply);
            Assert.Equal((CodingMode.Build, null, "1. Parse\n"), (planned.Mode, await rig.ReadAsync(planned.ConversationId, "built.txt"),
                await rig.ReadAsync(planned.ConversationId, plan)));
            Assert.Equal(plan, await service.EarlierPlanAsync(planned, Token));
            Assert.Null(await service.EarlierPlanAsync((await rig.Rig.Store.GetBranchAsync(owner, original, Token))!, Token));
            // Before Plan nothing said Build, and nothing does in a new context window that begins in Build.
            Assert.Equal(CodingMode.Build, (await rig.BranchAsync(original, turns[0].Reply)).Mode);
            await rig.ExecuteAsync("""
                DELETE FROM coding_frames WHERE run_id=@run;
                UPDATE runtime_status_frames SET window_key='after a compaction' WHERE run_id=@run;
                """, ("run", turns[3].Run));
            await rig.Rig.Store.SetModeAsync(owner, original, CodingMode.Plan, null, Token);
            Assert.Equal(CodingMode.Build, (await rig.BranchAsync(original, turns[2].Reply)).Mode);
            await rig.Rig.Store.SetModeAsync(owner, original, CodingMode.Build, null, Token);

            // A rewind that waits hides the last turns with the next message. Until then they are there, with the files from before it.
            await File.WriteAllTextAsync(rig.PathOf(original, "notes.txt"), "mine\n", Token);
            await service.RewindAsync(owner, original, first.Id, "files_and_conversation", Token);
            Assert.Null(await rig.ReadAsync(original, "built.txt"));
            var kept = await rig.BranchAsync(original, turns[3].Reply);
            Assert.Equal(("built\n", "mine\n"), (await rig.ReadAsync(kept.ConversationId, "built.txt"), await rig.ReadAsync(kept.ConversationId, "notes.txt")));
            var copied = await rig.TurnsAsync(kept.ConversationId);
            Assert.Equal(4, copied.Count);
            // The first change of a branch's own mode says nothing about the turns it was given.
            await rig.Rig.Store.SetModeAsync(owner, kept.ConversationId, CodingMode.Plan, null, Token);
            Assert.Equal(CodingMode.Plan, (await rig.BranchAsync(kept.ConversationId, copied[1].Reply)).Mode);
            await using var connection = await rig.OpenAsync();
            Assert.Null(await CodingStore.PendingRewindAsync(connection, null!, kept.ConversationId, Token));
            Assert.NotNull(await CodingStore.PendingRewindAsync(connection, null!, original, Token));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task ALargeFileComesAlongWhateverRecordedThePoint()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var (original, owner, service) = (rig.Fixture.ConversationId, rig.Fixture.UserId, rig.Rig.Service);
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            // A turn that changes nothing else records no checkpoint, so none names the file.
            var large = rig.PathOf(original, "model.bin");
            await File.WriteAllBytesAsync(large, new byte[GitEngine.LargeFileBytes + 1], Token);
            await rig.TurnAsync(original, "What is it?");
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            var turns = await rig.TurnsAsync(original);
            var quiet = await rig.BranchAsync(original, turns[1].Reply);
            Assert.Equal((true, null), (File.Exists(rig.PathOf(quiet.ConversationId, "model.bin")), await rig.ReadAsync(quiet.ConversationId, "lexer.txt")));

            // A branch of a branch whose files are still on their way: they are made first.
            var first = await rig.InterruptAsync(await rig.BranchAsync(original, turns[2].Reply));
            var second = await rig.BranchAsync(first.ConversationId, (await rig.TurnsAsync(first.ConversationId))[2].Reply);
            Assert.Equal((true, "tokens\n"), (File.Exists(rig.PathOf(second.ConversationId, "model.bin")), await rig.ReadAsync(second.ConversationId, "lexer.txt")));

            // Changed in the original after the branch was made, but before its files were: neither half nor new, and said.
            var late = await rig.InterruptAsync(await rig.BranchAsync(original, turns[2].Reply));
            await File.WriteAllBytesAsync(large, new byte[GitEngine.LargeFileBytes + 2], Token);
            late = await service.EnsureWorktreeAsync(late, Token);
            Assert.False(File.Exists(rig.PathOf(late.ConversationId, "model.bin")));
            Assert.Contains("Not all files are as they were at this point", LastInput(await rig.TurnAsync(late.ConversationId, "And now")));

            // A rewind that waits leaves such files where they are.
            var checkpoint = (await rig.CheckpointsAsync(original)).Single(point => point.Label == "Second user");
            await service.RewindAsync(owner, original, checkpoint.Id, "files_and_conversation", Token);
            var held = await rig.BranchAsync(original, turns[2].Reply);
            Assert.Equal((true, "tokens\n"), (File.Exists(rig.PathOf(held.ConversationId, "model.bin")), await rig.ReadAsync(held.ConversationId, "lexer.txt")));

            // More than is ever copied: said first, and the branch works without it.
            await using (var huge = File.Create(rig.PathOf(original, "disk.img"))) huge.SetLength(ProjectImport.MaximumBytes + 1);
            Assert.Equal(ConversationBranchStatus.Created, (await rig.TryAsync(original, turns[2].Reply)).Status); // It came after that point.
            await service.RedoAsync(owner, original, Token);
            var refused = await rig.TryAsync(original, turns[2].Reply);
            Assert.Equal((ConversationBranchStatus.FilesDiffer, "Large files that no checkpoint holds are copied up to 8 GiB together, so the branch would start without disk.img."),
                (refused.Status, refused.Message));
            var without = await rig.BranchAsync(original, turns[2].Reply, accept: true);
            Assert.Equal((true, false), (File.Exists(rig.PathOf(without.ConversationId, "model.bin")), File.Exists(rig.PathOf(without.ConversationId, "disk.img"))));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task ARepositoryInsideTheProjectIsSaidToStayBehind()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var original = rig.Fixture.ConversationId;
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            var inner = rig.PathOf(original, "vendor/lib");
            Directory.CreateDirectory(inner);
            await File.WriteAllTextAsync(Path.Combine(inner, "lib.txt"), "lib\n", Token);
            foreach (var arguments in new string[][] { ["init", "--quiet"], ["add", "-A"], ["-c", "user.name=A", "-c", "user.email=a@example.invalid", "commit", "--quiet", "-m", "Lib"] })
            {
                using var git = System.Diagnostics.Process.Start(ExecSandbox.GitExecutable, ["-C", inner, .. arguments]);
                await git.WaitForExitAsync(Token);
                Assert.Equal(0, git.ExitCode);
            }
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("last.txt", "last\n")));
            var turns = await rig.TurnsAsync(original);

            foreach (var reply in new[] { turns[1].Reply, turns[2].Reply })
            {
                var refused = await rig.TryAsync(original, reply);
                Assert.Equal((ConversationBranchStatus.FilesDiffer, "Git does not keep the files of a repository inside this one, so in the branch this folder would be empty: vendor/lib."),
                    (refused.Status, refused.Message));
            }
            var branch = await rig.BranchAsync(original, turns[2].Reply, accept: true);
            Assert.Equal(("last\n", null), (await rig.ReadAsync(branch.ConversationId, "last.txt"), await rig.ReadAsync(branch.ConversationId, "vendor/lib/lib.txt")));
            Assert.Null(await rig.ReadAsync((await rig.BranchAsync(original, turns[0].Reply)).ConversationId, "vendor/lib/lib.txt"));
            Assert.Equal("lib\n", await rig.ReadAsync(original, "vendor/lib/lib.txt"));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task ARestoreOfOnePathOrToATurnFromBeforeASyncIsNotTakenForTheWholeCheckpoint()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var (original, owner, service) = (rig.Fixture.ConversationId, rig.Fixture.UserId, rig.Rig.Service);
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n"), ("same.txt", "same\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Replace("parser.txt", "first", "second"));
            // The agent restores a file that is still the same: nothing changes, so no checkpoint follows.
            var first = (await rig.CheckpointsAsync(original)).Single(point => point.Label == "Second user");
            await rig.TurnAsync(original, "Put same.txt back",
                [FunctionCall(0, "restore-same", GitTools.CheckpointName, new { action = "restore", checkpoint_id = first.Id, paths = new[] { "same.txt" } })]);
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            var turns = await rig.TurnsAsync(original);
            Assert.Equal("second\n", await rig.ReadAsync((await rig.BranchAsync(original, turns[2].Reply)).ConversationId, "parser.txt"));
            await using (var connection = await rig.OpenAsync())
            await using (var transaction = await connection.BeginTransactionAsync(Token))
                Assert.NotEqual(first.Id, await CodingStore.EditRestorePointAsync(connection, transaction, original, turns[3].Run, Token));

            // The default branch moves on, the person takes it over, and goes back to a turn from before that: its files are then
            // those of the turn with what came from the default branch.
            var side = await rig.BranchAsync(original, turns[0].Reply);
            await rig.TurnAsync(side.ConversationId, "Elsewhere", ProjectBranchRig.Create(("other.txt", "from main\n")));
            await rig.ProjectGitAsync(side, "update-ref", "refs/heads/main", await rig.GitAsync(side, "rev-parse", "HEAD"));
            var lexed = (await rig.CheckpointsAsync(original)).First(point => point.Kind == CodingCheckpointKind.Turn);
            Assert.Equal("synced", (await service.SyncWithBaseAsync(owner, original, Token)).Status);
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Create(("last.txt", "last\n")));
            await service.RewindAsync(owner, original, lexed.Id, "files", Token);
            Assert.Equal(("from main\n", null), (await rig.ReadAsync(original, "other.txt"), await rig.ReadAsync(original, "last.txt")));
            await rig.TurnAsync(original, "And on", ProjectBranchRig.Create(("more.txt", "more\n")));
            var synced = await rig.BranchAsync(original, (await rig.TurnsAsync(original))[4].Reply);
            Assert.Equal(("tokens\n", "from main\n", null, null), (await rig.ReadAsync(synced.ConversationId, "lexer.txt"),
                await rig.ReadAsync(synced.ConversationId, "other.txt"), await rig.ReadAsync(synced.ConversationId, "last.txt"),
                await rig.ReadAsync(synced.ConversationId, "more.txt")));
            Assert.Equal("", await rig.GitAsync(synced, "status", "--porcelain"));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task APointKeepsItsModeItsHistoryAndWhatWasNotRecordedHoweverMuchCameLater()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var (original, owner, service) = (rig.Fixture.ConversationId, rig.Fixture.UserId, rig.Rig.Service);
        try
        {
            await rig.TurnAsync(original, null, ProjectBranchRig.Create(("parser.txt", "first\n")));
            await rig.TurnAsync(original, "Go on", ProjectBranchRig.Replace("parser.txt", "first", "second"), ProjectBranchRig.Create(("lexer.txt", "tokens\n")));
            // By hand, back to what the second turn had in its middle; the next turn commits that.
            File.Delete(rig.PathOf(original, "lexer.txt"));
            await rig.Rig.Store.SetModeAsync(owner, original, CodingMode.Plan, null, Token);
            await Task.Delay(1_100, Token); // The time of a commit is in whole seconds.
            await rig.TurnAsync(original, "Plan it");
            await rig.TurnAsync(original, "Plan more");
            var turns = await rig.TurnsAsync(original);

            var inside = (await rig.CheckpointsAsync(original)).Where(point => point.Kind == CodingCheckpointKind.Snapshot).OrderBy(point => point.Sequence).ElementAt(1);
            var middle = await rig.MadeAsync(await rig.Branches.BranchAsync(owner, original, new BranchPlace(null, inside.Id), null, false, Token));
            Assert.Equal(["Files at the branch point", "Worker: Second user"], (await rig.GitAsync(middle, "log", "-2", "--format=%s")).Split('\n'));
            Assert.Equal(CodingMode.Build, middle.Mode);

            // The notes that say Plan go a day after the window they belong to; the mode has not changed since.
            await rig.ExecuteAsync("""
                DELETE FROM coding_frames f USING runs r WHERE r.id=f.run_id AND r.conversation_id=@id;
                DELETE FROM runtime_status_frames f USING runs r WHERE r.id=f.run_id AND r.conversation_id=@id;
                """, ("id", original));
            var planned = await rig.BranchAsync(original, turns[2].Reply);
            Assert.Equal(CodingMode.Plan, planned.Mode);
            // It has changed since, so nothing says what it was: Plan, which changes no file.
            await rig.Rig.Store.SetModeAsync(owner, original, CodingMode.Build, null, Token);
            Assert.Equal(CodingMode.Plan, (await rig.BranchAsync(original, turns[2].Reply)).Mode);

            // What the original's running turn records meanwhile does not make an older point another one.
            var (_, _, run) = turns[0];
            var older = new ConversationBranchPoint(turns[0].Reply, Reply: true, run, null, Guid.Empty, false, false, "succeeded",
                await ScalarAsync<DateTime>(rig.Fixture.ConnectionString, "SELECT created_at FROM runs WHERE id=@id", run), DateTime.UtcNow, DateTime.UtcNow);
            var before = (await service.PrepareBranchAsync(owner, original, older, Token)).Point;
            await rig.ExecuteAsync("""
                INSERT INTO coding_checkpoints(id, conversation_id, sequence, kind, run_id, ref_name, commit_sha, tree_sha)
                SELECT gen_random_uuid(), conversation_id, sequence + 1, 'snapshot', @run, 'refs/harness/snapshots/x', commit_sha, tree_sha
                FROM coding_checkpoints WHERE conversation_id=@id ORDER BY sequence DESC LIMIT 1
                """, ("id", original), ("run", turns[3].Run));
            Assert.Equal(before, (await service.PrepareBranchAsync(owner, original, older, Token)).Point);

            // Checkpoints that failed after this point, and again later.
            for (var turn = 0; turn < 2; turn++)
            {
                await rig.Rig.Store.RecordDiagnosticAsync(owner, rig.Rig.ProjectId, original, null, "snapshot_failed", "capture_failed", "No space left.", Token);
                await rig.ExecuteAsync("""
                    INSERT INTO runs(id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
                    UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run;
                    UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
                    """, ("run", Guid.NewGuid()), ("owner", owner), ("conversation", original));
            }
            Assert.StartsWith("Some changes before this message could not be recorded", (await rig.TryAsync(original, turns[3].Reply)).Message);

            // A server that stopped just before the last step goes on by itself, too.
            await rig.ExecuteAsync("UPDATE project_branches SET worktree_state='pending' WHERE conversation_id=@id", ("id", planned.ConversationId));
            await service.ResumePreparationsAsync(owner, Token);
            for (var attempt = 0; attempt < 100 && (await rig.Rig.Store.GetBranchAsync(owner, planned.ConversationId, Token))!.WorktreeState != "present"; attempt++)
                await Task.Delay(50, Token);
            Assert.Equal("present", (await rig.Rig.Store.GetBranchAsync(owner, planned.ConversationId, Token))!.WorktreeState);
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task ABranchFindsThePlanAndTheFilesOfAnOriginalThatWasDeleted()
    {
        using var rig = await ProjectBranchRig.CreateAsync();
        var (original, owner, service) = (rig.Fixture.ConversationId, rig.Fixture.UserId, rig.Rig.Service);
        try
        {
            await rig.ExecuteAsync("UPDATE coding_conversations SET mode='plan' WHERE conversation_id=@id", ("id", original));
            var plan = CodingOverlay.PlanPath(original);
            await rig.TurnAsync(original, null, ProjectBranchRig.Create((plan, "1. Parse\n")));
            await File.WriteAllBytesAsync(rig.PathOf(original, "model.bin"), new byte[GitEngine.LargeFileBytes + 1], Token);
            // The person writes a note, which starts no turn, and goes back while it is the newest message.
            var note = Guid.NewGuid();
            await rig.ExecuteAsync("""
                INSERT INTO messages(id, owner_user_id, conversation_id, role, content, execution_scope_id)
                SELECT @note, owner_user_id, conversation_id, 'user', 'A note', execution_scope_id FROM messages WHERE conversation_id=@id LIMIT 1
                """, ("note", note), ("id", original));
            var start = (await rig.CheckpointsAsync(original)).Single(point => point.Kind == CodingCheckpointKind.Turn);
            await File.WriteAllTextAsync(rig.PathOf(original, "notes.txt"), "mine\n", Token);
            await service.RewindAsync(owner, original, start.Id, "files_and_conversation", Token);
            Assert.Null(await rig.ReadAsync(original, "notes.txt"));
            var branch = await rig.BranchAsync(original, note);
            Assert.Equal("mine\n", await rig.ReadAsync(branch.ConversationId, "notes.txt"));

            // Deleted before the branch's files were made: its worktree is removed later, by the hourly pass.
            branch = await rig.InterruptAsync(branch);
            await rig.ExecuteAsync("DELETE FROM conversations WHERE id=@id", ("id", original));
            branch = await service.EnsureWorktreeAsync(branch, Token);
            Assert.True(File.Exists(rig.PathOf(branch.ConversationId, "model.bin")));
            Assert.Equal(plan, await service.EarlierPlanAsync(branch, Token));
        }
        finally { await PostgresTestSupport.DeleteUsers(rig.Fixture.ConnectionString, rig.Fixture.UserId); }
    }
}
