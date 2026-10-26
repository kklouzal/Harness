using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Coding projects end to end against the test database and real git through the managed
/// sandbox path: project creation and import, conversation worktrees, snapshots, turn commits,
/// rewinds and redo, the DB-backed root source, mode changes, maintenance with a controlled clock
/// and API validation.
/// </summary>
public sealed class CodingProjectsPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Harness : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal required HttpClient Client { get; init; }
        internal required string Root { get; init; }
        internal required ControlledClock Clock { get; init; }
        internal CodingService Service => Factory.Services.GetRequiredService<CodingService>();
        internal CodingStore Store => Factory.Services.GetRequiredService<CodingStore>();
        internal string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id);
            if (Directory.Exists(Root))
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private static async Task<Harness> StartAsync(string prefix)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{prefix}-{Guid.NewGuid():N}", "Coding fixture"));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-coding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var clock = new ControlledClock(DateTimeOffset.UtcNow);
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IExecRuntime>();
            services.AddSingleton<IExecRuntime>(new ManagedGitRuntime(new WorkspaceSettings(root)));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        return new() { Owner = owner, Factory = factory, Client = factory.CreateClient(), Root = root, Clock = clock };
    }

    private static void SkipWithoutGit() =>
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    private static async Task<Guid> CreateAgentAsync(HttpClient client, string name = "Coder")
    {
        using var response = await client.PostAsJsonAsync("/api/agents", new { name, systemPrompt = "Write careful code." }, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetGuid();
    }

    private static async Task<(Guid Project, Guid Conversation)> ProjectWithConversationAsync(Harness harness, Guid agent)
    {
        using var created = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Demo " + Guid.NewGuid().ToString("N")[..6], defaultAgentId = agent }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
        using var conversation = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Fix the parser" }, Token);
        Assert.Equal(HttpStatusCode.Created, conversation.StatusCode);
        var body = await Json(conversation);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("worktreeError").ValueKind);
        return (project, body.GetProperty("conversation").GetProperty("conversationId").GetGuid());
    }

    private static async Task<Guid> AdmitTurnAsync(Harness harness, Guid conversation, string content)
    {
        using var turn = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/turns", new { content }, Token);
        Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
        return (await Json(turn)).GetProperty("run").GetProperty("id").GetGuid();
    }

    private static async Task FinishRunAsync(Harness harness, Guid run)
    {
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run; UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;",
            connection);
        command.Parameters.AddWithValue("run", run);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<string> GitAsync(Harness harness, ExecRootDescriptor root, params string[] arguments)
    {
        var result = await harness.Service.Engine.RunAsync(root, arguments, token: Token);
        Assert.Equal("succeeded", result.Status);
        return System.Text.Encoding.UTF8.GetString(result.Stdout).Trim();
    }

    [PostgreSqlFact]
    public async Task ProjectsAreCreatedEmptyOrImportedByCopyWithValidationAndSeededRules()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("coding-create");
        var agent = await CreateAgentAsync(harness.Client);

        foreach (var invalid in new object[]
                 {
                     new { name = "" }, new { name = "x", defaultBranch = "../main" }, new { name = "x", defaultBranch = "a.lock" },
                     new { name = "x", defaultModel = "m" }, new { name = "x", import = new { agentId = agent, path = "../other" } },
                     new { name = "x", import = new { path = "src" } }
                 })
        {
            using var refused = await harness.Client.PostAsJsonAsync("/api/projects", invalid, Token);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using (var empty = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Empty", defaultAgentId = agent }, Token))
        {
            Assert.Equal(HttpStatusCode.Created, empty.StatusCode);
            var project = (await Json(empty)).GetProperty("project");
            Assert.Equal("ready", project.GetProperty("state").GetString());
            Assert.Equal("main", project.GetProperty("defaultBranch").GetString());
            var id = project.GetProperty("id").GetGuid();
            Assert.True(File.Exists(Path.Combine(harness.Root, "projects", id.ToString("D"), "repo.git", "HEAD")));
            Assert.Contains("/.harness/exec-output/", await File.ReadAllTextAsync(
                Path.Combine(harness.Root, "projects", id.ToString("D"), "repo.git", "info", "exclude"), Token));
            using var rules = await harness.Client.GetAsync("/api/rules", Token);
            Assert.Contains((await Json(rules)).GetProperty("rules").EnumerateArray(),
                rule => rule.GetProperty("scope").GetString() == "project" && rule.GetProperty("projectId").GetGuid() == id);
        }
        using (var duplicate = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "empty" }, Token))
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // Import copies the subtree: links are recreated literally, nested repositories and runtime
        // directories are skipped, and a link on the source path is refused.
        var workspace = Path.Combine(harness.Root, agent.ToString("D"));
        Directory.CreateDirectory(Path.Combine(workspace, "app", "src"));
        Directory.CreateDirectory(Path.Combine(workspace, "app", ".git"));
        Directory.CreateDirectory(Path.Combine(workspace, "app", ".home"));
        Directory.CreateDirectory(Path.Combine(workspace, "app", ".harness", "exec-output"));
        Directory.CreateDirectory(Path.Combine(workspace, "app", ".harness", "commands"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "app", "src", "main.c"), "int main(void){return 0;}\n", Token);
        await File.WriteAllTextAsync(Path.Combine(workspace, "app", ".git", "HEAD"), "ref: refs/heads/x\n", Token);
        await File.WriteAllTextAsync(Path.Combine(workspace, "app", ".home", "secret"), "x\n", Token);
        await File.WriteAllTextAsync(Path.Combine(workspace, "app", ".harness", "exec-output", "log"), "x\n", Token);
        await File.WriteAllTextAsync(Path.Combine(workspace, "app", ".harness", "commands", "review.md"), "Review $ARGUMENTS\n", Token);
        File.CreateSymbolicLink(Path.Combine(workspace, "app", "link"), "../../outside/secret");
        File.CreateSymbolicLink(Path.Combine(workspace, "linked"), Path.Combine(workspace, "app"));
        using (var refusedLink = await harness.Client.PostAsJsonAsync("/api/projects",
                   new { name = "Linked", import = new { agentId = agent, path = "linked" } }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, refusedLink.StatusCode);
        using var imported = await harness.Client.PostAsJsonAsync("/api/projects",
            new { name = "Imported", import = new { agentId = agent, path = "app" } }, Token);
        Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        var importBody = await Json(imported);
        var importedId = importBody.GetProperty("project").GetProperty("id").GetGuid();
        Assert.Equal(1, importBody.GetProperty("import").GetProperty("symbolicLinks").GetInt64());
        Assert.Equal(1, importBody.GetProperty("import").GetProperty("skippedRepositories").GetInt64());
        var root = ExecRootDescriptor.Project(agent, importedId);
        var files = await GitAsync(harness, root, "ls-tree", "-r", "--name-only", "refs/heads/main");
        Assert.Equal([".harness/commands/review.md", "link", "src/main.c"], files.Split('\n'));
        Assert.Equal("120000", (await GitAsync(harness, root, "ls-tree", "refs/heads/main", "link")).Split(' ')[0]);
        Assert.Equal("../../outside/secret", await GitAsync(harness, root, "cat-file", "blob", "refs/heads/main:link"));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(harness.Root, "projects", importedId.ToString("D"), "worktrees")));

        // The file browser reads the default branch.
        using var listing = await harness.Client.GetAsync($"/api/projects/{importedId}/files?path=src", Token);
        Assert.Equal("main.c", (await Json(listing)).GetProperty("entries")[0].GetProperty("name").GetString());
        using var file = await harness.Client.GetAsync($"/api/projects/{importedId}/file?path=src/main.c", Token);
        Assert.StartsWith("int main", (await Json(file)).GetProperty("content").GetString());
        using var escape = await harness.Client.GetAsync($"/api/projects/{importedId}/file?path=../x", Token);
        Assert.Equal(HttpStatusCode.BadRequest, escape.StatusCode);

        using (var delete = await harness.Client.DeleteAsync($"/api/projects/{importedId}", Token))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(harness.Root, "projects", importedId.ToString("D"))));
    }

    [PostgreSqlFact]
    public async Task ConversationsGetLockedWorktreesTheRootSourceResolvesThemAndSnapshotsRecordOnlyChanges()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("coding-snapshot");
        var agent = await CreateAgentAsync(harness.Client);
        var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
        var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
        Assert.Equal("present", branch.WorktreeState);
        Assert.StartsWith("harness/fix-the-parser-", branch.BranchName);
        var binding = (await harness.Store.FindCodingConversationAsync(conversation, Token))!;
        Assert.Equal(new CodingRootBinding(project, conversation, CodingMode.Build), binding);
        var resolver = harness.Factory.Services.GetRequiredService<ExecutionRootResolver>();
        var root = await resolver.ResolveAsync(agent, conversation, Token);
        Assert.Equal(ExecutionRootKind.Worktree, root.Kind);
        _ = resolver.Prepare(root);
        var baseCheckpoint = Assert.Single(await harness.Store.ListCheckpointsAsync(conversation, 10, null, Token));
        Assert.Equal(CodingCheckpointKind.Base, baseCheckpoint.Kind);

        var worktree = harness.Service.Worktree(branch);
        var run = Guid.NewGuid();
        Assert.Null(await harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 3, Token));
        await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "parser.c"), "int parse(void);\n", Token);
        await File.WriteAllBytesAsync(Path.Combine(worktree.ServerPath, "dump.bin"), new byte[GitEngine.LargeFileBytes + 10], Token);
        // Concurrent requests for the same completed state coalesce into one capture.
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 3, Token)));
        var snapshots = (await harness.Store.ListCheckpointsAsync(conversation, 10, null, Token))
            .Where(checkpoint => checkpoint.Kind == CodingCheckpointKind.Snapshot).ToArray();
        var snapshot = Assert.Single(snapshots);
        Assert.All(concurrent.Where(result => result is not null), result => Assert.Equal(snapshot.Id, result!.Id));
        Assert.Equal(GitEngine.SnapshotRef(conversation, run, 1), snapshot.RefName);
        Assert.Equal(3, snapshot.RunSequence);
        Assert.Equal(["dump.bin"], snapshot.OmittedFiles);
        Assert.Equal(baseCheckpoint.CommitSha, await GitAsync(harness, worktree.Root, "rev-parse", snapshot.CommitSha + "^"));
        Assert.Equal(branch.BaseCommit, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
        var diagnostics = await harness.Store.ListOpenDiagnosticsAsync(project, conversation, 10, Token);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Kind == "large_files_omitted");
        Assert.Null(await harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 4, Token));

        // A project with live conversations is not deleted around their settled deletion.
        using (var refused = await harness.Client.DeleteAsync($"/api/projects/{project}", Token))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        // The binding survives conversation deletion until maintenance removes the worktree.
        using (var delete = await harness.Client.DeleteAsync($"/api/conversations/{conversation}", Token))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(CodingMode.Build, (await harness.Store.FindCodingConversationAsync(conversation, Token))!.Mode);
        var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
        var projectRoot = ExecRootDescriptor.Project(agent, project);
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        Assert.Equal(1, await maintenance.ReconcileAsync(project, projectRoot, now, Token));
        Assert.Null(await harness.Store.FindCodingConversationAsync(conversation, Token));
        Assert.False(Directory.Exists(worktree.ServerPath));
        var archived = await harness.Service.Engine.ResolveAsync(projectRoot, GitEngine.ArchiveRef(conversation), Token);
        Assert.Equal(branch.BaseCommit, archived);
        Assert.Null(await harness.Service.Engine.ResolveAsync(projectRoot, $"refs/heads/{branch.BranchName}", Token));

        // Retention keeps every ref for 30 days after abandonment, then deletes them.
        Assert.Equal(0, await maintenance.RetainAsync(project, projectRoot, now.AddDays(29), Token));
        Assert.Equal(1, await maintenance.RetainAsync(project, projectRoot, now.AddDays(31), Token));
        Assert.Empty(await harness.Service.Engine.ListRefsAsync(projectRoot, "refs/harness/", Token));
        Assert.All(await harness.Store.ListCheckpointsAsync(conversation, 10, null, Token), checkpoint => Assert.True(checkpoint.RefDeleted));
        using (var deleted = await harness.Client.DeleteAsync($"/api/projects/{project}", Token))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(Directory.Exists(harness.Service.ProjectPath(project)));
    }

    [PostgreSqlFact]
    public async Task TurnCommitsRewindsAcrossThemAndRedoRestoresFilesAndBranch()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("coding-rewind");
        var agent = await CreateAgentAsync(harness.Client, "Ada");
        var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
        var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
        var worktree = harness.Service.Worktree(branch);
        var file = Path.Combine(worktree.ServerPath, "notes.txt");

        var first = await AdmitTurnAsync(harness, conversation, "Write the first notes\nwith details");
        await File.WriteAllTextAsync(file, "one\n", Token);
        var group = await harness.Service.SnapshotAsync(worktree, harness.Owner.Id, first, 2, Token);
        Assert.NotNull(group);
        var turn1 = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, first, Token))!;
        await FinishRunAsync(harness, first);
        Assert.Equal(CodingCheckpointKind.Turn, turn1.Kind);
        Assert.Equal("Ada: Write the first notes", await GitAsync(harness, worktree.Root, "log", "-1", "--format=%s"));
        Assert.Equal($"Ada <agent-{agent:D}@harness.local>", await GitAsync(harness, worktree.Root, "log", "-1", "--format=%an <%ae>"));
        Assert.Equal("Harness <harness@harness.local>", await GitAsync(harness, worktree.Root, "log", "-1", "--format=%cn <%ce>"));
        Assert.Contains($"Harness-Checkpoint: {turn1.Id:D}", await GitAsync(harness, worktree.Root, "log", "-1", "--format=%B"));
        var (status, _) = await harness.Service.Engine.StatusAsync(worktree.Root, 10, Token);
        Assert.Empty(status);

        var second = await AdmitTurnAsync(harness, conversation, "Extend the notes");
        await File.WriteAllTextAsync(file, "one\ntwo\n", Token);
        await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "extra.txt"), "extra\n", Token);
        var turn2 = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, second, Token))!;
        await FinishRunAsync(harness, second);
        Assert.Null(await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, second, Token));
        await File.WriteAllTextAsync(file, "uncommitted\n", Token);

        // Rewind to the first tool-group checkpoint: crosses both turn commits.
        using (var invalid = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                   new { checkpointId = group!.Id, scope = "everything" }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                   new { checkpointId = group.Id, scope = "files_and_conversation" }, Token))
        {
            Assert.Equal(HttpStatusCode.OK, rewound.StatusCode);
            var body = await Json(rewound);
            Assert.Equal(branch.BaseCommit, body.GetProperty("branchResetTo").GetString());
            Assert.Equal(2, body.GetProperty("restoredFiles").GetInt32());
        }
        Assert.Equal("one\n", await File.ReadAllTextAsync(file, Token));
        Assert.False(File.Exists(Path.Combine(worktree.ServerPath, "extra.txt")));
        Assert.Equal(branch.BaseCommit, await harness.Service.Engine.HeadAsync(worktree.Root, Token));

        // Turn admission sees the pending conversation rewind (and would mask from here).
        await using (var connection = new NpgsqlConnection(harness.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            var pending = (await harness.Store.FindPendingAsync(connection, transaction, conversation, Token))!;
            Assert.Equal(first, pending.TargetRunId);
            Assert.Equal(2, pending.VisibleThroughRunSequence);
            await transaction.RollbackAsync(Token);
        }

        using (var redo = await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token))
            Assert.Equal(HttpStatusCode.OK, redo.StatusCode);
        Assert.Equal("uncommitted\n", await File.ReadAllTextAsync(file, Token));
        Assert.Equal("extra\n", await File.ReadAllTextAsync(Path.Combine(worktree.ServerPath, "extra.txt"), Token));
        Assert.Equal(turn2.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
        using (var again = await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        // A files-and-conversation rewind is applied by the next admission, which settles it.
        using (var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                   new { checkpointId = turn1.Id, scope = "files_and_conversation" }, Token))
            Assert.Equal(HttpStatusCode.OK, rewound.StatusCode);
        await using (var connection = new NpgsqlConnection(harness.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            var pending = (await harness.Store.FindPendingAsync(connection, transaction, conversation, Token))!;
            Assert.Equal(first, pending.TargetRunId);
            Assert.Null(pending.VisibleThroughRunSequence);
            await harness.Store.MarkAppliedAsync(connection, transaction, pending.RewindId, second, Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Store.MarkAppliedAsync(connection, transaction, pending.RewindId, second, Token));
        }
        Assert.Equal(turn1.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));

        // /undo targets the turn commit before the newest one.
        var undo = await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
        Assert.Equal(turn1.Id, undo.Checkpoint.Id);
        Assert.Equal("files_and_conversation", undo.Rewind.Scope);

        // Refused while a turn is active; the admission applied the pending rewind.
        await AdmitTurnAsync(harness, conversation, "Busy");
        await using (var connection = new NpgsqlConnection(harness.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var state = new NpgsqlCommand(
                "SELECT state FROM coding_rewinds WHERE id = @id; SELECT transcript_hidden_by FROM runs WHERE id = @second;", connection);
            state.Parameters.AddWithValue("id", undo.Rewind.Id);
            state.Parameters.AddWithValue("second", second);
            await using var reader = await state.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal("applied", reader.GetString(0));
            await reader.NextResultAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(undo.Rewind.Id, reader.GetGuid(0));
        }
        using (var busy = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                   new { checkpointId = turn1.Id, scope = "files" }, Token))
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        using (var mode = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "plan" }, Token))
            Assert.Equal(HttpStatusCode.Conflict, mode.StatusCode);
        _ = project;
    }

    [PostgreSqlFact]
    public async Task EditingATurnRestoresItsStartingFilesHidesItAndAdmitsTheEditAtomically()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("coding-edit");
        var agent = await CreateAgentAsync(harness.Client, "Ada");
        var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
        var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
        var worktree = harness.Service.Worktree(branch);
        var file = Path.Combine(worktree.ServerPath, "notes.txt");
        var extra = Path.Combine(worktree.ServerPath, "extra.txt");

        var first = await AdmitTurnAsync(harness, conversation, "Write the notes");
        await File.WriteAllTextAsync(file, "one\n", Token);
        var turn1 = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, first, Token))!;
        await FinishRunAsync(harness, first);
        // A turn without changes records no checkpoint; it must not hide the turn before it.
        var quiet = await AdmitTurnAsync(harness, conversation, "Only explain the notes");
        await FinishRunAsync(harness, quiet);
        var second = await AdmitTurnAsync(harness, conversation, "Extend the notes");
        await File.WriteAllTextAsync(file, "one\ntwo\n", Token);
        await File.WriteAllTextAsync(extra, "extra\n", Token);
        var turn2 = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, second, Token))!;
        await FinishRunAsync(harness, second);

        async Task<(HttpStatusCode Status, JsonElement Body)> EditAsync(Guid run, string content, string? requestId = null)
        {
            using var response = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/edit-turn",
                new { runId = run, content, requestId }, Token);
            return (response.StatusCode, await Json(response));
        }
        async Task<object?> ScalarAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(harness.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            return await command.ExecuteScalarAsync(Token);
        }
        async Task SetProviderEnabledAsync(bool enabled)
        {
            await using var connection = new NpgsqlConnection(harness.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(
                "UPDATE providers SET enabled=@enabled WHERE id=(SELECT provider_id FROM conversations WHERE id=@conversation)", connection);
            command.Parameters.AddWithValue("enabled", enabled);
            command.Parameters.AddWithValue("conversation", conversation);
            await command.ExecuteNonQueryAsync(Token);
        }

        // A refused admission puts files and branch back and leaves no rewind (or safety ref).
        await SetProviderEnabledAsync(false);
        Assert.Equal(HttpStatusCode.Conflict, (await EditAsync(second, "Extend the notes differently", "edit-second")).Status);
        Assert.Equal("one\ntwo\n", await File.ReadAllTextAsync(file, Token));
        Assert.Equal("extra\n", await File.ReadAllTextAsync(extra, Token));
        Assert.Equal(turn2.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM coding_rewinds WHERE conversation_id=@conversation"));
        Assert.Equal("", await GitAsync(harness, worktree.Root, "for-each-ref", "refs/harness/safety/"));
        await SetProviderEnabledAsync(true);

        var (status, body) = await EditAsync(second, "Extend the notes differently", "edit-second");
        Assert.Equal(HttpStatusCode.Accepted, status);
        var edited = body.GetProperty("run").GetProperty("id").GetGuid();
        Assert.Equal(2, body.GetProperty("restoredFiles").GetInt32());
        Assert.Equal(turn1.Sequence, body.GetProperty("checkpointSequence").GetInt32());
        Assert.Equal("one\n", await File.ReadAllTextAsync(file, Token));
        Assert.False(File.Exists(extra));
        Assert.Equal(turn1.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
        Assert.Equal($"applied|true|{second:D}|{edited:D}", await ScalarAsync("""
            SELECT state || '|' || hides_target::text || '|' || target_run_id || '|' || applied_run_id
            FROM coding_rewinds WHERE conversation_id=@conversation;
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT count(*) FROM runs WHERE conversation_id=@conversation AND transcript_hidden_by IS NOT NULL
              AND id='{second:D}'
            """));
        Assert.Equal(0L, await ScalarAsync($"""
            SELECT count(*) FROM runs WHERE conversation_id=@conversation AND transcript_hidden_by IS NOT NULL
              AND id IN ('{first:D}', '{quiet:D}', '{edited:D}')
            """));

        // A retry returns the same turn without rewinding again; editing is refused while it is queued.
        var (replayed, replay) = await EditAsync(second, "Extend the notes differently", "edit-second");
        Assert.Equal(HttpStatusCode.Accepted, replayed);
        Assert.Equal(edited, replay.GetProperty("run").GetProperty("id").GetGuid());
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM coding_rewinds WHERE conversation_id=@conversation"));
        Assert.Equal(HttpStatusCode.Conflict, (await EditAsync(first, "Busy")).Status);
        await FinishRunAsync(harness, edited);

        // Editing the first turn returns the files to the branch creation.
        Assert.Equal(HttpStatusCode.Accepted, (await EditAsync(first, "Write different notes")).Status);
        Assert.False(File.Exists(file));
        Assert.Equal(branch.BaseCommit, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
        Assert.Equal(4L, await ScalarAsync("SELECT count(*) FROM runs WHERE conversation_id=@conversation AND transcript_hidden_by IS NOT NULL"));
    }

    [PostgreSqlFact]
    public async Task ModeChangesAreRevisionedValidatedAndVisibleToTheRootSourceAndStateStream()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("coding-mode");
        var agent = await CreateAgentAsync(harness.Client);
        var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
        using (var invalid = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "review" }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var plan = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "plan", revision = 1 }, Token))
        {
            Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
            Assert.Equal(2, (await Json(plan)).GetProperty("revision").GetInt64());
        }
        using (var stale = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "build", revision = 1 }, Token))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(CodingMode.Plan, (await harness.Store.FindCodingConversationAsync(conversation, Token))!.Mode);
        var resolver = harness.Factory.Services.GetRequiredService<ExecutionRootResolver>();
        var root = await resolver.ResolveAsync(agent, conversation, Token);
        Assert.Equal(ExecRootDescriptor.PlanMode, root.Descriptor.Mode);

        using var state = await harness.Client.GetAsync($"/api/conversations/{conversation}/coding", Token);
        var body = await Json(state);
        Assert.Equal("plan", body.GetProperty("conversation").GetProperty("mode").GetString());
        Assert.Equal(0, body.GetProperty("git").GetProperty("ahead").GetInt32());
        Assert.Empty(body.GetProperty("git").GetProperty("invariantViolations").EnumerateArray());
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var snapshot = (await CodingStateSnapshot.ReadAsync(connection, transaction, harness.Owner.Id, conversation, Token))!;
        Assert.Equal("plan", snapshot.Mode);
        Assert.Equal(1, snapshot.CheckpointCount);
        Assert.Null(await CodingStateSnapshot.ReadAsync(connection, transaction, Guid.NewGuid(), conversation, Token));

        // The overlay reaches prompt assembly and the coding catalogue.
        var overlay = (await CodingOverlay.LoadAsync(connection, transaction, conversation, Token))!;
        Assert.False(overlay.Child);
        Assert.True(await CodingStore.IsCodingConversationAsync(harness.ConnectionString, conversation, Token));
        Assert.Contains(GitTools.SyncName, (await ConversationToolCatalog.ResolveAsync(false, harness.ConnectionString,
            harness.Owner.Id, conversation, Token)).Select(tool => tool.Name));
    }

    [PostgreSqlFact]
    public async Task IdleWorktreesHaveRebuildableIgnoredDirectoriesReclaimedAndStorageIsMeasured()
    {
        SkipWithoutGit();
        await using var harness = await StartAsync("coding-reclaim");
        var agent = await CreateAgentAsync(harness.Client);
        var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
        var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
        var worktree = harness.Service.Worktree(branch).ServerPath;
        await File.WriteAllTextAsync(Path.Combine(worktree, ".gitignore"), "node_modules/\n", Token);
        Directory.CreateDirectory(Path.Combine(worktree, "node_modules", "left-pad"));
        await File.WriteAllBytesAsync(Path.Combine(worktree, "node_modules", "left-pad", "index.js"), new byte[64 * 1024], Token);
        var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
        var measured = await maintenance.MeasureAsync(project, harness.Clock.GetUtcNow().UtcDateTime, Token);
        Assert.Equal(1, measured.Worktrees);
        Assert.True(measured.DependencyBytes >= 64 * 1024);
        Assert.True(measured.HistoryBytes > 0);

        var now = harness.Clock.GetUtcNow().UtcDateTime;
        Assert.Equal(0, await maintenance.ReclaimAsync(project, now.AddDays(13), Token));
        Assert.True(Directory.Exists(Path.Combine(worktree, "node_modules")));
        Assert.Equal(1, await maintenance.ReclaimAsync(project, now.AddDays(15), Token));
        Assert.False(Directory.Exists(Path.Combine(worktree, "node_modules")));
        Assert.True(File.Exists(Path.Combine(worktree, ".gitignore")));
        Assert.Equal(0, await maintenance.ReclaimAsync(project, now.AddDays(16), Token));

        // The lease loop runs due tasks and records their results.
        await using (var connection = new NpgsqlConnection(harness.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var due = new NpgsqlCommand("UPDATE coding_maintenance SET due_at = @now WHERE project_id = @project", connection);
            due.Parameters.AddWithValue("now", now.AddMinutes(-1));
            due.Parameters.AddWithValue("project", project);
            await due.ExecuteNonQueryAsync(Token);
        }
        var ran = 0;
        while (ran < 50 && await maintenance.RunOneAsync(Token)) ran++;
        Assert.True(ran >= 5);
        using var storage = await harness.Client.GetAsync($"/api/projects/{project}/storage", Token);
        var body = await Json(storage);
        Assert.True(body.GetProperty("measurement").GetProperty("historyBytes").GetInt64() > 0);
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("disk").ValueKind);
    }
}
