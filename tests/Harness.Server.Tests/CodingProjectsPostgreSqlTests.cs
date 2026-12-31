using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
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
public sealed partial class CodingProjectsPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Harness : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal string OwnerRoot => Path.Combine(Root, WorkspaceSettings.UsersDirectory, Owner.Id.ToString("D"));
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
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{prefix}-{Guid.NewGuid():N}", "Coding fixture"));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-coding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var clock = new ControlledClock(DateTimeOffset.UtcNow);
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(root))));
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

    private static async Task<JsonElement> GetJsonAsync(Harness harness, string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await harness.Client.GetAsync(path, Token);
        Assert.True(expected == response.StatusCode, $"GET {path}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Token)}");
        return await Json(response);
    }

    private static async Task<CodingStateSnapshot.State> SnapshotAsync(Harness harness, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        return (await CodingStateSnapshot.ReadAsync(connection, transaction, harness.Owner.Id, conversation, Token))!;
    }

    private static async Task<Guid> InsertPendingQuestionAsync(Harness harness, Guid agent, Guid conversation, string arguments)
    {
        var run = Guid.NewGuid();
        var execution = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, execution_scope_id, status)
            VALUES (@run, @owner, @conversation, (SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'),
                'succeeded');
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content, command, status, exit_code,
                requested_at, completed_at)
            VALUES (@execution, @owner, @agent, @conversation, @run, 1, 1, 'pending-question', @turn, 'ask_user', @arguments,
                '{"status":"awaiting_user"}', 'ask_user', 'succeeded', 0, clock_timestamp() - interval '1 second', clock_timestamp());
            INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
            VALUES (@conversation, @owner, @run, @execution);
            """, connection);
        insert.Parameters.AddWithValue("run", run);
        insert.Parameters.AddWithValue("owner", harness.Owner.Id);
        insert.Parameters.AddWithValue("agent", agent);
        insert.Parameters.AddWithValue("conversation", conversation);
        insert.Parameters.AddWithValue("execution", execution);
        insert.Parameters.AddWithValue("turn", Guid.NewGuid());
        insert.Parameters.AddWithValue("arguments", arguments);
        await insert.ExecuteNonQueryAsync(Token);
        return execution;
    }

    private static async Task<Guid> CreateChatAsync(Harness harness, Guid agent, string title)
    {
        using var response = await harness.Client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title }, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetGuid();
    }

    /// <summary>A finished run of the conversation that made these tool calls; returns the tool executions' IDs.</summary>
    private static async Task<Guid[]> InsertToolCallsAsync(Harness harness, Guid agent, Guid conversation, params (string Tool, object Arguments)[] calls)
    {
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        var run = Guid.NewGuid();
        var ids = calls.Select(_ => Guid.NewGuid()).ToArray();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, execution_scope_id, status, completed_at)
            VALUES (@run, @owner, @conversation, (SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'),
                'succeeded', clock_timestamp());
            """, connection))
        {
            insert.Parameters.AddWithValue("run", run);
            insert.Parameters.AddWithValue("owner", harness.Owner.Id);
            insert.Parameters.AddWithValue("conversation", conversation);
            await insert.ExecuteNonQueryAsync(Token);
        }
        for (var index = 0; index < calls.Length; index++)
        {
            var arguments = JsonSerializer.Serialize(calls[index].Arguments);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                    provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content, command, status, exit_code,
                    started_at, completed_at)
                VALUES (@id, @owner, @agent, @conversation, @run, @sequence, @sequence, @call, gen_random_uuid(), @tool, @arguments, 'Done',
                    @command, 'succeeded', 0, clock_timestamp(), clock_timestamp());
                """, connection);
            insert.Parameters.AddWithValue("id", ids[index]);
            insert.Parameters.AddWithValue("owner", harness.Owner.Id);
            insert.Parameters.AddWithValue("agent", agent);
            insert.Parameters.AddWithValue("conversation", conversation);
            insert.Parameters.AddWithValue("run", run);
            insert.Parameters.AddWithValue("sequence", index + 1);
            insert.Parameters.AddWithValue("call", $"call-{index}");
            insert.Parameters.AddWithValue("tool", calls[index].Tool);
            insert.Parameters.AddWithValue("arguments", arguments);
            insert.Parameters.AddWithValue("command", calls[index].Tool == "exec"
                ? JsonDocument.Parse(arguments).RootElement.GetProperty("command").GetString()! : calls[index].Tool);
            await insert.ExecuteNonQueryAsync(Token);
        }
        return ids;
    }

    /// <summary>A subagent of the conversation <paramref name="parent"/>, itself a subagent when <paramref name="parentMember"/> names it.</summary>
    private static async Task<(Guid Member, Guid Conversation)> InsertMemberAsync(Harness harness, Guid agent, Guid team, Guid parent,
        Guid? parentMember = null)
    {
        var (member, conversation) = (Guid.NewGuid(), Guid.NewGuid());
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, '[Subagent] Child');
            INSERT INTO team_members (id, owner_user_id, team_conversation_id, parent_conversation_id, parent_member_id, depth, conversation_id, handle, title)
                VALUES (@member, @owner, @team, @parent, @parent_member, @depth, @conversation, 'task-' || @depth, 'Child');
            """, connection);
        insert.Parameters.AddWithValue("member", member);
        insert.Parameters.AddWithValue("conversation", conversation);
        insert.Parameters.AddWithValue("owner", harness.Owner.Id);
        insert.Parameters.AddWithValue("agent", agent);
        insert.Parameters.AddWithValue("team", team);
        insert.Parameters.AddWithValue("parent", parent);
        insert.Parameters.Add(new NpgsqlParameter("parent_member", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)parentMember ?? DBNull.Value });
        insert.Parameters.AddWithValue("depth", (short)(parentMember is null ? 1 : 2));
        await insert.ExecuteNonQueryAsync(Token);
        return (member, conversation);
    }

    private static async Task ExecuteAsync(Harness harness, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task WriteAsync(string root, string path, string content)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, content, Token);
    }

    private static async Task<CodingOverlayContext?> OverlayAsync(Harness harness, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        return await CodingOverlay.LoadAsync(connection, null, conversation, null, Token);
    }

    /// <summary>A project made from one conversation of a chat agent (docs/coding.md "From one conversation").</summary>
    public sealed class ProjectFromConversationCases
    {
        [PostgreSqlFact]
        public async Task AChatMovesIntoANewProjectWithItsFilesAttachmentsAndLogsAndLeavesTheWorkspaceAsItWas()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat");
            var agent = await CreateAgentAsync(harness.Client);
            var chat = await CreateChatAsync(harness, agent, "Site rebuild");
            var other = await CreateChatAsync(harness, agent, "Another project");
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            foreach (var (path, content) in new[] { ("site/index.html", "<h1>one</h1>\n"), ("site/css/a.css", "a{}\n"), ("deploy.py", "print(1)\n"),
                         ("other/app.py", "print(2)\n"), ("untouched.md", "x\n") })
                await WriteAsync(workspace, path, content);
            using var upload = new MultipartFormDataContent();
            using var bytes = new ByteArrayContent("the brief\n"u8.ToArray());
            bytes.Headers.ContentType = new("text/plain");
            upload.Add(bytes, "file", "brief.txt");
            using var staged = await harness.Client.PostAsync($"/api/conversations/{chat}/attachments", upload, Token);
            Assert.Equal(HttpStatusCode.Created, staged.StatusCode);
            var attachment = await Json(staged);
            var attachmentId = attachment.GetProperty("id").GetGuid();
            var inbox = attachment.GetProperty("workspacePath").GetString()!;
            Assert.StartsWith("inbox/", inbox);
            Guid first;
            using (var turn = await harness.Client.PostAsJsonAsync($"/api/conversations/{chat}/turns", new { content = "Rebuild the site", attachmentIds = new[] { attachmentId } }, Token))
                first = (await Json(turn)).GetProperty("run").GetProperty("id").GetGuid();
            await FinishRunAsync(harness, first);
            var calls = await InsertToolCallsAsync(harness, agent, chat, ("file_create", new { path = "site/index.html", content = "\"path\": \"other/app.py\"" }),
                ("file_edit", new { path = $"/workspaces/{agent:D}/site/css/a.css" }), ("exec", new { command = "python3 deploy.py --check" }),
                ("file_read", new { path = "other/app.py" }));
            var others = await InsertToolCallsAsync(harness, agent, other, ("file_create", new { path = "other/app.py" }), ("exec", new { command = "cat deploy.py" }));
            var job = Guid.NewGuid();
            foreach (var path in new[] { $".harness/exec-output/{calls[2]:N}/stdout.log", $".harness/exec-output/{others[1]:N}/stdout.log",
                         $".harness/exec-jobs/{chat:D}/{job:D}/stdout.log", $".harness/exec-jobs/{other:D}/{job:D}/stdout.log",
                         $".harness/mcp-output/{calls[3]:N}/result.json", $".harness/device-output/{calls[3]:N}/screen.png",
                         $".harness/device-output/{others[1]:N}/screen.png" })
                await WriteAsync(workspace, path, path);

            // Proposed: what this conversation changed, and what its commands ran; not what it only read of another's.
            var sources = await GetJsonAsync(harness, $"/api/conversations/{chat}/project-sources");
            Assert.Equal(JsonValueKind.Null, sources.GetProperty("refusal").ValueKind);
            Assert.Equal(["site directory 2 0 True", "deploy.py file 0 0 True", "other directory 0 1 False",
                    ".gitignore file 0 0 False", "untouched.md file 0 0 False"],
                sources.GetProperty("entries").EnumerateArray().Select(entry => string.Join(' ', entry.GetProperty("path").GetString(),
                    entry.GetProperty("kind").GetString(), entry.GetProperty("changedFiles").GetInt32(),
                    entry.GetProperty("otherConversations").GetInt32(), entry.GetProperty("suggested").GetBoolean())));

            using var response = await harness.Client.PostAsJsonAsync("/api/projects",
                new { name = "Site", defaultAgentId = agent, import = new { conversationId = chat, paths = new[] { "site", "deploy.py" } } }, Token);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
            var created = await Json(response);
            Assert.Equal(JsonValueKind.Null, created.GetProperty("worktreeError").ValueKind);
            Assert.Equal(chat, created.GetProperty("conversation").GetProperty("conversationId").GetGuid());
            Assert.Equal(3, created.GetProperty("import").GetProperty("files").GetInt64());
            var project = created.GetProperty("project").GetProperty("id").GetGuid();
            Assert.Equal(["deploy.py", "site/css/a.css", "site/index.html"], (await GitAsync(harness,
                ExecRootDescriptor.Project(harness.Owner.Id, agent, project), "ls-tree", "-r", "--name-only", "refs/heads/main")).Split('\n'));

            // The conversation keeps its ID and turns, and is the project's; the agent's other chat is untouched.
            var listed = (await GetJsonAsync(harness, $"/api/conversations?ids={chat},{other}")).GetProperty("conversations").EnumerateArray()
                .ToDictionary(item => item.GetProperty("id").GetGuid(), item => item.GetProperty("projectId"));
            Assert.Equal(project, listed[chat].GetGuid());
            Assert.Equal(JsonValueKind.Null, listed[other].ValueKind);
            Assert.Contains((await GetJsonAsync(harness, $"/api/conversations/{chat}/runs")).EnumerateArray(), run => run.GetProperty("id").GetGuid() == first);

            // Its attachment and logs are in the worktree, where the transcript's paths and links now lead; the rest stayed.
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, chat, Token))!;
            Assert.Equal("present", branch.WorktreeState);
            var worktree = harness.Service.Worktree(branch);
            Assert.Equal("the brief\n", await File.ReadAllTextAsync(Path.Combine(worktree.ServerPath, ".harness", inbox), Token));
            using (var content = await harness.Client.GetAsync($"/api/attachments/{attachmentId}/content", Token))
                Assert.Equal("the brief\n", await content.Content.ReadAsStringAsync(Token));
            foreach (var (path, moved) in new[] { ($".harness/exec-output/{calls[2]:N}/stdout.log", true), ($".harness/exec-output/{others[1]:N}/stdout.log", false),
                         ($".harness/exec-jobs/{chat:D}/{job:D}/stdout.log", true), ($".harness/exec-jobs/{other:D}/{job:D}/stdout.log", false),
                         ($".harness/mcp-output/{calls[3]:N}/result.json", true), ($".harness/device-output/{calls[3]:N}/screen.png", true),
                         ($".harness/device-output/{others[1]:N}/screen.png", false), (inbox, true) })
            {
                Assert.Equal(!moved, File.Exists(Path.Combine(workspace, path)));
                if (path != inbox) Assert.Equal(moved, File.Exists(Path.Combine(worktree.ServerPath, path)));
            }
            Assert.All(["site/index.html", "site/css/a.css", "deploy.py", "other/app.py"], path => Assert.True(File.Exists(Path.Combine(workspace, path))));
            Assert.Empty((await harness.Service.Engine.StatusAsync(worktree.Root, 10, Token)).Item1);
            Assert.Equal(new ChatOrigin($"/workspaces/{agent:D}", null), (await OverlayAsync(harness, chat))!.MovedFrom);

            // An attempt that stopped with the copy written but not yet named by its row, and a log only half copied, is repeated.
            var log = $".harness/exec-jobs/{chat:D}/{job:D}/stdout.log";
            await WriteAsync(workspace, inbox, "the brief\n");
            await WriteAsync(workspace, log, "whole");
            await WriteAsync(worktree.ServerPath, log, "half");
            await ExecuteAsync(harness, """
                UPDATE message_attachments SET workspace_relative_path = @inbox WHERE id = @attachment;
                UPDATE coding_conversations SET chat_files_carried_at = NULL WHERE conversation_id = @conversation;
                UPDATE project_branches SET worktree_state = 'pending' WHERE conversation_id = @conversation;
                """, ("inbox", inbox), ("attachment", attachmentId), ("conversation", chat));
            Assert.Equal("present", (await harness.Service.EnsureWorktreeAsync((await harness.Store.GetBranchAsync(harness.Owner.Id, chat, Token))!, Token)).WorktreeState);
            Assert.Equal(("the brief\n", "whole"), (await File.ReadAllTextAsync(Path.Combine(worktree.ServerPath, ".harness", inbox), Token),
                await File.ReadAllTextAsync(Path.Combine(worktree.ServerPath, log), Token)));
            Assert.All([inbox, log], path => Assert.False(File.Exists(Path.Combine(workspace, path))));

            // It works on as a coding conversation; editing a turn from before the move returns the files to the import.
            var next = await AdmitTurnAsync(harness, chat, "Change the title");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "site", "index.html"), "<h1>two</h1>\n", Token);
            Assert.NotNull(await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, next, Token));
            await FinishRunAsync(harness, next);
            using (var edited = await harness.Client.PostAsJsonAsync($"/api/conversations/{chat}/edit-turn", new { runId = first, content = "Rebuild it differently" }, Token))
                Assert.True(edited.StatusCode == HttpStatusCode.Accepted, await edited.Content.ReadAsStringAsync(Token));
            Assert.Equal("<h1>one</h1>\n", await File.ReadAllTextAsync(Path.Combine(worktree.ServerPath, "site", "index.html"), Token));

            using var again = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Again", import = new { conversationId = chat, paths = Array.Empty<string>() } }, Token);
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }

        // A chat and its branch name the same attachment, saved output and command log: the first to move copies them, the last takes them.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AChatAndItsBranchBothKeepTheirFilesWhenEachMoves(bool branchFirst)
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-branch");
            var agent = await CreateAgentAsync(harness.Client);
            var chat = await CreateChatAsync(harness, agent, "Site rebuild");
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            using var upload = new MultipartFormDataContent();
            using var bytes = new ByteArrayContent("the brief\n"u8.ToArray());
            bytes.Headers.ContentType = new("text/plain");
            upload.Add(bytes, "file", "brief.txt");
            using var staged = await harness.Client.PostAsync($"/api/conversations/{chat}/attachments", upload, Token);
            var attachment = await Json(staged);
            var inbox = attachment.GetProperty("workspacePath").GetString()!;
            using (var turn = await harness.Client.PostAsJsonAsync($"/api/conversations/{chat}/turns",
                       new { content = "Rebuild the site", attachmentIds = new[] { attachment.GetProperty("id").GetGuid() } }, Token))
                await FinishRunAsync(harness, (await Json(turn)).GetProperty("run").GetProperty("id").GetGuid());
            var call = Assert.Single(await InsertToolCallsAsync(harness, agent, chat, ("exec", new { command = "make" })));
            string[] saved = [$".harness/exec-output/{call:N}/stdout.log", $".harness/exec-jobs/{chat:D}/{Guid.NewGuid():D}/stdout.log"];
            foreach (var path in saved) await WriteAsync(workspace, path, path);
            await FinishRunAsync(harness, await AdmitTurnAsync(harness, chat, "Deploy it"));
            var point = (await GetJsonAsync(harness, $"/api/conversations/{chat}/messages")).EnumerateArray().Last().GetProperty("id").GetGuid();
            using var branched = await harness.Client.PostAsJsonAsync($"/api/conversations/{chat}/branch", new { messageId = point }, Token);
            Assert.True(branched.StatusCode == HttpStatusCode.Created, await branched.Content.ReadAsStringAsync(Token));
            var branch = (await Json(branched)).GetProperty("conversation").GetProperty("id").GetGuid();

            Guid[] order = branchFirst ? [branch, chat] : [chat, branch];
            foreach (var conversation in order)
            {
                using var moved = await harness.Client.PostAsJsonAsync("/api/projects",
                    new { name = $"Site {conversation:N}", import = new { conversationId = conversation, paths = Array.Empty<string>() } }, Token);
                Assert.True(moved.StatusCode == HttpStatusCode.Created, await moved.Content.ReadAsStringAsync(Token));
                Assert.Equal(JsonValueKind.Null, (await Json(moved)).GetProperty("worktreeError").ValueKind);
                var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!).ServerPath;
                Assert.Equal("the brief\n", await File.ReadAllTextAsync(Path.Combine(worktree, ".harness", inbox), Token));
                foreach (var path in saved) Assert.Equal(path, await File.ReadAllTextAsync(Path.Combine(worktree, path), Token));
                if (conversation == order[0]) Assert.All([inbox, .. saved], path => Assert.True(File.Exists(Path.Combine(workspace, path)), path));
            }
            // Nothing in the workspace names the attachment any more. Saved outputs stay there: the other chat's transcript still names them.
            Assert.False(File.Exists(Path.Combine(workspace, inbox)));
        }

        [PostgreSqlFact]
        public async Task AChosenFolderBecomesTheRootAndAChatWithoutFilesMovesToo()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-root");
            var agent = await CreateAgentAsync(harness.Client);
            var (chat, empty) = (await CreateChatAsync(harness, agent, "Rooted"), await CreateChatAsync(harness, agent, "Only talk"));
            // An agent that never used a tool has no workspace yet.
            var none = await GetJsonAsync(harness, $"/api/conversations/{empty}/project-sources");
            Assert.Equal((0, false), (none.GetProperty("entries").GetArrayLength(), none.GetProperty("truncated").GetBoolean()));
            using (var talk = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Talk", import = new { conversationId = empty, paths = Array.Empty<string>() } }, Token))
            {
                Assert.True(talk.StatusCode == HttpStatusCode.Created, await talk.Content.ReadAsStringAsync(Token));
                var body = await Json(talk);
                Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (body.GetProperty("import").ValueKind, body.GetProperty("worktreeError").ValueKind));
                Assert.Equal(empty, body.GetProperty("conversation").GetProperty("conversationId").GetGuid());
            }

            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            await WriteAsync(workspace, "projects/site/index.html", "one\n");
            await WriteAsync(workspace, "projects/site/.gitignore", "*.log\n");
            await WriteAsync(workspace, "projects/site/debug.log", "x\n");
            using var response = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Site", import = new { conversationId = chat, path = "projects/site/" } }, Token);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, chat, Token))!;
            Assert.Equal([".gitignore", "index.html"], (await GitAsync(harness, harness.Service.Worktree(branch).Root, "ls-files")).Split('\n'));
            Assert.Equal(new ChatOrigin($"/workspaces/{agent:D}", "projects/site"), (await OverlayAsync(harness, chat))!.MovedFrom);
        }

        [PostgreSqlFact]
        public async Task AMoveIsRefusedWithoutAProjectWhileTheChatWorksOrBelongsElsewhere()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-refused");
            var agent = await CreateAgentAsync(harness.Client);
            var second = await CreateAgentAsync(harness.Client, "Second");
            var chat = await CreateChatAsync(harness, agent, "Busy");
            await WriteAsync(Path.Combine(harness.OwnerRoot, agent.ToString("D")), "app/main.c", "x\n");

            async Task RefusedAsync(HttpStatusCode expected, object import, string? message = null)
            {
                using var refused = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Refused", import }, Token);
                var body = await refused.Content.ReadAsStringAsync(Token);
                Assert.True(expected == refused.StatusCode, body);
                if (message is not null) Assert.Contains(message, body);
                Assert.Empty((await GetJsonAsync(harness, "/api/projects")).EnumerateArray());
            }
            await RefusedAsync(HttpStatusCode.BadRequest, new { conversationId = chat }, "import.paths or import.path");
            await RefusedAsync(HttpStatusCode.BadRequest, new { conversationId = chat, path = "app", paths = new[] { "app" } }, "not both");
            await RefusedAsync(HttpStatusCode.BadRequest, new { conversationId = chat, paths = new[] { "../app" } });
            await RefusedAsync(HttpStatusCode.BadRequest, new { conversationId = chat, paths = new[] { "gone" } }, "no longer in the agent workspace");
            await RefusedAsync(HttpStatusCode.BadRequest, new { conversationId = chat, agentId = second, paths = new[] { "app" } });
            await RefusedAsync(HttpStatusCode.NotFound, new { conversationId = Guid.NewGuid(), paths = new[] { "app" } });
            await GetJsonAsync(harness, $"/api/conversations/{Guid.NewGuid()}/project-sources", HttpStatusCode.NotFound);

            var run = await AdmitTurnAsync(harness, chat, "Work");
            await RefusedAsync(HttpStatusCode.Conflict, new { conversationId = chat, paths = new[] { "app" } }, "still working");
            Assert.Contains("still working", (await GetJsonAsync(harness, $"/api/conversations/{chat}/project-sources")).GetProperty("refusal").GetString());
            await FinishRunAsync(harness, run);

            // A turn between the copy and the move: its changes may be missing from the copy.
            var movable = await ProjectFromConversation.RequireMovableAsync(harness.Store, harness.Owner.Id, chat, Token);
            await FinishRunAsync(harness, await AdmitTurnAsync(harness, chat, "Change a file meanwhile"));
            await using (var ownerDb = await harness.Store.BeginAsync(harness.Owner.Id, Token))
            {
                var failure = await Assert.ThrowsAsync<CodingConflictException>(() => ProjectFromConversation.MoveAsync(ownerDb.Connection,
                    ownerDb.Transaction, harness.Owner.Id, Guid.NewGuid(), movable, null, Token));
                Assert.Contains("new turn while its files were copied", failure.Message);
            }

            // A voice satellite only talks to a private chat, so its conversation cannot become a project's.
            await ExecuteAsync(harness, """
                INSERT INTO esphome_voice_devices (id, owner_user_id, name, host, port, agent_id, conversation_id,
                    enabled, disabled_tools, active_memory, active_memory_summarize, stop_phrases, encryption_key, revision)
                VALUES (gen_random_uuid(), @owner, 'Kitchen', '192.0.2.10', 6053, @agent, @conversation,
                    TRUE, '{}', FALSE, 'agent', '{stop}', decode('00','hex'), gen_random_uuid());
                """, ("owner", harness.Owner.Id), ("agent", agent), ("conversation", chat));
            await RefusedAsync(HttpStatusCode.Conflict, new { conversationId = chat, paths = new[] { "app" } }, "voice satellite");
            await ExecuteAsync(harness, "DELETE FROM esphome_voice_devices WHERE conversation_id = @conversation;", ("conversation", chat));

            // A subagent's conversation moves only with its parent, whose worktree it then shares.
            var (member, child) = await InsertMemberAsync(harness, agent, chat, chat);
            await RefusedAsync(HttpStatusCode.Conflict, new { conversationId = child, paths = new[] { "app" } }, "Choose that one");
            await InsertToolCallsAsync(harness, agent, child, ("file_edit", new { path = "app/main.c" }));
            Assert.True((await GetJsonAsync(harness, $"/api/conversations/{chat}/project-sources")).GetProperty("entries")[0].GetProperty("suggested").GetBoolean());
            using var moved = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Moved", import = new { conversationId = chat, path = "app" } }, Token);
            Assert.True(moved.StatusCode == HttpStatusCode.Created, await moved.Content.ReadAsStringAsync(Token));
            var roots = harness.Factory.Services.GetRequiredService<ExecutionRootResolver>();
            Assert.Equal((await roots.ResolveAsync(harness.Owner.Id, agent, chat, Token)).ServerPath,
                (await roots.ResolveAsync(harness.Owner.Id, agent, child, Token)).ServerPath);
            // The earlier subagent's own transcript names the agent workspace too; a later one's never does.
            var origin = new ChatOrigin($"/workspaces/{agent:D}", "app");
            Assert.Equal((origin, origin), ((await OverlayAsync(harness, chat))!.MovedFrom, (await OverlayAsync(harness, child))!.MovedFrom));
            Assert.Null((await OverlayAsync(harness, (await InsertMemberAsync(harness, agent, chat, child, member)).Conversation))!.MovedFrom);
        }

        // Both judge the conversation after waiting for its row, which the move holds until it commits.
        [PostgreSqlFact]
        public async Task AnUploadAndAVoiceSatelliteThatWaitedForAMoveAreRefused()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-race");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, _) = await ProjectWithConversationAsync(harness, agent);
            var (uploadedTo, spokenTo) = (await CreateChatAsync(harness, agent, "Uploaded to"), await CreateChatAsync(harness, agent, "Spoken to"));
            var voice = new EsphomeVoiceStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = harness.ConnectionString,
                ["VoiceDevices:AllowedNetworks"] = "192.168.241.201/32"
            }).Build(), new CredentialProtector(new byte[32]));
            using var upload = new MultipartFormDataContent { { new ByteArrayContent("late\n"u8.ToArray()), "file", "late.txt" } };
            Task<HttpResponseMessage> uploading;
            Task<EsphomeVoiceRegistration?> pairing;
            await using (var ownerDb = await harness.Store.BeginAsync(harness.Owner.Id, Token))
            {
                foreach (var chat in new[] { uploadedTo, spokenTo })
                    await ProjectFromConversation.MoveAsync(ownerDb.Connection, ownerDb.Transaction, harness.Owner.Id, project,
                        await ProjectFromConversation.RequireMovableAsync(harness.Store, harness.Owner.Id, chat, Token), null, Token);
                uploading = harness.Client.PostAsync($"/api/conversations/{uploadedTo}/attachments", upload, Token);
                pairing = voice.SaveAsync(harness.Owner.Id, Guid.NewGuid(), new("Echo", "192.168.241.201", 6053, agent, spokenTo, true, [], false, "agent", ["stop"]),
                    Enumerable.Range(1, 32).Select(value => (byte)value).ToArray(), create: true, null, Token);
                await using var monitor = new NpgsqlConnection(harness.ConnectionString);
                await monitor.OpenAsync(Token);
                await using var waiting = new NpgsqlCommand("SELECT count(*) = 2 FROM pg_stat_activity WHERE @holder = ANY(pg_blocking_pids(pid));", monitor);
                waiting.Parameters.AddWithValue("holder", ownerDb.Connection.ProcessID);
                for (var attempt = 0; await waiting.ExecuteScalarAsync(Token) is not true; attempt++)
                {
                    Assert.True(attempt < 1000, "The upload and the pairing do not wait for the move.");
                    await Task.Delay(10, Token);
                }
                await ownerDb.CommitAsync(Token);
            }
            using (var refused = await uploading) Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal(400, (await Assert.ThrowsAsync<EsphomeVoiceSaveException>(() => pairing)).StatusCode);
        }

        [PostgreSqlFact]
        public async Task TheProposalCountsOtherConversationsByTeamAndOnlyTheirWorkInTheAgentWorkspace()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-evidence");
            var agent = await CreateAgentAsync(harness.Client);
            var chat = await CreateChatAsync(harness, agent, "Mine");
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            foreach (var path in new[] { "coded/a.c", "theirs/b.c", "moved/c.c", "worktree/d.c" }) await WriteAsync(workspace, path, "x\n");
            await InsertToolCallsAsync(harness, agent, chat, ("exec", new { command = "ls coded theirs moved worktree" }));

            // A coding conversation's shared subagent works in that conversation's worktree.
            var (_, coding) = await ProjectWithConversationAsync(harness, agent);
            await InsertToolCallsAsync(harness, agent, (await InsertMemberAsync(harness, agent, coding, coding)).Conversation, ("file_edit", new { path = "coded/a.c" }));
            // Two subagents of one chat, one below the other, are one other conversation.
            var other = await CreateChatAsync(harness, agent, "Theirs");
            var (member, first) = await InsertMemberAsync(harness, agent, other, other);
            foreach (var conversation in new[] { first, (await InsertMemberAsync(harness, agent, other, first, member)).Conversation })
                await InsertToolCallsAsync(harness, agent, conversation, ("file_edit", new { path = "theirs/b.c" }));
            // A chat that moved earlier worked here until then, and in its worktree since.
            var earlier = await CreateChatAsync(harness, agent, "Moved earlier");
            await InsertToolCallsAsync(harness, agent, earlier, ("file_edit", new { path = "moved/c.c" }));
            using (var moved = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Earlier", import = new { conversationId = earlier, paths = new[] { "moved" } } }, Token))
                Assert.True(moved.StatusCode == HttpStatusCode.Created, await moved.Content.ReadAsStringAsync(Token));
            await InsertToolCallsAsync(harness, agent, earlier, ("file_edit", new { path = "worktree/d.c" }));

            Assert.Equal(["coded 0 True", "worktree 0 True", "moved 1 False", "theirs 1 False"],
                (await GetJsonAsync(harness, $"/api/conversations/{chat}/project-sources")).GetProperty("entries").EnumerateArray()
                    .Where(entry => entry.GetProperty("kind").GetString() == "directory")
                    .Select(entry => $"{entry.GetProperty("path").GetString()} {entry.GetProperty("otherConversations").GetInt32()} {entry.GetProperty("suggested").GetBoolean()}"));
        }

        // A device has files of its own, which can have the names of the agent workspace's.
        [PostgreSqlFact]
        public async Task TheProposalLeavesOutCallsThatRanOnADevice()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-device");
            var agent = await CreateAgentAsync(harness.Client);
            var (chat, other) = (await CreateChatAsync(harness, agent, "Mine"), await CreateChatAsync(harness, agent, "Theirs"));
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            foreach (var path in new[] { "edited/a.c", "listed/b.c", "here/c.c", "defaulted/d.c" }) await WriteAsync(workspace, path, "x\n");
            await InsertToolCallsAsync(harness, agent, chat, ("file_edit", new { node = "dev-01", path = "edited/a.c" }),
                ("exec", new { command = "ls listed", node = "dev-01" }), ("file_edit", new { node = "Harness", path = "here/c.c" }));
            await InsertToolCallsAsync(harness, agent, other, ("file_edit", new { path = "here/c.c", node = "dev-01" }));
            // A conversation set to a device runs there without naming it, and here only when it says so.
            var device = Guid.NewGuid();
            var calls = await InsertToolCallsAsync(harness, agent, chat, ("file_edit", new { path = "defaulted/d.c" }), ("exec", new { command = "cat here/c.c", node = "harness" }));
            await ExecuteAsync(harness, """
                INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at)
                VALUES (@device, @owner, 'active', 'dev-01', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp());
                UPDATE runs SET default_node_id = @device, node_scope = 'any_device' WHERE id = (SELECT run_id FROM tool_executions WHERE id = @call);
                """, ("device", device), ("owner", harness.Owner.Id), ("call", calls[0]));

            Assert.Equal(["here 1 True 0 True", "defaulted 0 False 0 False", "edited 0 False 0 False", "listed 0 False 0 False"],
                (await GetJsonAsync(harness, $"/api/conversations/{chat}/project-sources")).GetProperty("entries").EnumerateArray()
                    .Select(entry => $"{entry.GetProperty("path").GetString()} {entry.GetProperty("changedFiles").GetInt32()} {entry.GetProperty("mentioned").GetBoolean()} "
                        + $"{entry.GetProperty("otherConversations").GetInt32()} {entry.GetProperty("suggested").GetBoolean()}"));
        }

        [PostgreSqlFact]
        public async Task OnlyNamesThatCanBeChosenAreOffered()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-names");
            var agent = await CreateAgentAsync(harness.Client);
            var chat = await CreateChatAsync(harness, agent, "Names");
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            foreach (var path in new[] { "a file.txt", " leading.txt", "back\\slash.txt", "tab\t.txt", "ünï.txt" }) await WriteAsync(workspace, path, "x\n");
            var offered = (await GetJsonAsync(harness, $"/api/conversations/{chat}/project-sources")).GetProperty("entries").EnumerateArray()
                .Select(entry => entry.GetProperty("path").GetString()!).ToArray();
            using var response = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Names", import = new { conversationId = chat, paths = offered } }, Token);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
            Assert.Equal(["a file.txt", "ünï.txt"], offered);
        }

        // A capture stays due wherever it lies: before the move's copy, and in the workspace a project on a share leaves it in.
        [PostgreSqlFact]
        public async Task ADeviceCaptureOfAMovedConversationExpiresInTheAgentWorkspaceToo()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-from-chat-capture");
            var agent = await CreateAgentAsync(harness.Client);
            var chat = await CreateChatAsync(harness, agent, "Captured");
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
            var capture = (await InsertToolCallsAsync(harness, agent, chat, ("desktop_view", new { node = "dev-01" })))[0];
            var path = $".harness/device-output/{capture:N}/screen.png";
            using (var moved = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "Captured", import = new { conversationId = chat, paths = Array.Empty<string>() } }, Token))
                Assert.True(moved.StatusCode == HttpStatusCode.Created, await moved.Content.ReadAsStringAsync(Token));
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, chat, Token))!);
            foreach (var root in new[] { workspace, worktree.ServerPath }) await WriteAsync(root, path, "PRIVATE");
            await ExecuteAsync(harness, """
                INSERT INTO companion_device_outputs (tool_execution_id, owner_user_id, agent_id, conversation_id, created_at)
                VALUES (@capture, @owner, @agent, @conversation, clock_timestamp() - interval '400 days');
                """, ("capture", capture), ("owner", harness.Owner.Id), ("agent", agent), ("conversation", chat));

            var services = harness.Factory.Services;
            await new MediaRetentionService(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<WorkspaceSettings>(),
                services.GetRequiredService<ExecutionRootResolver>(), services.GetRequiredService<DatabaseInitializationReadiness>(), TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaRetentionService>.Instance).SweepAsync(Token);

            Assert.All([workspace, worktree.ServerPath], root => Assert.False(File.Exists(Path.Combine(root, path))));
        }
    }

    /// <summary>One of CodingProjectsPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CodingProjectsCases1
    {
        // A project without a provider of its own takes the person's Chat preference, as a chat conversation does. When
        // that provider cannot serve conversations the create is refused with the fix, before any branch is made; a project
        // that names its provider is unaffected.
        [PostgreSqlFact]
        public async Task AProjectConversationOnAnUnusablePersonalChatPreferenceIsRefusedAtCreate()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-unusable-default");
            var agent = await CreateAgentAsync(harness.Client);
            static object Provider(string name, bool enabled) => new
            {
                name,
                type = "llama.cpp",
                model = "some-model",
                requestTimeoutSeconds = 120,
                enabled,
                displayOrder = 99,
                configuration = new { baseUrl = "https://preferred.invalid", useFor = "conversations" }
            };
            object Preferred(bool enabled) => Provider("Preferred", enabled);
            async Task<Guid> ProviderAsync(string name)
            {
                using var created = await harness.Client.PostAsJsonAsync("/api/providers", Provider(name, true), Token);
                Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Token));
                return (await Json(created)).GetProperty("id").GetGuid();
            }
            var preferred = await ProviderAsync("Preferred");
            var other = await ProviderAsync("Other");
            using (var prefer = await harness.Client.PutAsync($"/api/providers/default-chat/{preferred}", null, Token))
                Assert.Equal(HttpStatusCode.NoContent, prefer.StatusCode);
            using (var disable = await harness.Client.PutAsJsonAsync($"/api/providers/{preferred}", Preferred(false), Token))
                Assert.True(disable.StatusCode == HttpStatusCode.NoContent, await disable.Content.ReadAsStringAsync(Token));

            async Task<Guid> ProjectAsync(Guid? provider)
            {
                using var created = await harness.Client.PostAsJsonAsync("/api/projects",
                    new { name = "Demo " + Guid.NewGuid().ToString("N")[..6], defaultAgentId = agent, defaultProviderId = provider }, Token);
                Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Token));
                return (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
            }
            var inheriting = await ProjectAsync(null);
            using (var refused = await harness.Client.PostAsJsonAsync($"/api/projects/{inheriting}/conversations", new { title = "Fix the parser" }, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                var body = await Json(refused);
                Assert.Equal("Your default provider Preferred is disabled. Choose another under Account → Providers.", body.GetProperty("error").GetString());
                Assert.Equal("default_provider_unusable", body.GetProperty("code").GetString());
            }
            Assert.Empty((await harness.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{inheriting}/conversations", Token))!);

            var pinned = await ProjectAsync(other);
            using (var created = await harness.Client.PostAsJsonAsync($"/api/projects/{pinned}/conversations", new { title = "Fix the parser" }, Token))
                Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Token));
        }

        [PostgreSqlFact]
        public async Task AProjectDirectoryLeftByAFailedDeletionIsSweptAtStart()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-orphan");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, _) = await ProjectWithConversationAsync(harness, agent);
            var projectPath = harness.Service.ProjectPath(harness.Owner.Id, project);
            Assert.True(Directory.Exists(projectPath));
            // A deletion that committed its rows but could not remove the directory leaves this behind.
            var orphan = Guid.NewGuid();
            var orphanPath = harness.Service.ProjectPath(harness.Owner.Id, orphan);
            Directory.CreateDirectory(Path.Combine(orphanPath, "repo.git", "objects"));
            await File.WriteAllTextAsync(Path.Combine(orphanPath, "repo.git", "objects", "pack"), "left behind", Token);
            File.SetAttributes(Path.Combine(orphanPath, "repo.git", "objects", "pack"), FileAttributes.ReadOnly);
            // Names that are not project ids are not the sweep's.
            var foreign = Path.Combine(Path.GetDirectoryName(projectPath)!, "not-a-project");
            Directory.CreateDirectory(foreign);

            Assert.Equal(1, await harness.Service.RemoveOrphanedProjectDirectoriesAsync(Token));
            Assert.False(Directory.Exists(orphanPath));
            Assert.True(Directory.Exists(projectPath));
            Assert.True(Directory.Exists(foreign));
            Assert.Equal(0, await harness.Service.RemoveOrphanedProjectDirectoriesAsync(Token));
        }

        [PostgreSqlFact]
        public async Task ProjectsAreCreatedEmptyOrImportedByCopyWithValidationAndSeededRules()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-create");
            var agent = await CreateAgentAsync(harness.Client);

            foreach (var invalid in new object[]
                     {
                         new { name = "" }, new { name = "x", defaultBranch = "../main" }, new { name = "x", defaultBranch = "a.lock" }, new { name = "x", defaultBranch = "harness" },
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
                Assert.True(File.Exists(Path.Combine(harness.OwnerRoot, "projects", id.ToString("D"), "repo.git", "HEAD")));
                Assert.Equal(GitEngine.RepositoryExclude, await File.ReadAllTextAsync(
                    Path.Combine(harness.OwnerRoot, "projects", id.ToString("D"), "repo.git", "info", "exclude"), Token));
                using var rules = await harness.Client.GetAsync("/api/rules", Token);
                Assert.Contains((await Json(rules)).GetProperty("rules").EnumerateArray(),
                    rule => rule.GetProperty("scope").GetString() == "project" && rule.GetProperty("projectId").GetGuid() == id);
            }
            using (var duplicate = await harness.Client.PostAsJsonAsync("/api/projects", new { name = "empty" }, Token))
                Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

            // Import copies the subtree: links are recreated literally, nested repositories and runtime
            // directories are skipped, and a link on the source path is refused.
            var workspace = Path.Combine(harness.OwnerRoot, agent.ToString("D"));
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
            // A dependency tree the default excludes keep out of every commit is not copied (it only spent the bounds);
            // one a .gitignore beside it includes again (vendored) is.
            Directory.CreateDirectory(Path.Combine(workspace, "app", "node_modules", "dep"));
            Directory.CreateDirectory(Path.Combine(workspace, "app", "vendor", "node_modules"));
            await File.WriteAllTextAsync(Path.Combine(workspace, "app", "node_modules", "dep", "index.js"), "x\n", Token);
            await File.WriteAllTextAsync(Path.Combine(workspace, "app", "vendor", ".gitignore"), "!node_modules/\n", Token);
            await File.WriteAllTextAsync(Path.Combine(workspace, "app", "vendor", "node_modules", "keep.js"), "x\n", Token);
            // The re-include also holds below the .gitignore's directory.
            Directory.CreateDirectory(Path.Combine(workspace, "app", "vendor", "deep", "node_modules"));
            await File.WriteAllTextAsync(Path.Combine(workspace, "app", "vendor", "deep", "node_modules", "nested.js"), "x\n", Token);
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
            var root = ExecRootDescriptor.Project(harness.Owner.Id, agent, importedId);
            var files = await GitAsync(harness, root, "ls-tree", "-r", "--name-only", "refs/heads/main");
            Assert.Equal([".harness/commands/review.md", "link", "src/main.c", "vendor/.gitignore", "vendor/deep/node_modules/nested.js", "vendor/node_modules/keep.js"], files.Split('\n'));
            Assert.Equal(5, importBody.GetProperty("import").GetProperty("files").GetInt64());
            Assert.Equal(3, importBody.GetProperty("import").GetProperty("skippedRuntime").GetInt64());
            Assert.Equal("120000", (await GitAsync(harness, root, "ls-tree", "refs/heads/main", "link")).Split(' ')[0]);
            Assert.Equal("../../outside/secret", await GitAsync(harness, root, "cat-file", "blob", "refs/heads/main:link"));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(harness.OwnerRoot, "projects", importedId.ToString("D"), "worktrees")));

            // The file browser reads the default branch.
            using var listing = await harness.Client.GetAsync($"/api/projects/{importedId}/files?path=src", Token);
            Assert.Equal("main.c", (await Json(listing)).GetProperty("entries")[0].GetProperty("name").GetString());
            using var file = await harness.Client.GetAsync($"/api/projects/{importedId}/file?path=src/main.c", Token);
            Assert.StartsWith("int main", (await Json(file)).GetProperty("content").GetString());
            using var escape = await harness.Client.GetAsync($"/api/projects/{importedId}/file?path=../x", Token);
            Assert.Equal(HttpStatusCode.BadRequest, escape.StatusCode);

            using (var delete = await harness.Client.DeleteAsync($"/api/projects/{importedId}", Token))
                Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            Assert.False(Directory.Exists(Path.Combine(harness.OwnerRoot, "projects", importedId.ToString("D"))));
        }

        [PostgreSqlFact]
        public async Task ImportRefusesAnotherOwnersAgentWorkspace()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-import-owner");
            _ = await CreateAgentAsync(harness.Client);
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(harness.ConnectionString,
                $"coding-import-other-{Guid.NewGuid():N}", "Other owner"));
            try
            {
                var foreign = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(harness.ConnectionString))
                {
                    await connection.OpenAsync(Token);
                    await using var seed = new NpgsqlCommand(
                        "INSERT INTO agents(id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Foreign', 'x');", connection);
                    seed.Parameters.AddWithValue("agent", foreign);
                    seed.Parameters.AddWithValue("owner", other.Id);
                    await seed.ExecuteNonQueryAsync(Token);
                }
                var workspace = Path.Combine(harness.Root, "users", other.Id.ToString("D"), foreign.ToString("D"), "app");
                Directory.CreateDirectory(workspace);
                await File.WriteAllTextAsync(Path.Combine(workspace, "secret.txt"), "another owner's data\n", Token);

                using var refused = await harness.Client.PostAsJsonAsync("/api/projects",
                    new { name = "Stolen", import = new { agentId = foreign, path = "app" } }, Token);
                Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
                using var listing = await harness.Client.GetAsync("/api/projects", Token);
                Assert.Empty((await Json(listing)).EnumerateArray());
                var projects = Path.Combine(harness.OwnerRoot, "projects");
                Assert.False(Directory.Exists(projects) && Directory.EnumerateFileSystemEntries(projects).Any());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(harness.ConnectionString, other.Id);
            }
        }

        // Every coding route answers another owner's project, conversation or terminal as absent and changes nothing (A-F11).
        [PostgreSqlFact]
        public async Task EveryCodingRouteTreatsAnotherOwnersProjectAndConversationAsAbsent()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-cross-owner");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            using var before = await harness.Client.GetAsync($"/api/projects/{project}", Token);
            var shown = await before.Content.ReadAsStringAsync(Token);
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(harness.ConnectionString,
                $"coding-cross-other-{Guid.NewGuid():N}", "Other owner"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(harness.ConnectionString, other, harness.Root, services =>
                {
                    services.RemoveAll<IOwnerRuntimes>();
                    services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(harness.Root))));
                });
                using var client = factory.CreateClient();
                // Terminals answer only after recovery, as CodingTerminalsPostgreSqlTests sets it up.
                var readiness = factory.Services.GetRequiredService<ServerRecoveryReadiness>();
                readiness.MarkRunsRecovered();
                readiness.MarkJobsRecovered();
                await factory.Services.GetRequiredService<CodingTerminalService>().RecoverAsync(Token);
                var unknown = Guid.NewGuid();
                (HttpMethod Method, string Path, object? Body)[] requests =
                [
                    (HttpMethod.Get, $"/api/projects/{project}", null),
                    (HttpMethod.Put, $"/api/projects/{project}", new { revision = 1, name = "Taken" }),
                    (HttpMethod.Put, $"/api/projects/{project}/default-branch", new { revision = 1, name = "trunk" }),
                    (HttpMethod.Get, $"/api/projects/{project}/conversations", null),
                    (HttpMethod.Post, $"/api/projects/{project}/conversations", new { title = "Mine now", agentId = agent }),
                    (HttpMethod.Get, $"/api/projects/{project}/files", null),
                    (HttpMethod.Get, $"/api/projects/{project}/file?path=README.md", null),
                    (HttpMethod.Get, $"/api/projects/{project}/storage", null),
                    (HttpMethod.Get, $"/api/conversations/{conversation}/coding", null),
                    (HttpMethod.Put, $"/api/conversations/{conversation}/coding/mode", new { mode = "plan", revision = 1 }),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/coding/sync", new { }),
                    (HttpMethod.Get, $"/api/conversations/{conversation}/checkpoints", null),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/checkpoints", new { label = "Mine now" }),
                    (HttpMethod.Get, $"/api/conversations/{conversation}/checkpoints/{unknown}/diff", null),
                    (HttpMethod.Get, $"/api/conversations/{conversation}/diff", null),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/rewind", new { checkpointId = unknown, scope = "files" }),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/rewind/redo", new { }),
                    (HttpMethod.Get, $"/api/conversations/{conversation}/project-diagnostics", null),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/project-diagnostics/analyze", new { }),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/terminals", new { }),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/terminals/{unknown}/input", new { data = Convert.ToBase64String("ls\n"u8.ToArray()) }),
                    (HttpMethod.Post, $"/api/conversations/{conversation}/terminals/{unknown}/resize", new { columns = 80, rows = 24 }),
                    (HttpMethod.Delete, $"/api/conversations/{conversation}/terminals/{unknown}", null),
                    (HttpMethod.Delete, $"/api/projects/{project}", null),
                ];
                foreach (var (method, path, body) in requests)
                {
                    using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
                    using var response = await client.SendAsync(request, Token);
                    var text = await response.Content.ReadAsStringAsync(Token);
                    Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path}: {(int)response.StatusCode} {text}");
                    Assert.DoesNotContain("Fix the parser", text, StringComparison.Ordinal);
                    // Every 404 carries the error envelope and says what was not found.
                    using var envelope = JsonDocument.Parse(text);
                    var error = envelope.RootElement.GetProperty("error").GetString();
                    Assert.False(string.IsNullOrWhiteSpace(error), $"{method} {path}: {text}");
                    if (method == HttpMethod.Get && path.EndsWith($"/api/projects/{project}", StringComparison.Ordinal)
                        || path.EndsWith("/conversations", StringComparison.Ordinal) || path.EndsWith("/storage", StringComparison.Ordinal))
                        Assert.Equal("The project was not found.", error);
                    if (method == HttpMethod.Get && (path.EndsWith("/coding", StringComparison.Ordinal)
                            || path.EndsWith("/checkpoints", StringComparison.Ordinal) || path.EndsWith("/project-diagnostics", StringComparison.Ordinal)))
                        Assert.Equal("The coding conversation was not found.", error);
                }
                using var listing = await client.GetAsync("/api/projects", Token);
                Assert.Empty((await Json(listing)).EnumerateArray());
                // The terminal list is the caller's own live terminals for that id (in memory), so it is empty, not absent.
                using var terminals = await client.GetAsync($"/api/conversations/{conversation}/terminals", Token);
                Assert.Equal(HttpStatusCode.OK, terminals.StatusCode);
                Assert.Empty((await Json(terminals)).EnumerateArray());
                // The owner's project is exactly as it was.
                using var after = await harness.Client.GetAsync($"/api/projects/{project}", Token);
                Assert.Equal(HttpStatusCode.OK, after.StatusCode);
                Assert.Equal(shown, await after.Content.ReadAsStringAsync(Token));
                using var conversations = await harness.Client.GetAsync($"/api/projects/{project}/conversations", Token);
                Assert.Single((await Json(conversations)).EnumerateArray());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(harness.ConnectionString, other.Id);
            }
        }

        // AC36, spec 13.2: the rail and the branch view are re-read constantly, so a stopped environment is not started for them.
        [PostgreSqlFact]
        public async Task TheProjectRailAndBranchViewNeverStartAStoppedEnvironment()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-passive");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var owners = (TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>();
            var attempts = owners.AcquireAttempts;
            owners.Stopped = true;
            using var rail = await harness.Client.GetAsync($"/api/projects/{project}/conversations", Token);
            Assert.Equal(System.Net.HttpStatusCode.OK, rail.StatusCode);
            Assert.Single(JsonDocument.Parse(await rail.Content.ReadAsStringAsync(Token)).RootElement.EnumerateArray());
            using var view = await harness.Client.GetAsync($"/api/conversations/{conversation}/coding", Token);
            Assert.Equal(System.Net.HttpStatusCode.OK, view.StatusCode);
            using var state = JsonDocument.Parse(await view.Content.ReadAsStringAsync(Token));
            Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("git").ValueKind);
            Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("gitError").ValueKind);
            Assert.Equal(attempts, owners.AcquireAttempts);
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
            var binding = (await harness.Store.FindCodingConversationAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Equal(new CodingRootBinding(project, conversation, CodingMode.Build), binding);
            var resolver = harness.Factory.Services.GetRequiredService<ExecutionRootResolver>();
            var root = await resolver.ResolveAsync(harness.Owner.Id, agent, conversation, Token);
            Assert.Equal(ExecutionRootKind.Worktree, root.Kind);
            _ = resolver.Prepare(root);
            // A project created before the default excludes gets them before its next run captures anything.
            var exclude = Path.Combine(harness.Service.ProjectPath(harness.Owner.Id, project), "repo.git", "info", "exclude");
            await File.WriteAllTextAsync(exclude, "# Harness runtime directories (not project content)\n/.home/\n", Token);
            await harness.Factory.Services.GetRequiredService<CodingRunHooks>().EnsureWorktreeAsync(harness.Owner.Id, root, Token);
            Assert.Equal(GitEngine.RepositoryExclude, await File.ReadAllTextAsync(exclude, Token));
            var baseCheckpoint = Assert.Single(await harness.Store.ListCheckpointsAsync(harness.Owner.Id, conversation, 10, null, Token));
            Assert.Equal(CodingCheckpointKind.Base, baseCheckpoint.Kind);

            var worktree = harness.Service.Worktree(branch);
            var run = Guid.NewGuid();
            Assert.Null(await harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 3, Token));
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "parser.c"), "int parse(void);\n", Token);
            await File.WriteAllBytesAsync(Path.Combine(worktree.ServerPath, "dump.bin"), new byte[GitEngine.LargeFileBytes + 10], Token);
            Directory.CreateDirectory(Path.Combine(worktree.ServerPath, "__pycache__"));
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "__pycache__", "parser.cpython-312.pyc"), "bytecode", Token);
            // Concurrent requests for the same completed state coalesce into one capture.
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
                harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 3, Token)));
            var snapshots = (await harness.Store.ListCheckpointsAsync(harness.Owner.Id, conversation, 10, null, Token))
                .Where(checkpoint => checkpoint.Kind == CodingCheckpointKind.Snapshot).ToArray();
            var snapshot = Assert.Single(snapshots);
            Assert.All(concurrent.Where(result => result is not null), result => Assert.Equal(snapshot.Id, result!.Id));
            Assert.Equal(GitEngine.SnapshotRef(conversation, run, 1), snapshot.RefName);
            Assert.Equal(3, snapshot.RunSequence);
            Assert.Equal(["dump.bin"], snapshot.OmittedFiles);
            Assert.Equal("parser.c", await GitAsync(harness, worktree.Root, "ls-tree", "-r", "--name-only", snapshot.CommitSha));
            Assert.Equal(baseCheckpoint.CommitSha, await GitAsync(harness, worktree.Root, "rev-parse", snapshot.CommitSha + "^"));
            Assert.Equal(branch.BaseCommit, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
            var diagnostics = await harness.Store.ListOpenDiagnosticsAsync(harness.Owner.Id, project, conversation, 10, Token);
            Assert.Contains(diagnostics, diagnostic => diagnostic.Kind == "large_files_omitted");
            Assert.Null(await harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 4, Token));

            // A project with live conversations is not deleted around their settled deletion.
            using (var refused = await harness.Client.DeleteAsync($"/api/projects/{project}", Token))
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

            // The binding survives conversation deletion until maintenance removes the worktree.
            using (var delete = await harness.Client.DeleteAsync($"/api/conversations/{conversation}", Token))
                Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            Assert.Equal(CodingMode.Build, (await harness.Store.FindCodingConversationAsync(harness.Owner.Id, conversation, Token))!.Mode);
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            var projectRoot = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            var now = harness.Clock.GetUtcNow().UtcDateTime;
            // The worktree's project-check scratch goes with it; another worktree's stays.
            var checkCaches = Path.Combine(harness.Service.ProjectPath(harness.Owner.Id, project), ExecutionRootLayout.CachesDirectory, LanguageProjectCheckRunner.CacheDirectory);
            var otherCache = Path.Combine(checkCaches, Guid.NewGuid().ToString("D"), "rust.clippy");
            Directory.CreateDirectory(Path.Combine(checkCaches, conversation.ToString("D"), "rust.clippy", "target"));
            await File.WriteAllTextAsync(Path.Combine(checkCaches, conversation.ToString("D"), "rust.clippy.used"), "", Token);
            Directory.CreateDirectory(otherCache);
            Assert.Equal(1, await maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.Null(await harness.Store.FindCodingConversationAsync(harness.Owner.Id, conversation, Token));
            Assert.False(Directory.Exists(worktree.ServerPath));
            Assert.False(Directory.Exists(Path.Combine(checkCaches, conversation.ToString("D"))));
            Assert.True(Directory.Exists(otherCache));
            // The archive holds the branch with the worktree's uncommitted files on top (without what snapshots omit).
            Assert.Equal(branch.BaseCommit, await harness.Service.Engine.ResolveAsync(projectRoot, GitEngine.ArchiveRef(conversation) + "^", Token));
            Assert.NotNull(await harness.Service.Engine.ResolveAsync(projectRoot, GitEngine.ArchiveRef(conversation) + ":parser.c", Token));
            Assert.Null(await harness.Service.Engine.ResolveAsync(projectRoot, $"refs/heads/{branch.BranchName}", Token));

            // Retention keeps every ref for 30 days after abandonment, then deletes them.
            Assert.Equal(0, await maintenance.RetainAsync(harness.Owner.Id, project, projectRoot, now.AddDays(29), Token));
            Assert.Equal(1, await maintenance.RetainAsync(harness.Owner.Id, project, projectRoot, now.AddDays(31), Token));
            Assert.Empty(await harness.Service.Engine.ListRefsAsync(projectRoot, "refs/harness/", Token));
            Assert.All(await harness.Store.ListCheckpointsAsync(harness.Owner.Id, conversation, 10, null, Token), checkpoint => Assert.True(checkpoint.RefDeleted));
            using (var deleted = await harness.Client.DeleteAsync($"/api/projects/{project}", Token))
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.False(Directory.Exists(harness.Service.ProjectPath(harness.Owner.Id, project)));
        }

        [PostgreSqlFact]
        public async Task RewindWaitsForTheLastTurnsSettlementAfterItsTerminalStatus()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-settling");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var first = await AdmitTurnAsync(harness, conversation, "Write notes");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "notes.txt"), "one\n", Token);
            var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, first, Token))!;
            await FinishRunAsync(harness, first);

            // The next turn is claimed (oldest first) and reaches its terminal status; its settlement
            // (turn commit) has not finished, as between RunWorker's status write and its cleanup.
            var second = await AdmitTurnAsync(harness, conversation, "Change notes");
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var oldest = new NpgsqlCommand(
                    "UPDATE runs SET created_at = clock_timestamp() - interval '30 years' WHERE id = @run;", connection);
                oldest.Parameters.AddWithValue("run", second);
                await oldest.ExecuteNonQueryAsync(Token);
            }
            var settlement = harness.Factory.Services.GetRequiredService<RunExecutionSettlement>();
            var execution = await settlement.ClaimAsync(harness.ConnectionString, () => { }, Token);
            try
            {
                Assert.Equal(second, Assert.IsType<RunExecutionSettlement.Execution>(execution).Claim.Id);
                await using (var connection = new NpgsqlConnection(harness.ConnectionString))
                {
                    await connection.OpenAsync(Token);
                    await using var done = new NpgsqlCommand(
                        "UPDATE runs SET status = 'succeeded', completed_at = clock_timestamp() WHERE id = @run;", connection);
                    done.Parameters.AddWithValue("run", second);
                    await done.ExecuteNonQueryAsync(Token);
                }
                using (var settling = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                           new { checkpointId = turn.Id, scope = "files" }, Token))
                {
                    Assert.Equal(HttpStatusCode.Conflict, settling.StatusCode);
                    var body = await Json(settling);
                    Assert.Contains("still settling", body.GetProperty("error").GetString());
                    // The code clients retry on (web: a few short retries before showing the refusal).
                    Assert.Equal("turn_settling", body.GetProperty("code").GetString());
                }
                using (var settling = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/edit-turn",
                           new { runId = first, content = "Write other notes", requestId = Guid.NewGuid().ToString() }, Token))
                {
                    Assert.Equal(HttpStatusCode.Conflict, settling.StatusCode);
                    Assert.Equal("turn_settling", (await Json(settling)).GetProperty("code").GetString());
                }
            }
            finally
            {
                execution?.Dispose();
            }
            using var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                new { checkpointId = turn.Id, scope = "files" }, Token);
            Assert.Equal(HttpStatusCode.OK, rewound.StatusCode);
        }

        [PostgreSqlFact]
        public async Task ARestoreThatCannotBeRecordedPutsFilesAndBranchBack()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-unrecorded");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var file = Path.Combine(worktree.ServerPath, "notes.txt");
            var baseCheckpoint = Assert.Single(await harness.Store.ListCheckpointsAsync(harness.Owner.Id, conversation, 10, null, Token));
            var run = await AdmitTurnAsync(harness, conversation, "Write notes");
            await File.WriteAllTextAsync(file, "one\n", Token);
            var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token))!;
            await FinishRunAsync(harness, run);
            await File.WriteAllTextAsync(file, "uncommitted\n", Token);

            // The rewind cannot be recorded (the claim it would settle is no longer held) after the files
            // were restored and the branch reset: both are put back to the safety point.
            await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.RestoreAsync(worktree, baseCheckpoint, null, "files",
                "user", Token, Guid.NewGuid()));
            Assert.Equal("uncommitted\n", await File.ReadAllTextAsync(file, Token));
            Assert.Equal(turn.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
            await using (var redoable = await harness.Store.ScopeAsync(harness.Owner.Id, Token))
                Assert.Null(await CodingStore.RedoableRewindAsync(redoable.Connection, redoable.Transaction, conversation, Token));
        }
    }

    /// <summary>One of CodingProjectsPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CodingProjectsCases2
    {
        [PostgreSqlFact]
        public async Task AKeptEditRewindStaysPendingEvenWhenTheRefusedAdmissionHadAppliedIt()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-edit-kept");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var file = Path.Combine(worktree.ServerPath, "notes.txt");
            var first = await AdmitTurnAsync(harness, conversation, "Write notes");
            await File.WriteAllTextAsync(file, "one\n", Token);
            var turn1 = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, first, Token))!;
            await FinishRunAsync(harness, first);
            var second = await AdmitTurnAsync(harness, conversation, "Extend notes");
            await File.WriteAllTextAsync(file, "one\ntwo\n", Token);
            await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, second, Token);
            await FinishRunAsync(harness, second);

            // The refused admission had already hidden runs (as admission applies a rewind before its
            // wake check), and the branch moved meanwhile, so the files cannot be put back.
            CodingEditClaim editClaim;
            await using (var claiming = await harness.Store.BeginAsync(harness.Owner.Id, Token))
            {
                editClaim = await harness.Service.ClaimEditTurnAsync(claiming.Connection, claiming.Transaction, harness.Owner.Id, conversation, second, Token);
                await claiming.CommitAsync(Token);
            }
            {
                var kept = await Assert.ThrowsAsync<CodingEditRestoreKeptException>(() => harness.Service.EditTurnAsync(
                    harness.Owner.Id, conversation, second, editClaim, async (connection, transaction) =>
                    {
                        await using (var hide = new NpgsqlCommand(
                                         "UPDATE runs SET transcript_hidden_by = gen_random_uuid() WHERE id = @run;", connection, transaction))
                        {
                            hide.Parameters.AddWithValue("run", second);
                            await hide.ExecuteNonQueryAsync(Token);
                        }
                        await harness.Service.Engine.MoveRefAsync(worktree.Root, $"refs/heads/{branch.BranchName}", branch.BaseCommit,
                            turn1.CommitSha, Token);
                        return new(ConversationTurnAdmissionStatus.WakePending);
                    }, Token));
                Assert.Contains("stays pending", kept.Message);
            }
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var state = new NpgsqlCommand("""
                    SELECT (SELECT transcript_hidden_by IS NULL FROM runs WHERE id = @run),
                           (SELECT count(*) FROM coding_rewinds WHERE conversation_id = @conversation AND state = 'pending');
                    """, connection);
                state.Parameters.AddWithValue("run", second);
                state.Parameters.AddWithValue("conversation", conversation);
                await using var reader = await state.ExecuteReaderAsync(Token);
                Assert.True(await reader.ReadAsync(Token));
                Assert.True(reader.GetBoolean(0));
                Assert.Equal(1L, reader.GetInt64(1));
            }
        }

        // A coding conversation whose worktree is still pending (a channel binding's new conversation,
        // or one whose creation failed) gets it on the first upload, as before a run, instead of a 500.
        [PostgreSqlFact]
        public async Task StagingAnUploadCreatesAPendingWorktreeFirst()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-stage-pending");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, _) = await ProjectWithConversationAsync(harness, agent);
            var main = (await harness.Store.GetProjectAsync(harness.Owner.Id, project, Token))!.MainCommit!;
            var conversation = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var bind = new NpgsqlCommand("""
                    INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Pending tree');
                    INSERT INTO project_branches(conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                    VALUES (@conversation, @project, @owner, @agent, @branch, @base, 'pending');
                    INSERT INTO coding_conversations(conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
                    """, connection);
                bind.Parameters.AddWithValue("conversation", conversation);
                bind.Parameters.AddWithValue("project", project);
                bind.Parameters.AddWithValue("owner", harness.Owner.Id);
                bind.Parameters.AddWithValue("agent", agent);
                bind.Parameters.AddWithValue("branch", CodingSchema.BranchName("Pending tree", conversation));
                bind.Parameters.AddWithValue("base", main);
                await bind.ExecuteNonQueryAsync(Token);
            }
            using var body = new MultipartFormDataContent();
            using var bytes = new ByteArrayContent("staged before the first run\n"u8.ToArray());
            bytes.Headers.ContentType = new("text/plain");
            body.Add(bytes, "file", "notes.txt");
            using var response = await harness.Client.PostAsync($"/api/conversations/{conversation}/attachments", body, Token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var path = (await Json(response)).GetProperty("workspacePath").GetString()!;
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Equal("present", branch.WorktreeState);
            Assert.StartsWith(".harness/inbox/", path);
            Assert.Equal("staged before the first run\n",
                await File.ReadAllTextAsync(Path.Combine(harness.Service.Worktree(branch).ServerPath, path), Token));
        }

        // A wake held by a pending rewind is not polled (no per-second admission attempt with its
        // conversation row lock); redo releases it and signals the scheduler.
        [PostgreSqlFact]
        public async Task APendingConversationRewindHoldsWakesOutOfTheSchedulerPollUntilRedo()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-wake-hold");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var first = await AdmitTurnAsync(harness, conversation, "Write notes");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "notes.txt"), "one\n", Token);
            var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, first, Token))!;
            await FinishRunAsync(harness, first);
            using (var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                       new { checkpointId = turn.Id, scope = "files_and_conversation" }, Token))
                Assert.Equal(HttpStatusCode.OK, rewound.StatusCode);
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                // A timer scheduled by the first turn (its tool call), due now and with that turn's authority.
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                        provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content,
                        command, status, exit_code, requested_at, completed_at)
                    VALUES (@timer, @owner, @agent, @conversation, @run, 900, 900, 'timer-call', gen_random_uuid(), 'timer_schedule',
                        '{}', '{}', 'timer_schedule', 'succeeded', 0, clock_timestamp() - interval '3 minutes',
                        clock_timestamp() - interval '2 minutes');
                    INSERT INTO conversation_wakes(id, owner_user_id, conversation_id, kind, source_id, content, wake_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'timer', @timer, 'Check back', clock_timestamp() - interval '1 minute');
                    """, connection);
                seed.Parameters.AddWithValue("owner", harness.Owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", first);
                seed.Parameters.AddWithValue("timer", Guid.NewGuid());
                await seed.ExecuteNonQueryAsync(Token);
            }
            var wakes = harness.Factory.Services.GetRequiredService<ConversationWakeStore>();
            // Every due candidate the scheduler would visit in one sweep (the shared database may hold others).
            async Task<bool> PolledAsync()
            {
                var visited = new HashSet<Guid>();
                for (var index = 0; index < 1_000; index++)
                {
                    if (await wakes.PeekDueAsync(DateTime.UtcNow, Token, visited) is not { } candidate) return false;
                    if (candidate.ConversationId == conversation) return true;
                    visited.Add(candidate.ConversationId);
                }
                throw new InvalidOperationException("The due-wake sweep did not end.");
            }
            Assert.False(await PolledAsync());
            using (var redo = await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token))
                Assert.Equal(HttpStatusCode.OK, redo.StatusCode);
            Assert.True(await PolledAsync());
        }

        [PostgreSqlFact]
        public async Task APendingConversationRewindHoldsCronOccurrencesUntilRedo()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-cron-hold");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var first = await AdmitTurnAsync(harness, conversation, "Write notes");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "notes.txt"), "one\n", Token);
            var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, first, Token))!;
            await FinishRunAsync(harness, first);
            using (var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                       new { checkpointId = turn.Id, scope = "files_and_conversation" }, Token))
                Assert.Equal(HttpStatusCode.OK, rewound.StatusCode);

            // A due occurrence of a job in this conversation (oldest first, so it is the candidate).
            var job = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO cron_jobs(id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds,
                        max_run_duration_seconds, isolated, one_shot, next_run_at)
                    VALUES (@job, @owner, @agent, @conversation, 'Scheduled check', 3600, 600, FALSE, FALSE,
                        clock_timestamp() - interval '30 years');
                    """, connection);
                seed.Parameters.AddWithValue("job", job);
                seed.Parameters.AddWithValue("owner", harness.Owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation);
                await seed.ExecuteNonQueryAsync(Token);
            }
            var cron = harness.Factory.Services.GetRequiredService<CronJobStore>();
            await cron.ProcessOneAsync(DateTime.UtcNow, Token);
            Assert.Equal(0L, await OccurrencesAsync());
            // The held occurrence is not reported as due: the scheduler waits instead of looping.
            Assert.True(await cron.NextWakeDelayAsync(DateTime.UtcNow, TimeSpan.FromSeconds(30), Token) > TimeSpan.Zero);

            using (var redo = await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token))
                Assert.Equal(HttpStatusCode.OK, redo.StatusCode);
            Assert.Equal(TimeSpan.Zero, await cron.NextWakeDelayAsync(DateTime.UtcNow, TimeSpan.FromSeconds(30), Token));
            await cron.ProcessOneAsync(DateTime.UtcNow, Token);
            Assert.Equal(1L, await OccurrencesAsync());

            async Task<long> OccurrencesAsync()
            {
                await using var connection = new NpgsqlConnection(harness.ConnectionString);
                await connection.OpenAsync(Token);
                await using var count = new NpgsqlCommand("SELECT count(*) FROM cron_job_runs WHERE cron_job_id = @job;", connection);
                count.Parameters.AddWithValue("job", job);
                return (long)(await count.ExecuteScalarAsync(Token))!;
            }
        }

        [PostgreSqlFact]
        public async Task AMergedConversationKeepsItsWorktreeWhileAnythingStillWorksInIt()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-merged-reconcile");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            var projectRoot = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            var now = harness.Clock.GetUtcNow().UtcDateTime;
            await ExecuteAsync("UPDATE project_branches SET status = 'merged' WHERE conversation_id = @conversation;");

            // A turn still running in the merged conversation, then an open terminal: the worktree stays.
            var run = await AdmitTurnAsync(harness, conversation, "One more change after the merge");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "late.txt"), "uncommitted\n", Token);
            Assert.Equal(0, await maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.True(File.Exists(Path.Combine(worktree.ServerPath, "late.txt")));
            var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token))!;
            await FinishRunAsync(harness, run);
            var terminal = Guid.NewGuid();
            await ExecuteAsync($"""
                INSERT INTO coding_terminals(id, owner_user_id, conversation_id, agent_id, mode)
                VALUES ('{terminal:D}', '{harness.Owner.Id:D}', @conversation, '{agent:D}', 'build');
                """);
            Assert.Equal(0, await maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.True(Directory.Exists(worktree.ServerPath));

            // Idle: removed and archived, and the open conversation stream hears of it at once.
            await ExecuteAsync($"DELETE FROM coding_terminals WHERE id = '{terminal:D}';");
            using var stream = harness.Factory.Services.GetRequiredService<AssistantDeltaBroadcaster>().Subscribe(harness.Owner.Id, conversation)!;
            Assert.Equal(1, await maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.True(stream.DurableStateChanges.TryRead(out _));
            Assert.False(Directory.Exists(worktree.ServerPath));
            Assert.Equal("removed", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.WorktreeState);
            Assert.Equal("removed", (await SnapshotAsync(harness, conversation)).WorktreeState);

            // Checkpoint diffs read the repository, whose checkpoint refs outlive the worktree.
            using (var diff = await harness.Client.GetAsync($"/api/conversations/{conversation}/checkpoints/{turn.Id}/diff", Token))
            {
                Assert.Equal(HttpStatusCode.OK, diff.StatusCode);
                var body = await Json(diff);
                Assert.Equal("parent", body.GetProperty("base").GetString());
                Assert.Contains("+uncommitted", body.GetProperty("diff").GetString(), StringComparison.Ordinal);
            }

            // Everything that needs the live worktree is then a conflict (docs/api.md), not a server error.
            foreach (var refused in new[]
                     {
                         await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/terminals", new { }, Token),
                         await harness.Client.GetAsync($"/api/conversations/{conversation}/diff", Token),
                         await harness.Client.GetAsync($"/api/projects/{project}/files?ref=worktree&conversationId={conversation}", Token),
                         await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                             new { checkpointId = turn.Id, scope = "files" }, Token),
                         await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token)
                     })
                using (refused)
                {
                    Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                    var body = await Json(refused);
                    Assert.Contains("worktree was removed", body.GetProperty("error").GetString(), StringComparison.Ordinal);
                    Assert.Equal("worktree_removed", body.GetProperty("code").GetString());
                }

            // A later turn or command is refused as removed before its root is prepared, not as a worktree to repair.
            var root = await harness.Factory.Services.GetRequiredService<ExecutionRootResolver>().ResolveAsync(harness.Owner.Id, agent, conversation, Token);
            var refusal = await Assert.ThrowsAsync<CodingWorktreeUnavailableException>(() =>
                harness.Factory.Services.GetRequiredService<CodingRunHooks>().EnsureWorktreeAsync(harness.Owner.Id, root, Token));
            Assert.Equal(CodingWorktreeUnavailableException.RemovedCode, refusal.Code);
            Assert.Contains("merged or abandoned", refusal.Message, StringComparison.Ordinal);

            async Task ExecuteAsync(string sql)
            {
                await using var connection = new NpgsqlConnection(harness.ConnectionString);
                await connection.OpenAsync(Token);
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("conversation", conversation);
                await command.ExecuteNonQueryAsync(Token);
            }
        }

        [PostgreSqlFact]
        public async Task ANewConversationTakesItsNumberOfSubagentsAndAForkTheOneOfItsSource()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-subagent-number");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, plain) = await ProjectWithConversationAsync(harness, agent);
            async Task<Guid> Create(object body)
            {
                using var response = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", body, Token);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                return (await Json(response)).GetProperty("conversation").GetProperty("conversationId").GetGuid();
            }
            async Task<int?> Number(Guid conversation)
            {
                await using var connection = new NpgsqlConnection(harness.ConnectionString);
                await connection.OpenAsync(Token);
                return await SubagentNumber.ReadOwnAsync(connection, null, conversation, Token);
            }
            Assert.Null(await Number(plain));
            var source = await Create(new { title = "Two", subagentNumber = 2 });
            Assert.Equal(2, await Number(source));
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, source, Token))!);
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "a.txt"), "a\n", Token);
            var point = (await harness.Service.SaveUserMilestoneAsync(harness.Owner.Id, source, "A file", Token))!.Id;
            Assert.Equal(2, await Number(await Create(new { title = "Same", forkFromCheckpointId = point })));
            Assert.Equal(0, await Number(await Create(new { title = "Alone", forkFromCheckpointId = point, subagentNumber = 0 })));
            using var refused = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Many", subagentNumber = 33 }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        // git worktree add makes the branch before it checks the files out. Stopped by a cancelled request it leaves the
        // branch; killed with the server it leaves some of the files. The next attempt starts over in both cases.
        [PostgreSqlFact]
        public async Task AnInterruptedWorktreeCreationIsStartedOver()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-worktree-interrupted");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var source = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!);
            await File.WriteAllTextAsync(Path.Combine(source.ServerPath, "kept.txt"), "content\n", Token);
            var fork = (await harness.Service.SaveUserMilestoneAsync(harness.Owner.Id, conversation, "A file", Token))!;
            var runtime = (ManagedGitRuntime)((TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>()).Runtime!;

            var cancelled = await ForkAsync("add");
            await harness.Service.Engine.CreateRefAsync(cancelled.ProjectRoot, $"refs/heads/{cancelled.BranchName}", cancelled.BaseCommit, Token);
            await CompletesAsync(cancelled);

            var killed = await ForkAsync("lock");
            File.Delete(Path.Combine(harness.Service.Worktree(killed).ServerPath, "kept.txt"));
            await CompletesAsync(killed);

            async Task<CodingBranch> ForkAsync(string failing)
            {
                runtime.Intercept = arguments => arguments is ["worktree", var action, ..] && action == failing
                    ? new GitRunResult("failed", 128, [], "fatal: interrupted"u8.ToArray(), false, false, 1, ProcessSettlementConfirmed: true)
                    : null;
                using var response = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations",
                    new { title = "Fork", forkFromCheckpointId = fork.Id }, Token);
                runtime.Intercept = null;
                var body = await Json(response);
                Assert.Equal(JsonValueKind.String, body.GetProperty("worktreeError").ValueKind);
                return (await harness.Store.GetBranchAsync(harness.Owner.Id,
                    body.GetProperty("conversation").GetProperty("conversationId").GetGuid(), Token))!;
            }

            async Task CompletesAsync(CodingBranch branch)
            {
                Assert.Equal("present", (await harness.Service.EnsureWorktreeAsync(branch, Token)).WorktreeState);
                Assert.True(File.Exists(Path.Combine(harness.Service.Worktree(branch).ServerPath, "kept.txt")));
            }
        }

        // The archive ref is written before the worktree or the branch is removed: a failed write keeps
        // both (the task fails and is retried), and the retry archives and removes them.
        [PostgreSqlFact]
        public async Task AFailedArchiveWriteKeepsTheBranchAndWorktreeForTheRetry()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-archive-failure");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            var projectRoot = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            var now = harness.Clock.GetUtcNow().UtcDateTime;
            using (var delete = await harness.Client.DeleteAsync($"/api/conversations/{conversation}", Token))
                Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

            var runtime = (ManagedGitRuntime)((TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>()).Runtime!;
            var archive = GitEngine.ArchiveRef(conversation);
            runtime.Intercept = arguments => arguments is ["update-ref", var reference, ..] && reference == archive
                ? new GitRunResult("failed", 128, [], "fatal: cannot lock ref"u8.ToArray(), false, false, 1, ProcessSettlementConfirmed: true)
                : null;
            var failure = await Assert.ThrowsAsync<GitOperationException>(() => maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.Contains("archive the branch", failure.Message, StringComparison.Ordinal);
            Assert.Equal(branch.BaseCommit, await harness.Service.Engine.ResolveAsync(projectRoot, $"refs/heads/{branch.BranchName}", Token));
            Assert.Null(await harness.Service.Engine.ResolveAsync(projectRoot, archive, Token));
            Assert.True(Directory.Exists(worktree.ServerPath));
            Assert.NotEqual("removed", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.WorktreeState);

            // A failed branch deletion keeps the worktree state for the retry, which completes it.
            runtime.Intercept = arguments => arguments is ["update-ref", "-d", ..]
                ? new GitRunResult("failed", 128, [], "fatal: cannot lock ref"u8.ToArray(), false, false, 1, ProcessSettlementConfirmed: true)
                : null;
            await Assert.ThrowsAsync<GitOperationException>(() => maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.Equal(branch.BaseCommit, await harness.Service.Engine.ResolveAsync(projectRoot, archive, Token));
            Assert.NotEqual("removed", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.WorktreeState);

            runtime.Intercept = null;
            Assert.Equal(1, await maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.Equal(branch.BaseCommit, await harness.Service.Engine.ResolveAsync(projectRoot, archive, Token));
            Assert.Null(await harness.Service.Engine.ResolveAsync(projectRoot, $"refs/heads/{branch.BranchName}", Token));
            Assert.False(Directory.Exists(worktree.ServerPath));
            Assert.Equal("removed", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.WorktreeState);
        }

        // Files no turn committed (a terminal's edits after the last turn) are archived on top of the branch before the worktree
        // goes. A removal that failed half-way never archives what is left of it, and holds up no other branch.
        [PostgreSqlFact]
        public async Task ARemovedWorktreesUncommittedFilesStayInTheArchive()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-archive-uncommitted");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            using var second = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Other work" }, Token);
            var other = (await Json(second)).GetProperty("conversation").GetProperty("conversationId").GetGuid();
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "notes.txt"), "by hand\n", Token);
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            var projectRoot = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            var now = harness.Clock.GetUtcNow().UtcDateTime;
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var merge = new NpgsqlCommand("UPDATE project_branches SET status = 'merged' WHERE project_id = @project;", connection);
                merge.Parameters.AddWithValue("project", project);
                await merge.ExecuteNonQueryAsync(Token);
            }
            var runtime = (ManagedGitRuntime)((TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>()).Runtime!;
            runtime.Intercept = arguments => arguments is ["worktree", "remove", ..] && arguments[^1].EndsWith(conversation.ToString("D"), StringComparison.Ordinal)
                ? new GitRunResult("failed", 128, [], "fatal: failed to delete"u8.ToArray(), false, false, 1, ProcessSettlementConfirmed: true)
                : null;
            await Assert.ThrowsAsync<GitOperationException>(() => maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.Equal("removed", (await harness.Store.GetBranchAsync(harness.Owner.Id, other, Token))!.WorktreeState);
            Assert.Equal("removing", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.WorktreeState);

            // The failed removal had already deleted the file.
            File.Delete(Path.Combine(worktree.ServerPath, "notes.txt"));
            runtime.Intercept = null;
            Assert.Equal(1, await maintenance.ReconcileAsync(harness.Owner.Id, project, projectRoot, now, Token));
            Assert.False(Directory.Exists(worktree.ServerPath));
            var engine = harness.Service.Engine;
            var archive = GitEngine.ArchiveRef(conversation);
            Assert.NotNull(await engine.ResolveAsync(projectRoot, $"{archive}:notes.txt", Token));
            Assert.Equal(branch.BaseCommit, await engine.ResolveAsync(projectRoot, $"{archive}^", Token));
            Assert.Equal(branch.BaseCommit, await engine.ResolveAsync(projectRoot, GitEngine.ArchiveRef(other), Token)); // Nothing uncommitted: its tip.
        }

        // Project-check scratch that cannot be removed (a check still writing it) is left to the sidecar's
        // prune and never fails the reconcile pass for the other branches.
        [PostgreSqlFact]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task AProjectCheckScratchThatCannotBeRemovedDoesNotFailReconcile()
        {
            SkipWithoutGit();
            Assert.SkipWhen(Environment.UserName == "root", "Directory permissions do not confine root.");
            await using var harness = await StartAsync("coding-scratch-failure");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, _) = await ProjectWithConversationAsync(harness, agent);
            using (var second = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Second" }, Token))
                Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            var conversations = (await harness.Store.ListBranchesAsync(harness.Owner.Id, project, includeRetired: false, Token)).Select(b => b.ConversationId).ToArray();
            Assert.Equal(2, conversations.Length);
            var checkCaches = Path.Combine(harness.Service.ProjectPath(harness.Owner.Id, project), ExecutionRootLayout.CachesDirectory,
                LanguageProjectCheckRunner.CacheDirectory);
            // Each conversation's scratch sits in a project-checks directory its owner cannot modify, so
            // the scratch's own entry cannot be unlinked. (WorkspaceFileSystem.DeleteTree makes the
            // directories beneath it writable, so a read-only directory inside the scratch no longer fails.)
            var scratches = conversations.Select(id => Path.Combine(checkCaches, id.ToString("D"))).ToArray();
            foreach (var directory in scratches)
            {
                Directory.CreateDirectory(Path.Combine(directory, "rust.clippy"));
                await File.WriteAllTextAsync(Path.Combine(directory, "rust.clippy", "lock"), "", Token);
            }
            File.SetUnixFileMode(checkCaches, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                foreach (var conversation in conversations)
                    using (var delete = await harness.Client.DeleteAsync($"/api/conversations/{conversation}", Token))
                        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
                var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
                Assert.Equal(2, await maintenance.ReconcileAsync(harness.Owner.Id, project, ExecRootDescriptor.Project(harness.Owner.Id, agent, project),
                    harness.Clock.GetUtcNow().UtcDateTime, Token));
                foreach (var conversation in conversations)
                    Assert.Equal("removed", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.WorktreeState);
                Assert.All(scratches, directory => Assert.True(Directory.Exists(directory)));
            }
            finally
            {
                File.SetUnixFileMode(checkCaches, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    /// <summary>One of CodingProjectsPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CodingProjectsCases3
    {
        // Reclaim re-checks idleness under the conversation lock and cleans while holding it, so work
        // admitted after its candidate scan (here a terminal committed by a transaction that already
        // held the lock) keeps its ignored dependency directories.
        [PostgreSqlFact]
        public async Task ReclaimKeepsDependenciesOfWorkAdmittedAfterItsIdleScan()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-reclaim-race");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch).ServerPath;
            await File.WriteAllTextAsync(Path.Combine(worktree, ".gitignore"), "node_modules/\n", Token);
            Directory.CreateDirectory(Path.Combine(worktree, "node_modules", "left-pad"));
            await File.WriteAllTextAsync(Path.Combine(worktree, "node_modules", "left-pad", "index.js"), "x\n", Token);
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            var later = harness.Clock.GetUtcNow().UtcDateTime.AddDays(15);

            await using (var admission = new NpgsqlConnection(harness.ConnectionString))
            {
                await admission.OpenAsync(Token);
                await using var transaction = await admission.BeginTransactionAsync(Token);
                await using (var admit = new NpgsqlCommand($"""
                    SELECT 1 FROM conversations WHERE id = @conversation FOR UPDATE;
                    INSERT INTO coding_terminals(id, owner_user_id, conversation_id, agent_id, mode)
                    VALUES (gen_random_uuid(), '{harness.Owner.Id:D}', @conversation, '{agent:D}', 'build');
                    """, admission, transaction))
                {
                    admit.Parameters.AddWithValue("conversation", conversation);
                    await admit.ExecuteNonQueryAsync(Token);
                }
                var reclaim = maintenance.ReclaimAsync(harness.Owner.Id, project, later, Token);
                await Task.Delay(TimeSpan.FromSeconds(1), Token);
                Assert.False(reclaim.IsCompleted);
                Assert.True(Directory.Exists(Path.Combine(worktree, "node_modules")));
                await transaction.CommitAsync(Token);
                Assert.Equal(0, await reclaim);
            }
            Assert.True(File.Exists(Path.Combine(worktree, "node_modules", "left-pad", "index.js")));
        }

        // A committed file whose size read fails after its type check (the repository changed or became
        // unreadable underneath) is the type check's 404, never an unhandled parse failure.
        [PostgreSqlFact]
        public async Task AFileReadWhoseSizeReadFailsIsNotFound()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-file-size");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var run = await AdmitTurnAsync(harness, conversation, "Write notes");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "notes.txt"), "committed\n", Token);
            Assert.NotNull(await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token));
            await FinishRunAsync(harness, run);
            var path = $"/api/projects/{project}/file?path=notes.txt&ref={Uri.EscapeDataString(branch.BranchName)}";
            Assert.Equal("committed\n", (await GetJsonAsync(harness, path)).GetProperty("content").GetString());

            var runtime = (ManagedGitRuntime)((TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>()).Runtime!;
            runtime.Intercept = arguments => arguments is ["cat-file", "-s", ..]
                ? new GitRunResult("failed", 128, [], "fatal: unable to read object"u8.ToArray(), false, false, 1, ProcessSettlementConfirmed: true)
                : null;
            Assert.Equal("The path is not a file at this ref.",
                (await GetJsonAsync(harness, path, HttpStatusCode.NotFound)).GetProperty("error").GetString());
        }

        // Names come back exactly as stored and can be requested back as listed (backslash, spaces at
        // either end, a leading '-'); a name that is not UTF-8 cannot be named, so it is counted in
        // `omitted`, in the working tree and at a commit alike.
        [PostgreSqlFact]
        public async Task FileBrowserNamesAreExactAndNonUtf8NamesAreCounted()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-file-names");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var run = await AdmitTurnAsync(harness, conversation, "Odd names");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "back\\slash.txt"), "backslash\n", Token);
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "-dash"), "dash\n", Token);
            Directory.CreateDirectory(Path.Combine(worktree.ServerPath, " sub "));
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, " sub ", " inner.txt "), "inner\n", Token);
            // .NET cannot spell a name that is not UTF-8 (nor delete it: the fixture's cleanup would fail).
            await RawNameAsync("open(os.path.join(os.fsencode(sys.argv[1]), b'\\xff.bin'), 'wb').write(b'x')");
            try
            {
                Assert.NotNull(await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token));
                await FinishRunAsync(harness, run);
                await AssertListingsAsync();
            }
            finally
            {
                await RawNameAsync("os.remove(os.path.join(os.fsencode(sys.argv[1]), b'\\xff.bin'))");
            }

            async Task RawNameAsync(string statement)
            {
                using var raw = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python3")
                {
                    ArgumentList = { "-c", "import os,sys; " + statement, worktree.ServerPath }
                })!;
                await raw.WaitForExitAsync(Token);
                Assert.Equal(0, raw.ExitCode);
            }

            async Task AssertListingsAsync()
            {
                foreach (var at in new[] { $"ref=worktree&conversationId={conversation}", $"ref={Uri.EscapeDataString(branch.BranchName)}" })
                {
                    var root = await GetJsonAsync(harness, $"/api/projects/{project}/files?{at}");
                    Assert.Equal(1, root.GetProperty("omitted").GetInt32());
                    var names = root.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("name").GetString()!).ToArray();
                    Assert.Equal([" sub ", "-dash", "back\\slash.txt"], names.Where(name => !name.StartsWith('.')).Order(StringComparer.Ordinal));
                    foreach (var (path, content) in new[] { ("-dash", "dash\n"), ("back\\slash.txt", "backslash\n"), (" sub / inner.txt ", "inner\n") })
                    {
                        var file = await GetJsonAsync(harness, $"/api/projects/{project}/file?path={Uri.EscapeDataString(path)}&{at}");
                        Assert.Equal((path, content), (file.GetProperty("path").GetString()!, file.GetProperty("content").GetString()!));
                    }
                    var sub = await GetJsonAsync(harness, $"/api/projects/{project}/files?path={Uri.EscapeDataString(" sub ")}&{at}");
                    Assert.Equal((" sub ", 0), (sub.GetProperty("path").GetString()!, sub.GetProperty("omitted").GetInt32()));
                    Assert.Equal(" inner.txt ", Assert.Single(sub.GetProperty("entries").EnumerateArray()).GetProperty("name").GetString());
                    await GetJsonAsync(harness, $"/api/projects/{project}/files?path={Uri.EscapeDataString("sub/../x")}&{at}", HttpStatusCode.BadRequest);
                }
            }
        }

        // A directory larger than the listing bound: the first 1000 listable names in ordinal order,
        // whatever the enumeration order; special files take no slot; `truncated` set; `omitted`
        // counts a name that is not UTF-8 even when it sorts beyond the cut.
        [PostgreSqlFact]
        public async Task FileBrowserListingsKeepTheFirstNamesOfALargeDirectory()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-file-bound");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var run = await AdmitTurnAsync(harness, conversation, "Many files");
            var big = Path.Combine(worktree.ServerPath, "big");
            Directory.CreateDirectory(big);
            foreach (var index in Enumerable.Range(0, CodingEndpoints.MaxBrowserEntries + 2).Reverse())
                await File.WriteAllTextAsync(Path.Combine(big, $"f{index:D4}"), "x", Token);
            await PythonAsync("open(os.path.join(os.fsencode(sys.argv[1]), b'\\xff'), 'wb').write(b'x')");
            try
            {
                Assert.NotNull(await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token));
                await FinishRunAsync(harness, run);
                await PythonAsync("os.mkfifo(os.path.join(sys.argv[1], 'a-fifo'))");
                var expected = Enumerable.Range(0, CodingEndpoints.MaxBrowserEntries).Select(index => $"f{index:D4}").ToArray();
                foreach (var at in new[] { $"ref=worktree&conversationId={conversation}", $"ref={Uri.EscapeDataString(branch.BranchName)}" })
                {
                    var listing = await GetJsonAsync(harness, $"/api/projects/{project}/files?path=big&{at}");
                    Assert.True(listing.GetProperty("truncated").GetBoolean(), at);
                    Assert.Equal(1, listing.GetProperty("omitted").GetInt32());
                    Assert.Equal(expected, listing.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("name").GetString()!));
                }
            }
            finally
            {
                await PythonAsync("os.remove(os.path.join(os.fsencode(sys.argv[1]), b'\\xff'))");
            }

            async Task PythonAsync(string statement)
            {
                using var python = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python3")
                {
                    ArgumentList = { "-c", "import os,sys; " + statement, big }
                })!;
                await python.WaitForExitAsync(Token);
                Assert.Equal(0, python.ExitCode);
            }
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

            // The rewind to turn 1 is still open (the transaction above rolled back). /undo steps back from it, not to
            // it again, and nothing precedes the first turn: refused, and the open rewind stays.
            var nothing = await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.UndoAsync(harness.Owner.Id, conversation, Token));
            Assert.Contains("already rewound to its first committed turn", nothing.Message, StringComparison.Ordinal);
            using (var redone = await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token))
                Assert.Equal(HttpStatusCode.OK, redone.StatusCode);

            // With no rewind open, /undo targets the turn commit before the newest one.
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
        public async Task AMergedConversationWhoseRefsRetentionRetiredStaysListedWhileItExists()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-retired-listed");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var retire = new NpgsqlCommand(
                    "UPDATE project_branches SET status = 'merged', worktree_state = 'removed', retired_at = clock_timestamp() WHERE conversation_id = @conversation;",
                    connection);
                retire.Parameters.AddWithValue("conversation", conversation);
                Assert.Equal(1, await retire.ExecuteNonQueryAsync(Token));
            }
            // Its transcript still exists and still blocks the project's deletion, so the rail must still show it.
            var rows = await GetJsonAsync(harness, $"/api/projects/{project}/conversations");
            var row = Assert.Single(rows.EnumerateArray());
            Assert.Equal(conversation, row.GetProperty("conversationId").GetGuid());
            Assert.Equal("merged", row.GetProperty("status").GetString());
            using var refused = await harness.Client.DeleteAsync($"/api/projects/{project}", Token);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            // Nothing but its conversations keeps this project: the pre-check a client reads before deleting them is clear.
            Assert.Equal(JsonValueKind.Null, (await GetJsonAsync(harness, $"/api/projects/{project}/deletion")).GetProperty("blocker").ValueKind);
            await GetJsonAsync(harness, $"/api/projects/{Guid.NewGuid()}/deletion", HttpStatusCode.NotFound);
        }

        [PostgreSqlFact]
        public async Task UndoStepsBackOneVisibleTurnEachTimeAndNeverTargetsATurnARewindHid()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-steps");
            var agent = await CreateAgentAsync(harness.Client, "Ada");
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var file = Path.Combine(worktree.ServerPath, "notes.txt");
            async Task<CodingCheckpoint> TurnAsync(string content)
            {
                var run = await AdmitTurnAsync(harness, conversation, content);
                await File.WriteAllTextAsync(file, content + "\n", Token);
                var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token))!;
                await FinishRunAsync(harness, run);
                return turn;
            }
            var turn1 = await TurnAsync("one");
            var turn2 = await TurnAsync("two");
            await TurnAsync("three");

            // Two undos in a row step back two turns: the second starts from the first one's open rewind.
            var undo = await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal(turn2.Id, undo.Checkpoint.Id);
            Assert.Equal("two\n", await File.ReadAllTextAsync(file, Token));
            undo = await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal(turn1.Id, undo.Checkpoint.Id);
            Assert.Equal("files_and_conversation", undo.Rewind.Scope);
            Assert.Equal("one\n", await File.ReadAllTextAsync(file, Token));

            // The next turn applies that rewind (turns two and three are hidden; their checkpoint rows stay). Undoing the
            // new turn goes back to turn one, not to a hidden turn's commit (which a conversation rewind refuses).
            await TurnAsync("four");
            undo = await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal(turn1.Id, undo.Checkpoint.Id);
            Assert.Equal("one\n", await File.ReadAllTextAsync(file, Token));

            // Nothing precedes the first turn: a further undo is refused and keeps the open rewind (a files-only
            // restore would replace it and lose its transcript part).
            await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.UndoAsync(harness.Owner.Id, conversation, Token));
            Assert.Equal("one\n", await File.ReadAllTextAsync(file, Token));
            Assert.NotNull((await SnapshotAsync(harness, conversation)).PendingRewind);
        }

        [PostgreSqlFact]
        public async Task RedoAfterSteppedUndosReturnsOneStepAndKeepsTranscriptAndFilesAtTheSameTurn()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-redo-stack");
            var agent = await CreateAgentAsync(harness.Client, "Ada");
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            var file = Path.Combine(worktree.ServerPath, "notes.txt");
            async Task<CodingCheckpoint> TurnAsync(string content)
            {
                var run = await AdmitTurnAsync(harness, conversation, content);
                await File.WriteAllTextAsync(file, content + "\n", Token);
                var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token))!;
                await FinishRunAsync(harness, run);
                return turn;
            }
            Task<CodingPendingRewind?> OpenAsync() => harness.Store.PendingRewindAsync(harness.Owner.Id, conversation, Token);
            await TurnAsync("one");
            var turn2 = await TurnAsync("two");
            var turn3 = await TurnAsync("three");

            // Two undos, one redo: the files are back at turn two, and so is the transcript, because the first undo (to
            // turn two) is in effect again. Before, the second undo had superseded it for good: every turn stayed visible
            // while the files lacked turn three.
            await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            await harness.Service.RedoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal("two\n", await File.ReadAllTextAsync(file, Token));
            Assert.Equal(turn2.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
            var open = await OpenAsync();
            Assert.Equal((turn2.Id, "files_and_conversation"), (open?.CheckpointId, open?.Scope));

            // Undo again from there and redo that step: the first undo is open once more (the redone step in between is skipped).
            await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal("one\n", await File.ReadAllTextAsync(file, Token));
            await harness.Service.RedoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal("two\n", await File.ReadAllTextAsync(file, Token));
            open = await OpenAsync();
            Assert.Equal((turn2.Id, "files_and_conversation"), (open?.CheckpointId, open?.Scope));

            // A second redo returns everything and leaves no rewind open.
            await harness.Service.RedoAsync(harness.Owner.Id, conversation, Token);
            Assert.Equal("three\n", await File.ReadAllTextAsync(file, Token));
            Assert.Equal(turn3.CommitSha, await harness.Service.Engine.HeadAsync(worktree.Root, Token));
            Assert.Null(await OpenAsync());
            await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.RedoAsync(harness.Owner.Id, conversation, Token));

            // Undo twice, redo once, then send: the re-opened rewind is the one applied, so exactly turn three is hidden.
            await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            await harness.Service.UndoAsync(harness.Owner.Id, conversation, Token);
            await harness.Service.RedoAsync(harness.Owner.Id, conversation, Token);
            await AdmitTurnAsync(harness, conversation, "four");
            await using var connection = new NpgsqlConnection(harness.ConnectionString);
            await connection.OpenAsync(Token);
            await using var hidden = new NpgsqlCommand(
                "SELECT id FROM runs WHERE conversation_id = @conversation AND transcript_hidden_by IS NOT NULL;", connection);
            hidden.Parameters.AddWithValue("conversation", conversation);
            var runs = new List<Guid>();
            await using (var reader = await hidden.ExecuteReaderAsync(Token))
                while (await reader.ReadAsync(Token)) runs.Add(reader.GetGuid(0));
            Assert.Equal([turn3.RunId!.Value], runs);
            Assert.Equal("two\n", await File.ReadAllTextAsync(file, Token));
        }

        [PostgreSqlFact]
        public async Task ConversationListsAndConversationWritesNameTheCodingProject()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-kind");
            var agent = await CreateAgentAsync(harness.Client, "Ada");
            var (project, coding) = await ProjectWithConversationAsync(harness, agent);
            using var created = await harness.Client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title = "Plain chat" }, Token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var ordinary = await Json(created);
            var ordinaryId = ordinary.GetProperty("id").GetGuid();
            Assert.Equal(JsonValueKind.Null, ordinary.GetProperty("projectId").ValueKind);

            // The chat list leaves a coding conversation to its project; a read by ID returns both kinds, and the web opens
            // each in the mode its projectId says.
            var chats = await GetJsonAsync(harness, "/api/conversations");
            Assert.Equal(ordinaryId, Assert.Single(chats.GetProperty("conversations").EnumerateArray()).GetProperty("id").GetGuid());
            var rows = (await GetJsonAsync(harness, $"/api/conversations?ids={coding},{ordinaryId}")).GetProperty("conversations").EnumerateArray().ToArray();
            Assert.Equal(2, rows.Length);
            var codingRow = Assert.Single(rows, row => row.GetProperty("id").GetGuid() == coding);
            Assert.Equal(project, codingRow.GetProperty("projectId").GetGuid());
            // The project list counts it and carries its last activity, which orders the web's project section.
            var summary = Assert.Single((await GetJsonAsync(harness, "/api/projects")).EnumerateArray());
            Assert.Equal(1, summary.GetProperty("conversationCount").GetInt32());
            Assert.Equal(codingRow.GetProperty("lastActivityAt").GetDateTimeOffset(), summary.GetProperty("lastActivityAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, (await GetJsonAsync(harness, $"/api/projects/{project}")).GetProperty("conversationCount").ValueKind);
            Assert.Equal(JsonValueKind.Null, Assert.Single(rows, row => row.GetProperty("id").GetGuid() == ordinaryId)
                .GetProperty("projectId").ValueKind);

            // A write that returns the conversation keeps naming its project.
            using var renamed = await harness.Client.PutAsJsonAsync($"/api/conversations/{coding}", new { title = "Fix the lexer" }, Token);
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
            Assert.Equal(project, (await Json(renamed)).GetProperty("projectId").GetGuid());
            using var renamedOrdinary = await harness.Client.PutAsJsonAsync($"/api/conversations/{ordinaryId}", new { title = "Plain chat, renamed" }, Token);
            Assert.Equal(HttpStatusCode.OK, renamedOrdinary.StatusCode);
            Assert.Equal(JsonValueKind.Null, (await Json(renamedOrdinary)).GetProperty("projectId").ValueKind);
        }

        // The rail's Working and Needs input: a queued or running run, and a pending ask_user question as the attention list has it.
        [PostgreSqlFact]
        public async Task ConversationListSaysWhichConversationsAreWorkingAndWhichWaitForAnAnswer()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-activity");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, asking) = await ProjectWithConversationAsync(harness, agent);
            Guid working;
            using (var second = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Working" }, Token))
                working = (await Json(second)).GetProperty("conversation").GetProperty("conversationId").GetGuid();
            async Task<(bool Running, bool NeedsInput)[]> ActivityAsync()
            {
                var rows = (await GetJsonAsync(harness, $"/api/projects/{project}/conversations")).EnumerateArray().ToArray();
                return [.. new[] { working, asking }.Select(id => Assert.Single(rows, row => row.GetProperty("conversationId").GetGuid() == id))
                    .Select(row => (row.GetProperty("running").GetBoolean(), row.GetProperty("needsInput").GetBoolean()))];
            }
            Assert.Equal(new[] { (false, false), (false, false) }, await ActivityAsync());

            var run = await AdmitTurnAsync(harness, working, "Write the parser");
            // The question's own run has ended: a waiting conversation is not also working.
            await InsertPendingQuestionAsync(harness, agent, asking, "{\"question\":\"Which parser?\"}");
            Assert.Equal(new[] { (true, false), (false, true) }, await ActivityAsync());

            await FinishRunAsync(harness, run);
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var answered = new NpgsqlCommand("DELETE FROM pending_user_questions WHERE conversation_id = @conversation", connection);
                answered.Parameters.AddWithValue("conversation", asking);
                Assert.Equal(1, await answered.ExecuteNonQueryAsync(Token));
            }
            Assert.Equal(new[] { (false, false), (false, false) }, await ActivityAsync());
        }

        [PostgreSqlFact]
        public async Task ConversationListCountsMovedBranchesOnlyTurnDiffsMatchTheirStatsAndPendingRewindsAreNamed()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-rows");
            var git = (ManagedGitRuntime)((TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>()).Runtime!;
            int Walks() => git.Calls.Count(call => call.Any(argument => argument.Contains("%(ahead-behind:", StringComparison.Ordinal)));
            var agent = await CreateAgentAsync(harness.Client, "Ada");
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            using (var second = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Idle" }, Token))
                Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);

            var run = await AdmitTurnAsync(harness, conversation, "Add two files");
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "a.txt"), "a\n", Token);
            var step = (await harness.Service.SnapshotAsync(worktree, harness.Owner.Id, run, 2, Token))!;
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "b.txt"), "b\nb\n", Token);
            var turn = (await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, run, Token))!;
            await FinishRunAsync(harness, run);
            Assert.Equal((2, 3), (turn.FilesChanged, turn.Insertions));

            // Every row carries its counts and pull request; repeated reads walk history only for moved branches.
            var rows = (await GetJsonAsync(harness, $"/api/projects/{project}/conversations")).EnumerateArray().ToArray();
            var row = Assert.Single(rows, item => item.GetProperty("conversationId").GetGuid() == conversation);
            Assert.Equal((1, 0), (row.GetProperty("ahead").GetInt32(), row.GetProperty("behind").GetInt32()));
            Assert.Equal(JsonValueKind.Null, row.GetProperty("pullRequest").ValueKind);
            Assert.Equal(branch.BranchName, row.GetProperty("branchName").GetString());
            var idle = Assert.Single(rows, item => item.GetProperty("conversationId").GetGuid() != conversation);
            Assert.Equal(0, idle.GetProperty("ahead").GetInt32());
            Assert.Equal(1, Walks());
            await GetJsonAsync(harness, $"/api/projects/{project}/conversations");
            Assert.Equal(1, Walks());

            // A turn commit's diff is the whole turn (from its parent), matching its stats; a step's is since the previous checkpoint.
            var turnDiff = await GetJsonAsync(harness, $"/api/conversations/{conversation}/checkpoints/{turn.Id}/diff");
            Assert.Equal("parent", turnDiff.GetProperty("base").GetString());
            Assert.Equal(branch.BaseCommit, turnDiff.GetProperty("fromCommit").GetString());
            Assert.Equal(JsonValueKind.Null, turnDiff.GetProperty("from").ValueKind);
            Assert.Contains("a.txt", turnDiff.GetProperty("diff").GetString());
            Assert.Contains("b.txt", turnDiff.GetProperty("diff").GetString());
            var stepDiff = await GetJsonAsync(harness, $"/api/conversations/{conversation}/checkpoints/{step.Id}/diff");
            Assert.Equal("previous", stepDiff.GetProperty("base").GetString());
            Assert.Contains("a.txt", stepDiff.GetProperty("diff").GetString());
            Assert.DoesNotContain("b.txt", stepDiff.GetProperty("diff").GetString());
            var baseCheckpoint = (await harness.Store.ListCheckpointsAsync(harness.Owner.Id, conversation, 10, null, Token)).Single(item => item.Kind == CodingCheckpointKind.Base);
            var chosen = await GetJsonAsync(harness, $"/api/conversations/{conversation}/checkpoints/{turn.Id}/diff?from={baseCheckpoint.Id}");
            Assert.Equal(("checkpoint", baseCheckpoint.Id), (chosen.GetProperty("base").GetString(), chosen.GetProperty("from").GetGuid()));
            Assert.Equal("none", (await GetJsonAsync(harness, $"/api/conversations/{conversation}/checkpoints/{baseCheckpoint.Id}/diff"))
                .GetProperty("base").GetString());
            await GetJsonAsync(harness, $"/api/conversations/{conversation}/checkpoints/{turn.Id}/diff?from={Guid.NewGuid()}", HttpStatusCode.NotFound);

            // A rewind is named (checkpoint, scope, files) by the API and the state stream until it is redone.
            Assert.Equal(JsonValueKind.Null, (await GetJsonAsync(harness, $"/api/conversations/{conversation}/coding")).GetProperty("pendingRewind").ValueKind);
            using (var rewound = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                       new { checkpointId = step.Id, scope = "files" }, Token))
                Assert.Equal(HttpStatusCode.OK, rewound.StatusCode);
            var pending = (await GetJsonAsync(harness, $"/api/conversations/{conversation}/coding")).GetProperty("pendingRewind");
            Assert.Equal(("files", step.Id, step.Sequence, 1, true), (pending.GetProperty("scope").GetString(), pending.GetProperty("checkpointId").GetGuid(),
                pending.GetProperty("sequence").GetInt32(), pending.GetProperty("restoredFileCount").GetInt32(), pending.GetProperty("redoable").GetBoolean()));
            var streamed = await SnapshotAsync(harness, conversation);
            Assert.NotNull(streamed.PendingRewind);
            Assert.Equal(branch.BaseCommit, (await harness.Service.Engine.HeadAsync(worktree.Root, Token)));
            // The rewind moved the branch back: only that branch is counted again.
            row = Assert.Single((await GetJsonAsync(harness, $"/api/projects/{project}/conversations")).EnumerateArray(),
                item => item.GetProperty("conversationId").GetGuid() == conversation);
            Assert.Equal(0, row.GetProperty("ahead").GetInt32());
            Assert.Equal(2, Walks());
            using (var redo = await harness.Client.PostAsync($"/api/conversations/{conversation}/rewind/redo", null, Token))
                Assert.Equal(HttpStatusCode.OK, redo.StatusCode);
            Assert.Null((await SnapshotAsync(harness, conversation)).PendingRewind);
        }
    }

    /// <summary>One of CodingProjectsPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CodingProjectsCases4
    {
        [PostgreSqlFact]
        public async Task WorktreeFilesAreReadConfinedBuildRequestsAreExposedAndTheDefaultBranchRenamesOnlyForIdleLocalProjects()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-worktree");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var worktree = harness.Service.Worktree(branch);
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "notes.txt"), "not committed\n", Token);
            Directory.CreateDirectory(Path.Combine(worktree.ServerPath, "docs"));
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "docs", "x.md"), "# X\n", Token);
            // A directory outside the worktree (inside the fixture, which cleanup owns) behind a link.
            var outsideTarget = Path.Combine(harness.Root, "outside-target");
            Directory.CreateDirectory(outsideTarget);
            await File.WriteAllTextAsync(Path.Combine(outsideTarget, "hostname"), "secret\n", Token);
            File.CreateSymbolicLink(Path.Combine(worktree.ServerPath, "outside"), outsideTarget);
            File.CreateSymbolicLink(Path.Combine(worktree.ServerPath, "alias.txt"), "notes.txt");
            var at = $"ref=worktree&conversationId={conversation}";

            var listing = await GetJsonAsync(harness, $"/api/projects/{project}/files?{at}");
            Assert.Equal(JsonValueKind.Null, listing.GetProperty("commit").ValueKind);
            var entries = listing.GetProperty("entries").EnumerateArray()
                .ToDictionary(entry => entry.GetProperty("name").GetString()!, entry => entry.GetProperty("type").GetString());
            Assert.Equal("file", entries["notes.txt"]);
            Assert.Equal("directory", entries["docs"]);
            Assert.Equal("symlink", entries["outside"]);
            Assert.False(entries.ContainsKey(".git"), "the worktree's .git link is not content");
            Assert.Equal(["alias.txt", "docs", "notes.txt", "outside"], entries.Keys.Where(name => !name.StartsWith('.')).ToArray());
            var file = await GetJsonAsync(harness, $"/api/projects/{project}/file?path=notes.txt&{at}");
            Assert.Equal(("not committed\n", 14L), (file.GetProperty("content").GetString(), file.GetProperty("size").GetInt64()));
            Assert.Equal("# X\n", (await GetJsonAsync(harness, $"/api/projects/{project}/file?path=docs/x.md&{at}")).GetProperty("content").GetString());
            // No symbolic link is followed, at the leaf or in between, and git's metadata stays out.
            await GetJsonAsync(harness, $"/api/projects/{project}/file?path=alias.txt&{at}", HttpStatusCode.NotFound);
            await GetJsonAsync(harness, $"/api/projects/{project}/files?path=outside&{at}", HttpStatusCode.NotFound);
            await GetJsonAsync(harness, $"/api/projects/{project}/file?path=outside/hostname&{at}", HttpStatusCode.NotFound);
            await GetJsonAsync(harness, $"/api/projects/{project}/file?path=.git&{at}", HttpStatusCode.NotFound);
            await GetJsonAsync(harness, $"/api/projects/{project}/files?ref=main&conversationId={conversation}", HttpStatusCode.BadRequest);
            await GetJsonAsync(harness, $"/api/projects/{project}/files?ref=worktree&conversationId={Guid.NewGuid()}", HttpStatusCode.NotFound);
            await GetJsonAsync(harness, $"/api/projects/{project}/files?ref=worktree", HttpStatusCode.BadRequest);
            File.Delete(Path.Combine(worktree.ServerPath, "outside"));
            // The committed view is unchanged: the branch does not have the uncommitted file.
            Assert.DoesNotContain((await GetJsonAsync(harness, $"/api/projects/{project}/files?ref={branch.BranchName}")).GetProperty("entries")
                .EnumerateArray(), entry => entry.GetProperty("name").GetString() == "notes.txt");

            // A Plan-mode question asking to switch to Build is exposed for its one control.
            using (var plan = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "plan" }, Token))
                Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
            var question = await InsertPendingQuestionAsync(harness, agent, conversation,
                """{"prompt":"Switch to Build mode?","choices":[{"label":"Yes"},{"label":"Not yet"}],"intent":"request_build_mode"}""");
            async Task<Guid> BuildRequestAsync() => (await GetJsonAsync(harness, $"/api/conversations/{conversation}/coding"))
                .GetProperty("buildRequested").GetProperty("questionId").GetGuid();
            Assert.Equal(question, await BuildRequestAsync());
            Assert.NotNull((await SnapshotAsync(harness, conversation)).BuildRequested);
            // Another question opens beside it and changes nothing; a revised plan's request takes the control over.
            await InsertPendingQuestionAsync(harness, agent, conversation, """{"questions":[{"prompt":"Which parser?","choices":["A","B"]}]}""");
            Assert.Equal(question, await BuildRequestAsync());
            var revised = await InsertPendingQuestionAsync(harness, agent, conversation,
                """{"questions":[{"prompt":"Switch to Build mode with the revised plan?","choices":["Yes","Not yet"]}],"intent":"request_build_mode"}""");
            Assert.Equal(revised, await BuildRequestAsync());
            using (var build = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "build" }, Token))
                Assert.Equal(HttpStatusCode.OK, build.StatusCode);
            Assert.Null((await SnapshotAsync(harness, conversation)).BuildRequested);

            // The default branch of a local-only project renames (ref, HEAD and every conversation's base) while idle.
            var current = (await harness.Store.GetProjectAsync(harness.Owner.Id, project, Token))!;
            using (var invalid = await harness.Client.PutAsJsonAsync($"/api/projects/{project}/default-branch",
                       new { revision = current.Revision, name = "feature/x" }, Token))
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (var stale = await harness.Client.PutAsJsonAsync($"/api/projects/{project}/default-branch",
                       new { revision = current.Revision + 5, name = "trunk" }, Token))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var busy = await AdmitTurnAsync(harness, conversation, "Busy");
            using (var refused = await harness.Client.PutAsJsonAsync($"/api/projects/{project}/default-branch",
                       new { revision = current.Revision, name = "trunk" }, Token))
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            await FinishRunAsync(harness, busy);
            // An open project terminal is active work too.
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var terminal = new NpgsqlCommand("""
                    INSERT INTO coding_terminals(id, owner_user_id, conversation_id, agent_id, mode)
                    VALUES (@id, @owner, @conversation, @agent, 'build');
                    """, connection);
                terminal.Parameters.AddWithValue("id", Guid.NewGuid());
                terminal.Parameters.AddWithValue("owner", harness.Owner.Id);
                terminal.Parameters.AddWithValue("conversation", conversation);
                terminal.Parameters.AddWithValue("agent", agent);
                await terminal.ExecuteNonQueryAsync(Token);
            }
            using (var terminalOpen = await harness.Client.PutAsJsonAsync($"/api/projects/{project}/default-branch",
                       new { revision = current.Revision, name = "trunk" }, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, terminalOpen.StatusCode);
                Assert.Contains("open terminal", (await Json(terminalOpen)).GetProperty("error").GetString());
            }
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var closed = new NpgsqlCommand("DELETE FROM coding_terminals WHERE conversation_id = @conversation;", connection);
                closed.Parameters.AddWithValue("conversation", conversation);
                await closed.ExecuteNonQueryAsync(Token);
            }
            using (var renamed = await harness.Client.PutAsJsonAsync($"/api/projects/{project}/default-branch",
                       new { revision = current.Revision, name = "trunk" }, Token))
            {
                Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
                var body = await Json(renamed);
                Assert.Equal(("trunk", current.Revision + 1), (body.GetProperty("defaultBranch").GetString(), body.GetProperty("revision").GetInt64()));
            }
            var projectRoot = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            Assert.Equal("refs/heads/trunk", await GitAsync(harness, projectRoot, "symbolic-ref", "HEAD"));
            Assert.Equal(current.MainCommit, await harness.Service.Engine.ResolveAsync(projectRoot, "refs/heads/trunk", Token));
            Assert.Null(await harness.Service.Engine.ResolveAsync(projectRoot, "refs/heads/main", Token));
            var state = await GetJsonAsync(harness, $"/api/conversations/{conversation}/coding");
            Assert.Equal("trunk", state.GetProperty("base").GetString());
            Assert.Empty(state.GetProperty("git").GetProperty("invariantViolations").EnumerateArray());
            Assert.Equal(0, Assert.Single((await GetJsonAsync(harness, $"/api/projects/{project}/conversations")).EnumerateArray())
                .GetProperty("behind").GetInt32());

            // With a GitHub upstream the default branch is its mirror and is renamed on GitHub instead.
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var upstream = new NpgsqlCommand("""
                    INSERT INTO project_upstreams(project_id, owner_user_id, repository_owner, repository_name, default_branch, branch_prefix)
                    VALUES (@project, @owner, 'octo', 'widgets', 'trunk', 'harness/demo/');
                    """, connection);
                upstream.Parameters.AddWithValue("project", project);
                upstream.Parameters.AddWithValue("owner", harness.Owner.Id);
                await upstream.ExecuteNonQueryAsync(Token);
            }
            using (var mirrored = await harness.Client.PutAsJsonAsync($"/api/projects/{project}/default-branch",
                       new { revision = current.Revision + 1, name = "main" }, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, mirrored.StatusCode);
                Assert.Contains("GitHub upstream", (await Json(mirrored)).GetProperty("error").GetString());
            }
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

            // An edit names its own (ordinary) context here too: after a later run of another context (a scheduled
            // occurrence) the edit, whose files are restored before its admission, is not refused for a context
            // choice it has no way to give.
            Guid rewritten;
            using (var runs = await harness.Client.GetAsync($"/api/conversations/{conversation}/runs", Token))
                rewritten = (await Json(runs)).EnumerateArray().Last().GetProperty("id").GetGuid();
            await File.WriteAllTextAsync(file, "rewritten\n", Token);
            Assert.NotNull(await harness.Service.CommitTurnAsync(worktree, harness.Owner.Id, rewritten, Token));
            await FinishRunAsync(harness, rewritten);
            var isolated = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var occurrence = new NpgsqlCommand($"""
                    INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                    SELECT '{isolated:D}', owner_user_id, id, 'isolated', '{isolated:D}' FROM conversations WHERE id=@conversation;
                    INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,created_at)
                    SELECT '{isolated:D}', owner_user_id, id, '{isolated:D}', 'succeeded', clock_timestamp()+interval '1 hour'
                    FROM conversations WHERE id=@conversation;
                    """, connection);
                occurrence.Parameters.AddWithValue("conversation", conversation);
                await occurrence.ExecuteNonQueryAsync(Token);
            }
            using (var unscoped = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/turns", new { content = "Which context?" }, Token))
                Assert.Contains("scope_selection_required", await unscoped.Content.ReadAsStringAsync(Token));
            var (afterOccurrence, scoped) = await EditAsync(rewritten, "Write other notes", "edit-after-occurrence");
            Assert.True(afterOccurrence == HttpStatusCode.Accepted, scoped.ToString());
            Assert.False(File.Exists(file));
            Assert.Equal("ordinary", await ScalarAsync($"""
                SELECT scope.kind FROM runs r JOIN execution_scopes scope ON scope.id=r.execution_scope_id
                WHERE r.id='{scoped.GetProperty("run").GetProperty("id").GetGuid():D}'
                """));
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
            // A subagent still working keeps the Build access its run started with, so Plan is refused until it settles
            // (as a rewind is); returning to Build is never held up by one.
            Guid parentRun = Guid.NewGuid(), tool = Guid.NewGuid(), child = Guid.NewGuid(), task = Guid.NewGuid();
            await using (var memberDb = new NpgsqlConnection(harness.ConnectionString))
            {
                await memberDb.OpenAsync(Token);
                await using var member = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at)
                        VALUES (@parent_run, @owner, @parent, 'succeeded', clock_timestamp());
                    INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                            provider_call_id, command, status, exit_code, started_at, completed_at)
                        VALUES (@tool, @owner, @agent, @parent, @parent_run, 1, 1, 'call_1', 'subagent_create', 'succeeded', 0,
                            clock_timestamp(), clock_timestamp());
                    INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@child, @owner, @agent, '[Subagent] Child');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@task, @owner, @child, 'queued');
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id)
                        VALUES(@task,@owner,@parent,@parent,@child,'task-1','Child',@tool);
                    INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id,
                            child_conversation_id, member_id)
                        SELECT @task, @owner, @parent, @parent_run, execution_scope_id, @child, @task FROM runs WHERE id = @parent_run;
                    """, memberDb);
                member.Parameters.AddWithValue("parent_run", parentRun);
                member.Parameters.AddWithValue("owner", harness.Owner.Id);
                member.Parameters.AddWithValue("parent", conversation);
                member.Parameters.AddWithValue("tool", tool);
                member.Parameters.AddWithValue("agent", agent);
                member.Parameters.AddWithValue("child", child);
                member.Parameters.AddWithValue("task", task);
                await member.ExecuteNonQueryAsync(Token);
            }
            using (var working = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "plan", revision = 1 }, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, working.StatusCode);
                Assert.Contains("A subagent of this conversation, or a background command it started, is still working", (await Json(working)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            await using (var settleDb = new NpgsqlConnection(harness.ConnectionString))
            {
                await settleDb.OpenAsync(Token);
                await using var settle = new NpgsqlCommand("""
                    UPDATE runs SET status = 'cancelled', completed_at = clock_timestamp() WHERE id = @task;
                    UPDATE subagent_tasks SET settled_at = clock_timestamp() WHERE id = @task;
                    """, settleDb);
                settle.Parameters.AddWithValue("task", task);
                await settle.ExecuteNonQueryAsync(Token);
            }
            using (var plan = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "plan", revision = 1 }, Token))
            {
                Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
                Assert.Equal(2, (await Json(plan)).GetProperty("revision").GetInt64());
            }
            using (var stale = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "build", revision = 1 }, Token))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(CodingMode.Plan, (await harness.Store.FindCodingConversationAsync(harness.Owner.Id, conversation, Token))!.Mode);
            var resolver = harness.Factory.Services.GetRequiredService<ExecutionRootResolver>();
            var root = await resolver.ResolveAsync(harness.Owner.Id, agent, conversation, Token);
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
            var overlay = (await CodingOverlay.LoadAsync(connection, transaction, conversation, null, Token))!;
            Assert.False(overlay.Child);
            Assert.True((await CodingStore.CodingCatalogAsync(harness.ConnectionString, harness.Owner.Id, conversation, Token)).Coding);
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
            var measured = await maintenance.MeasureAsync(harness.Owner.Id, project, harness.Clock.GetUtcNow().UtcDateTime, Token);
            Assert.Equal(1, measured.Worktrees);
            Assert.True(measured.DependencyBytes >= 64 * 1024);
            Assert.True(measured.HistoryBytes > 0);

            var now = harness.Clock.GetUtcNow().UtcDateTime;
            Assert.Equal(0, await maintenance.ReclaimAsync(harness.Owner.Id, project, now.AddDays(13), Token));
            Assert.True(Directory.Exists(Path.Combine(worktree, "node_modules")));
            Assert.Equal(1, await maintenance.ReclaimAsync(harness.Owner.Id, project, now.AddDays(15), Token));
            Assert.False(Directory.Exists(Path.Combine(worktree, "node_modules")));
            Assert.True(File.Exists(Path.Combine(worktree, ".gitignore")));
            Assert.Equal(0, await maintenance.ReclaimAsync(harness.Owner.Id, project, now.AddDays(16), Token));

            // The lease loop runs due tasks and records their results.
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var due = new NpgsqlCommand("UPDATE coding_maintenance SET due_at = @now WHERE project_id = @project", connection);
                due.Parameters.AddWithValue("now", now.AddMinutes(-1));
                due.Parameters.AddWithValue("project", project);
                await due.ExecuteNonQueryAsync(Token);
            }
            // A stopped environment is not claimed for: its due tasks stay due and untouched (no tree walk, no
            // deferral) until the environment runs again.
            var owners = (TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>();
            owners.Stopped = true;
            Assert.False(await maintenance.RunOneAsync(Token, project));
            await using (var connection = new NpgsqlConnection(harness.ConnectionString))
            {
                await connection.OpenAsync(Token);
                await using var untouched = new NpgsqlCommand(
                    "SELECT count(*) FROM coding_maintenance WHERE project_id = @project AND (due_at > @now OR lease_id IS NOT NULL)", connection);
                untouched.Parameters.AddWithValue("now", now);
                untouched.Parameters.AddWithValue("project", project);
                Assert.Equal(0L, await untouched.ExecuteScalarAsync(Token));
            }
            owners.Stopped = false;
            var ran = 0;
            while (ran < 50 && await maintenance.RunOneAsync(Token, project)) ran++;
            Assert.True(ran >= 5);
            using var storage = await harness.Client.GetAsync($"/api/projects/{project}/storage", Token);
            var body = await Json(storage);
            Assert.True(body.GetProperty("measurement").GetProperty("historyBytes").GetInt64() > 0);
            Assert.NotEqual(JsonValueKind.Null, body.GetProperty("disk").ValueKind);
            Assert.False(body.GetProperty("refreshRequested").GetBoolean());

            // Check now (refresh without measure) leaves the measurement's schedule alone; refresh alone, or measure, brings it forward.
            async Task<bool> MeasureIsDueAsync(bool postpone)
            {
                await using var connection = new NpgsqlConnection(harness.ConnectionString);
                await connection.OpenAsync(Token);
                await using var command = new NpgsqlCommand((postpone
                    ? "UPDATE coding_maintenance SET due_at = clock_timestamp() + interval '1 hour' WHERE project_id = @project AND task = 'measure';"
                    : "") + "SELECT due_at <= clock_timestamp() FROM coding_maintenance WHERE project_id = @project AND task = 'measure';", connection);
                command.Parameters.AddWithValue("project", project);
                return (bool)(await command.ExecuteScalarAsync(Token))!;
            }
            foreach (var (query, scheduled) in new[] { ("refresh=true&measure=false", false), ("refresh=true", true), ("measure=true", true) })
            {
                Assert.False(await MeasureIsDueAsync(postpone: true));
                using var read = await harness.Client.GetAsync($"/api/projects/{project}/storage?{query}", Token);
                Assert.Equal(scheduled, (await Json(read)).GetProperty("refreshRequested").GetBoolean());
                Assert.Equal(scheduled, await MeasureIsDueAsync(postpone: false));
            }
        }

        [PostgreSqlFact]
        public async Task AClaimedConversationRefusesTurnsAndRewindsUntilItsClaimSettles()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-git-claim");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            Guid claim;
            await using (var claiming = await harness.Store.BeginAsync(harness.Owner.Id, Token))
            {
                claim = await CodingStore.ClaimGitOperationAsync(claiming.Connection, claiming.Transaction, harness.Owner.Id, conversation, Token);
                await claiming.CommitAsync(Token);
            }
            using (var turn = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/turns", new { content = "Held" }, Token))
                Assert.Equal(HttpStatusCode.Conflict, turn.StatusCode);
            await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.RedoAsync(harness.Owner.Id, conversation, Token));
            // A restart releases what a crash left; the holder then finds its claim gone.
            await harness.Store.ReleaseInterruptedClaimsAsync(harness.Owner.Id, Token);
            await using (var settling = await harness.Store.BeginAsync(harness.Owner.Id, Token))
                Assert.False(await CodingStore.SettleGitOperationAsync(settling.Connection, settling.Transaction, conversation, claim, Token));
            await AdmitTurnAsync(harness, conversation, "Admitted after the claim");
        }

        [PostgreSqlFact]
        public async Task AWorktreeClaimedForRemovalRefusesTurnsAndAnActiveOneCannotBeClaimed()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-worktree-claim");
            var agent = await CreateAgentAsync(harness.Client);
            var (_, conversation) = await ProjectWithConversationAsync(harness, agent);
            var branch = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            var run = await AdmitTurnAsync(harness, conversation, "Working");
            Assert.False(await harness.Store.ClaimWorktreeAsync(harness.Owner.Id, conversation, "removing", "TRUE", _ => { }, () => false, Token));
            await FinishRunAsync(harness, run);
            Assert.False(await harness.Store.ClaimWorktreeAsync(harness.Owner.Id, conversation, "removing", "TRUE", _ => { }, () => true, Token));
            Assert.True(await harness.Store.ClaimWorktreeAsync(harness.Owner.Id, conversation, "removing", "TRUE", _ => { }, () => false, Token));
            var claimed = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Equal("removing", claimed.WorktreeState);
            await Assert.ThrowsAsync<CodingWorktreeUnavailableException>(() => harness.Service.EnsureWorktreeAsync(claimed, Token));
            await harness.Store.SetWorktreeStateAsync(harness.Owner.Id, conversation, "present", null, Token);
            Assert.True(await harness.Store.ClaimWorktreeAsync(harness.Owner.Id, conversation, "reclaiming", "TRUE", _ => { }, () => false, Token));
            // No holder of the lane is left: a starting turn settles the mark and proceeds.
            var reclaiming = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Equal("present", (await harness.Service.EnsureWorktreeAsync(reclaiming, Token)).WorktreeState);
            Assert.Equal(branch.ConversationId, reclaiming.ConversationId);
        }

        [PostgreSqlFact]
        public async Task AnInterruptedDefaultBranchRenameFollowsTheRepository()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-rename-claim");
            var agent = await CreateAgentAsync(harness.Client);
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var projectRoot = ExecRootDescriptor.Project(harness.Owner.Id, agent, project);
            async Task MarkAsync(string target)
            {
                await using var ownerDb = await harness.Store.ScopeAsync(harness.Owner.Id, Token);
                await using var mark = new NpgsqlCommand(
                    "UPDATE projects SET renaming_default_branch = @target WHERE id = @id;", ownerDb.Connection);
                mark.Parameters.AddWithValue("target", target);
                mark.Parameters.AddWithValue("id", project);
                await mark.ExecuteNonQueryAsync(Token);
            }
            // The crash came before git: the row keeps its name and the mark goes.
            await MarkAsync("trunk");
            var marked = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Equal("trunk", marked.RenamingDefaultBranch);
            await harness.Service.EnsureNotRenamingAsync(marked, Token);
            var kept = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Null(kept.RenamingDefaultBranch);
            Assert.Equal("main", kept.DefaultBranch);
            // The crash came after git: the row follows the repository.
            await MarkAsync("trunk");
            await GitAsync(harness, projectRoot, "branch", "-m", "main", "trunk");
            await harness.Service.FinishInterruptedRenameAsync(harness.Owner.Id, project, Token);
            var moved = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Null(moved.RenamingDefaultBranch);
            Assert.Equal("trunk", moved.DefaultBranch);
            // Maintenance tries a mark every pass, so it neither starts the owner's Pod nor counts as its activity.
            await MarkAsync("main");
            var owners = (TestOwnerRuntimes)harness.Factory.Services.GetRequiredService<IOwnerRuntimes>();
            var maintenance = harness.Factory.Services.GetRequiredService<CodingMaintenance>();
            var acquired = owners.AcquireAttempts;
            owners.Stopped = true;
            await maintenance.DiscardStaleCreationsAsync(Token);
            Assert.Equal("main", (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!.RenamingDefaultBranch);
            owners.Stopped = false;
            await maintenance.DiscardStaleCreationsAsync(Token);
            var settled = (await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!;
            Assert.Null(settled.RenamingDefaultBranch);
            Assert.Equal("trunk", settled.DefaultBranch);
            Assert.Equal(acquired, owners.AcquireAttempts);
        }
    }

    /// <summary>One of CodingProjectsPostgreSqlTests' groups: the user's own sync and milestones (checkpoints without a run).</summary>
    public sealed class CodingProjectsCases5
    {
        private sealed record Rig(Harness Harness, Guid Project, Guid Conversation, CodingWorktree Worktree, string File)
        {
            // One committed turn of the conversation that writes `content` to its notes file.
            internal async Task<CodingCheckpoint> TurnAsync(string content)
            {
                var run = await AdmitTurnAsync(Harness, Conversation, content);
                await System.IO.File.WriteAllTextAsync(File, content + "\n", Token);
                var turn = (await Harness.Service.CommitTurnAsync(Worktree, Harness.Owner.Id, run, Token))!;
                await FinishRunAsync(Harness, run);
                return turn;
            }

            // Another conversation of the project commits `path` and the default branch moves to that commit.
            internal async Task<Guid> AdvanceMainAsync(string path, string content)
            {
                using var created = await Harness.Client.PostAsJsonAsync($"/api/projects/{Project}/conversations", new { title = "Elsewhere" }, Token);
                var other = (await Json(created)).GetProperty("conversation").GetProperty("conversationId").GetGuid();
                var worktree = Harness.Service.Worktree((await Harness.Store.GetBranchAsync(Harness.Owner.Id, other, Token))!);
                var run = await AdmitTurnAsync(Harness, other, "Change " + path);
                await System.IO.File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, path), content, Token);
                var turn = (await Harness.Service.CommitTurnAsync(worktree, Harness.Owner.Id, run, Token))!;
                await FinishRunAsync(Harness, run);
                await GitAsync(Harness, worktree.Branch.ProjectRoot, "update-ref", "refs/heads/main", turn.CommitSha);
                return other;
            }

            internal async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string tail, object? body = null)
            {
                using var response = body is null
                    ? await Harness.Client.PostAsync($"/api/conversations/{Conversation}/{tail}", null, Token)
                    : await Harness.Client.PostAsJsonAsync($"/api/conversations/{Conversation}/{tail}", body, Token);
                return (response.StatusCode, await Json(response));
            }

            internal async Task SetModeAsync(string mode)
            {
                using var response = await Harness.Client.PutAsJsonAsync($"/api/conversations/{Conversation}/coding/mode", new { mode }, Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            internal Task<string> HeadAsync() => Harness.Service.Engine.HeadAsync(Worktree.Root, Token);
        }

        private static async Task<Rig> RigAsync(Harness harness)
        {
            var agent = await CreateAgentAsync(harness.Client, "Ada");
            var (project, conversation) = await ProjectWithConversationAsync(harness, agent);
            var worktree = harness.Service.Worktree((await harness.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!);
            return new(harness, project, conversation, worktree, Path.Combine(worktree.ServerPath, "notes.txt"));
        }

        private static void AssertRefused(HttpStatusCode expected, string text, (HttpStatusCode Status, JsonElement Body) response)
        {
            Assert.Equal(expected, response.Status);
            Assert.Contains(text, response.Body.GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        [PostgreSqlFact]
        public async Task TheUsersSyncRebasesOntoTheBaseRecordsACheckpointWithoutARunAndUndoKeepsIt()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-user-sync");
            var rig = await RigAsync(harness);
            await rig.TurnAsync("one");
            await rig.AdvanceMainAsync("other.txt", "from main\n");
            var main = await GitAsync(harness, rig.Worktree.Root, "rev-parse", "refs/heads/main");

            // Refused while a turn is queued, in Plan mode and with uncommitted changes; each says what to do, and nothing moves.
            var queued = await AdmitTurnAsync(harness, rig.Conversation, "two");
            AssertRefused(HttpStatusCode.Conflict, "Cannot sync while the conversation has an active or queued turn", await rig.PostAsync("coding/sync"));
            await File.WriteAllTextAsync(rig.File, "two\n", Token);
            var turn2 = (await harness.Service.CommitTurnAsync(rig.Worktree, harness.Owner.Id, queued, Token))!;
            await FinishRunAsync(harness, queued);
            await rig.SetModeAsync("plan");
            AssertRefused(HttpStatusCode.Conflict, "Switch to Build first", await rig.PostAsync("coding/sync"));
            await rig.SetModeAsync("build");
            await File.WriteAllTextAsync(rig.File, "dirty\n", Token);
            AssertRefused(HttpStatusCode.Conflict, "Save a milestone in the Checkpoints pane (or send a message so the turn commits them), then sync", await rig.PostAsync("coding/sync"));
            await File.WriteAllTextAsync(rig.File, "two\n", Token);
            Assert.Equal(turn2.CommitSha, await rig.HeadAsync());

            // Clean: both turn commits now sit on main, main's file is in the worktree, and a sync checkpoint without a run
            // records the new tip, which was handed to the upstream push queue.
            var (status, synced) = await rig.PostAsync("coding/sync");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(("synced", 2, 0), (synced.GetProperty("status").GetString(), synced.GetProperty("ahead").GetInt32(), synced.GetProperty("behind").GetInt32()));
            var head = await rig.HeadAsync();
            Assert.NotEqual(turn2.CommitSha, head);
            Assert.Equal(main, await GitAsync(harness, rig.Worktree.Root, "rev-parse", "HEAD~2"));
            Assert.Equal("from main\n", await File.ReadAllTextAsync(Path.Combine(rig.Worktree.ServerPath, "other.txt"), Token));
            Assert.Equal("two\n", await File.ReadAllTextAsync(rig.File, Token));
            var checkpoint = (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!;
            Assert.Equal((CodingCheckpointKind.Sync, null, "Synced with main", head), (checkpoint.Kind, checkpoint.RunId, checkpoint.Label, checkpoint.CommitSha));
            Assert.Equal(head, await harness.Store.NotifiedTipAsync(harness.Owner.Id, rig.Conversation, Token));
            Assert.Null((await harness.Store.GetBranchAsync(harness.Owner.Id, rig.Conversation, Token))!.SyncOperation);
            var listed = (await GetJsonAsync(harness, $"/api/conversations/{rig.Conversation}/checkpoints")).GetProperty("checkpoints")[0];
            Assert.Equal(("sync", JsonValueKind.Null), (listed.GetProperty("kind").GetString(), listed.GetProperty("runId").ValueKind));

            // Again: nothing to do, and no second checkpoint.
            (status, synced) = await rig.PostAsync("coding/sync");
            Assert.Equal((HttpStatusCode.OK, "up_to_date"), (status, synced.GetProperty("status").GetString()));
            Assert.Equal(checkpoint.Id, (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!.Id);

            // The sync belongs to no turn: the conversation cannot rewind to it (its files can), and after another turn
            // /undo rewinds the transcript to the turn before it while the files and branch stay rebased.
            AssertRefused(HttpStatusCode.BadRequest, "This sync was made outside any turn, so only its files can be restored",
                await rig.PostAsync("rewind", new { checkpointId = checkpoint.Id, scope = "files_and_conversation" }));
            await rig.TurnAsync("three");
            var undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((checkpoint.Id, "files_and_conversation", turn2.RunId), (undo.Checkpoint.Id, undo.Rewind.Scope, undo.Rewind.TargetRunId));
            Assert.Equal("two\n", await File.ReadAllTextAsync(rig.File, Token));
            Assert.Equal(head, await rig.HeadAsync());
        }

        // A file git neither tracks nor captures (above the large-file bound, so the worktree counts as clean) stands where
        // the base branch adds one: the rebase fails without conflicts. The answer is a refusal with git's words, nothing
        // moved, and the sync works once the file is out of the way.
        [PostgreSqlFact]
        public async Task TheUsersSyncThatFailsWithoutConflictsIsRefusedChangesNothingAndCanBeRepeated()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-user-sync-failure");
            var rig = await RigAsync(harness);
            var turn = await rig.TurnAsync("one");
            await rig.AdvanceMainAsync("big.bin", "from main\n");
            var before = (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!;
            var blocking = Path.Combine(rig.Worktree.ServerPath, "big.bin");
            await using (var large = File.Create(blocking)) large.SetLength(GitEngine.LargeFileBytes + 1);

            var (status, body) = await rig.PostAsync("coding/sync");
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.False(body.TryGetProperty("code", out _));
            var error = body.GetProperty("error").GetString();
            Assert.Contains("Syncing with main failed and nothing was changed", error, StringComparison.Ordinal);
            Assert.Contains("big.bin", error, StringComparison.Ordinal);
            Assert.Contains("move or delete them and sync again", error, StringComparison.Ordinal);
            Assert.Equal(turn.CommitSha, await rig.HeadAsync());
            Assert.Equal("one\n", await File.ReadAllTextAsync(rig.File, Token));
            Assert.Equal(GitEngine.LargeFileBytes + 1, new FileInfo(blocking).Length);
            // Index and tracked files are HEAD's, no rebase is in progress and the worktree is on its branch (the guard's
            // only finding is this test's own move of main).
            Assert.Equal("", await GitAsync(harness, rig.Worktree.Root, "status", "--porcelain", "--untracked-files=no"));
            Assert.False(GitEngine.SyncInProgress(rig.Worktree.ServerAdministration, merge: false));
            Assert.Equal(["main_rewritten"], (await harness.Service.CheckInvariantsAsync(rig.Worktree, Token)).Select(violation => violation.Code));
            Assert.Null((await harness.Store.GetBranchAsync(harness.Owner.Id, rig.Conversation, Token))!.SyncOperation);
            Assert.Equal(before.Id, (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!.Id);

            // The claim is released: with the file gone the same sync succeeds.
            File.Delete(blocking);
            (status, body) = await rig.PostAsync("coding/sync");
            Assert.Equal((HttpStatusCode.OK, "synced"), (status, body.GetProperty("status").GetString()));
            Assert.Equal("from main\n", await File.ReadAllTextAsync(blocking, Token));
            Assert.Equal("one\n", await File.ReadAllTextAsync(rig.File, Token));
        }

        // T1, the user's own milestone or sync, T2, /undo: the files and branch are the milestone's or the sync's (how they
        // were when T2 started), not T1's, and the transcript is rewound to T1 as without it.
        [PostgreSqlTheory]
        [InlineData("milestone")]
        [InlineData("sync")]
        public async Task UndoKeepsTheUsersMilestoneOrSyncMadeBeforeTheUndoneTurn(string kind)
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-own-" + kind);
            var rig = await RigAsync(harness);
            var turn1 = await rig.TurnAsync("one");
            var other = Path.Combine(rig.Worktree.ServerPath, "other.txt");
            if (kind == "milestone")
            {
                await File.WriteAllTextAsync(other, "mine\n", Token);
                Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("checkpoints", new { label = "Mine" })).Status);
            }
            else
            {
                await rig.AdvanceMainAsync("other.txt", "mine\n");
                Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("coding/sync")).Status);
            }
            var own = (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!;
            Assert.Equal((kind, null, await rig.HeadAsync()), (CodingCheckpoint.KindName(own.Kind), own.RunId, own.CommitSha));
            // Its ref is a checkpoint ref like every other, which is what retention deletes by prefix.
            Assert.Equal(GitEngine.CheckpointRef(rig.Conversation, own.Id), own.RefName);
            Assert.Contains(own.RefName, await harness.Service.Engine.ListRefsAsync(rig.Worktree.Branch.ProjectRoot,
                $"refs/harness/checkpoints/{rig.Conversation:D}/", Token));
            var turn2 = await rig.TurnAsync("two");
            await File.WriteAllTextAsync(other, "by turn two\n", Token);
            Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("checkpoints", new { label = "After two" })).Status);
            var after = await rig.HeadAsync();

            async Task AssertAtOwnAsync()
            {
                Assert.Equal(own.CommitSha, await rig.HeadAsync());
                Assert.Equal("one\n", await File.ReadAllTextAsync(rig.File, Token));
                Assert.Equal("mine\n", await File.ReadAllTextAsync(other, Token));
                var open = await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token);
                Assert.Equal((own.Id, "files_and_conversation"), (open?.CheckpointId, open?.Scope));
            }
            var undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((own.Id, "files_and_conversation", turn1.RunId, own.CommitSha),
                (undo.Checkpoint.Id, undo.Rewind.Scope, undo.Rewind.TargetRunId, undo.ResetTo));
            await AssertAtOwnAsync();

            // Nothing earlier: only the branch start precedes turn one, and a files-only restore would drop the open rewind.
            var nothing = await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token));
            Assert.Contains("Nothing earlier to undo", nothing.Message, StringComparison.Ordinal);
            await AssertAtOwnAsync();

            // Redo returns turn two and what followed it; undo again is the same step.
            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(after, await rig.HeadAsync());
            Assert.Equal(("two\n", "by turn two\n"), (await File.ReadAllTextAsync(rig.File, Token), await File.ReadAllTextAsync(other, Token)));
            Assert.Null(await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token));
            await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            await AssertAtOwnAsync();

            // The next message hides exactly turn two; the files stay.
            await AdmitTurnAsync(harness, rig.Conversation, "three");
            Assert.Equal([turn2.RunId!.Value], await HiddenRunsAsync(harness, rig.Conversation));
            Assert.Equal(own.CommitSha, await rig.HeadAsync());
            Assert.Equal("mine\n", await File.ReadAllTextAsync(other, Token));
        }

        // T1, T2, /undo, then the user's own milestone or sync: the branch moved on from the tip the rewind left, so a redo
        // would drop that commit. The redo ends (as a turn ends it) instead of being offered and refused for good; the banner
        // still names the rewind, which the next message applies, hiding T2 and keeping the files.
        [PostgreSqlTheory]
        [InlineData("milestone")]
        [InlineData("sync")]
        public async Task TheUsersMilestoneOrSyncDuringAnOpenRewindEndsItsRedo(string kind)
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-rewind-then-own-" + kind);
            var rig = await RigAsync(harness);
            await rig.TurnAsync("one");
            var turn2 = await rig.TurnAsync("two");
            await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            var open = await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(("files_and_conversation", true), (open?.Scope, open?.Redoable));

            var other = Path.Combine(rig.Worktree.ServerPath, "other.txt");
            if (kind == "milestone")
            {
                await File.WriteAllTextAsync(other, "mine\n", Token);
                Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("checkpoints", new { label = "Mine" })).Status);
            }
            else
            {
                await rig.AdvanceMainAsync("other.txt", "mine\n");
                Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("coding/sync")).Status);
            }
            var tip = await rig.HeadAsync();

            var pending = (await GetJsonAsync(harness, $"/api/conversations/{rig.Conversation}/coding")).GetProperty("pendingRewind");
            Assert.Equal((open!.RewindId, false), (pending.GetProperty("rewindId").GetGuid(), pending.GetProperty("redoable").GetBoolean()));
            var refused = await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token));
            Assert.Contains("you synced or saved a milestone since", refused.Message, StringComparison.Ordinal);
            Assert.Equal(tip, await rig.HeadAsync());
            Assert.Equal("mine\n", await File.ReadAllTextAsync(other, Token));

            await AdmitTurnAsync(harness, rig.Conversation, "three");
            Assert.Equal([turn2.RunId!.Value], await HiddenRunsAsync(harness, rig.Conversation));
            Assert.Null(await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token));
            Assert.Equal(tip, await rig.HeadAsync());
        }

        // Stepping: with a milestone before each of two turns, each /undo lands on the milestone before the turn it undoes,
        // /redo returns one step, and a milestone before the first turn is kept by a files-only restore.
        [PostgreSqlFact]
        public async Task SteppedUndoAndRedoLandOnTheMilestoneBeforeEachUndoneTurn()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-own-steps");
            var rig = await RigAsync(harness);
            var other = Path.Combine(rig.Worktree.ServerPath, "other.txt");
            async Task<CodingCheckpoint> MilestoneAsync(string content)
            {
                await File.WriteAllTextAsync(other, content + "\n", Token);
                Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("checkpoints", new { label = content })).Status);
                return (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!;
            }
            async Task AssertAtAsync(CodingCheckpoint milestone, string notes, string mine)
            {
                Assert.Equal(milestone.CommitSha, await rig.HeadAsync());
                Assert.Equal((notes + "\n", mine + "\n"), (await File.ReadAllTextAsync(rig.File, Token), await File.ReadAllTextAsync(other, Token)));
                Assert.Equal(milestone.Id, (await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token))?.CheckpointId);
            }
            await MilestoneAsync("before one");
            var turn1 = await rig.TurnAsync("one");
            var second = await MilestoneAsync("before two");
            var turn2 = await rig.TurnAsync("two");
            var third = await MilestoneAsync("before three");
            var turn3 = await rig.TurnAsync("three");

            var undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((third.Id, turn2.RunId), (undo.Checkpoint.Id, undo.Rewind.TargetRunId));
            await AssertAtAsync(third, "two", "before three");
            undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((second.Id, turn1.RunId), (undo.Checkpoint.Id, undo.Rewind.TargetRunId));
            await AssertAtAsync(second, "one", "before two");
            await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token));

            // One redo: the first undo is open again, files and transcript both at turn two; undo from there repeats the step.
            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            await AssertAtAsync(third, "two", "before three");
            await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            await AssertAtAsync(second, "one", "before two");
            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(turn3.CommitSha, await rig.HeadAsync());
            Assert.Null(await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token));

            // Undo twice and send: turns two and three are hidden, turn one stays, and the files are the second milestone's.
            await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            var four = await rig.TurnAsync("four");
            Assert.Equal(new[] { turn2.RunId!.Value, turn3.RunId!.Value }.Order(), (await HiddenRunsAsync(harness, rig.Conversation)).Order());
            Assert.Equal("before two\n", await File.ReadAllTextAsync(other, Token));

            // Undo of turn four returns to the same milestone (the rewind before it restored the files to it); then only the
            // branch start precedes turn one, and the open rewind refuses a further step.
            undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((second.Id, turn1.RunId), (undo.Checkpoint.Id, undo.Rewind.TargetRunId));
            await AssertAtAsync(second, "one", "before two");
            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(four.CommitSha, await rig.HeadAsync());
        }

        // Only the branch start precedes the first turn: /undo restores files only, to the user's milestone made before
        // that turn when there is one, instead of to the branch start.
        [PostgreSqlFact]
        public async Task UndoOfTheFirstTurnRestoresFilesToTheMilestoneBeforeIt()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-own-first");
            var rig = await RigAsync(harness);
            var other = Path.Combine(rig.Worktree.ServerPath, "other.txt");
            await File.WriteAllTextAsync(other, "mine\n", Token);
            Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync("checkpoints", new { label = "Mine" })).Status);
            var own = (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!;
            await rig.TurnAsync("one");

            var undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((own.Id, "files", own.CommitSha), (undo.Checkpoint.Id, undo.Rewind.Scope, undo.ResetTo));
            Assert.Equal(own.CommitSha, await rig.HeadAsync());
            Assert.Equal("mine\n", await File.ReadAllTextAsync(other, Token));
            Assert.False(File.Exists(rig.File));
            Assert.Empty(await HiddenRunsAsync(harness, rig.Conversation));
        }

        // T1, T2, the user's own sync, /undo: the sync is the newest checkpoint, and the checkpoints before it name the
        // commits the rebase replaced. /undo still steps back one turn, to turn one as it is on the synced branch: the
        // base branch's commit stays under it, files and branch agree, and /redo returns turn two.
        [PostgreSqlFact]
        public async Task UndoAfterTheUsersSyncStepsBackOneTurnOnTheSyncedBranchAndRedoReturnsIt()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-after-sync");
            var rig = await RigAsync(harness);
            var other = Path.Combine(rig.Worktree.ServerPath, "other.txt");
            var turn1 = await rig.TurnAsync("one");
            var turn2 = await rig.TurnAsync("two");
            await rig.AdvanceMainAsync("other.txt", "from main\n");
            var main = await GitAsync(harness, rig.Worktree.Root, "rev-parse", "refs/heads/main");
            Assert.Equal((HttpStatusCode.OK, "synced"), await SyncedAsync(rig));
            var synced = await rig.HeadAsync();
            var syncedTurn1 = await GitAsync(harness, rig.Worktree.Root, "rev-parse", synced + "~1");
            Assert.Equal(main, await GitAsync(harness, rig.Worktree.Root, "rev-parse", synced + "~2"));

            async Task AssertAtTurnOneAsync()
            {
                Assert.Equal(syncedTurn1, await rig.HeadAsync());
                Assert.Equal(("one\n", "from main\n"), (await File.ReadAllTextAsync(rig.File, Token), await File.ReadAllTextAsync(other, Token)));
                Assert.Equal("", await GitAsync(harness, rig.Worktree.Root, "status", "--porcelain"));
                var open = await harness.Store.PendingRewindAsync(harness.Owner.Id, rig.Conversation, Token);
                Assert.Equal((turn1.Id, "files_and_conversation"), (open?.CheckpointId, open?.Scope));
            }
            var undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal((turn1.Id, "files_and_conversation", turn1.RunId, syncedTurn1),
                (undo.Checkpoint.Id, undo.Rewind.Scope, undo.Rewind.TargetRunId, undo.ResetTo));
            await AssertAtTurnOneAsync();

            // Only the branch start precedes turn one, and a files-only restore would drop the open rewind.
            var nothing = await Assert.ThrowsAsync<CodingConflictException>(() => harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token));
            Assert.Contains("Nothing earlier to undo", nothing.Message, StringComparison.Ordinal);
            await AssertAtTurnOneAsync();

            // Redo returns turn two on the synced branch; undo again is the same step.
            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(synced, await rig.HeadAsync());
            Assert.Equal(("two\n", "from main\n"), (await File.ReadAllTextAsync(rig.File, Token), await File.ReadAllTextAsync(other, Token)));
            await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            await AssertAtTurnOneAsync();

            // The next message hides exactly turn two and builds on the synced turn one.
            await AdmitTurnAsync(harness, rig.Conversation, "three");
            Assert.Equal([turn2.RunId!.Value], await HiddenRunsAsync(harness, rig.Conversation));
            Assert.Equal(syncedTurn1, await rig.HeadAsync());
        }

        // T1, the user's own sync, /undo: only the branch start precedes turn one, so the files go to the start, which
        // after the sync is the base branch's commit the branch was put on, not the commit it was first cut from.
        [PostgreSqlFact]
        public async Task UndoOfTheOnlyTurnAfterTheUsersSyncGoesToTheSyncedBranchStart()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-undo-after-sync-first");
            var rig = await RigAsync(harness);
            var other = Path.Combine(rig.Worktree.ServerPath, "other.txt");
            await rig.TurnAsync("one");
            await rig.AdvanceMainAsync("other.txt", "from main\n");
            var main = await GitAsync(harness, rig.Worktree.Root, "rev-parse", "refs/heads/main");
            Assert.Equal((HttpStatusCode.OK, "synced"), await SyncedAsync(rig));
            var synced = await rig.HeadAsync();

            var undo = await harness.Service.UndoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(("files", main), (undo.Rewind.Scope, undo.ResetTo));
            Assert.Equal(main, await rig.HeadAsync());
            Assert.Equal("from main\n", await File.ReadAllTextAsync(other, Token));
            Assert.False(File.Exists(rig.File));
            Assert.Equal("", await GitAsync(harness, rig.Worktree.Root, "status", "--porcelain"));

            await harness.Service.RedoAsync(harness.Owner.Id, rig.Conversation, Token);
            Assert.Equal(synced, await rig.HeadAsync());
            Assert.Equal(("one\n", "from main\n"), (await File.ReadAllTextAsync(rig.File, Token), await File.ReadAllTextAsync(other, Token)));
        }

        private static async Task<(HttpStatusCode, string?)> SyncedAsync(Rig rig)
        {
            var (status, body) = await rig.PostAsync("coding/sync");
            return (status, body.TryGetProperty("status", out var value) ? value.GetString() : null);
        }

        private static async Task<List<Guid>> HiddenRunsAsync(Harness harness, Guid conversation)
        {
            await using var connection = new NpgsqlConnection(harness.ConnectionString);
            await connection.OpenAsync(Token);
            await using var hidden = new NpgsqlCommand(
                "SELECT id FROM runs WHERE conversation_id = @conversation AND transcript_hidden_by IS NOT NULL;", connection);
            hidden.Parameters.AddWithValue("conversation", conversation);
            var runs = new List<Guid>();
            await using var reader = await hidden.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) runs.Add(reader.GetGuid(0));
            return runs;
        }

        [PostgreSqlFact]
        public async Task TheUsersSyncThatConflictsChangesNothingAndNamesTheFilesAndAMissingWorktreeIsRefused()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-user-sync-conflict");
            var rig = await RigAsync(harness);
            var turn = await rig.TurnAsync("one");
            var other = await rig.AdvanceMainAsync("notes.txt", "from main\n");
            var before = (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!;

            var (status, body) = await rig.PostAsync("coding/sync");
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal("sync_conflicts", body.GetProperty("code").GetString());
            Assert.Equal(["notes.txt"], body.GetProperty("conflicts").EnumerateArray().Select(item => item.GetString()));
            Assert.Contains("nothing was changed", body.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Equal(turn.CommitSha, await rig.HeadAsync());
            Assert.Equal("one\n", await File.ReadAllTextAsync(rig.File, Token));
            Assert.Empty((await harness.Service.Engine.StatusAsync(rig.Worktree.Root, 10, Token)).Item1);
            // No rebase is left in progress and the worktree is on its branch (the guard's only finding is this test's own move of main).
            Assert.Equal(["main_rewritten"], (await harness.Service.CheckInvariantsAsync(rig.Worktree, Token)).Select(violation => violation.Code));
            Assert.Null((await harness.Store.GetBranchAsync(harness.Owner.Id, rig.Conversation, Token))!.SyncOperation);
            Assert.Equal(before.Id, (await harness.Store.LatestCheckpointAsync(harness.Owner.Id, rig.Conversation, Token))!.Id);
            // The claim is released: the next turn is admitted.
            await AdmitTurnAsync(harness, rig.Conversation, "Resolve it");

            // A worktree that was never created is not created for a sync; a removed one is refused as everywhere.
            async Task<(HttpStatusCode Status, JsonElement Body)> SyncInAsync(string state)
            {
                await using (var ownerDb = await harness.Store.ScopeAsync(harness.Owner.Id, Token))
                await using (var set = new NpgsqlCommand("UPDATE project_branches SET worktree_state = @state WHERE conversation_id = @id;", ownerDb.Connection))
                {
                    set.Parameters.AddWithValue("state", state);
                    set.Parameters.AddWithValue("id", other);
                    await set.ExecuteNonQueryAsync(Token);
                }
                using var response = await harness.Client.PostAsync($"/api/conversations/{other}/coding/sync", null, Token);
                return (response.StatusCode, await Json(response));
            }
            AssertRefused(HttpStatusCode.Conflict, "worktree is not created yet", await SyncInAsync("pending"));
            var removed = await SyncInAsync("removed");
            Assert.Equal((HttpStatusCode.Conflict, "worktree_removed"), (removed.Status, removed.Body.GetProperty("code").GetString()));
        }

        [PostgreSqlFact]
        public async Task TheUsersMilestoneCommitsUncommittedChangesHasNoRunAndRestoresFilesOnly()
        {
            SkipWithoutGit();
            await using var harness = await StartAsync("coding-user-milestone");
            var rig = await RigAsync(harness);
            await rig.TurnAsync("one");

            // Nothing uncommitted: the tool's answer, and no checkpoint. A label is one line of 1 to 200 characters.
            var (status, body) = await rig.PostAsync("checkpoints", new { label = "Nothing yet" });
            Assert.Equal((HttpStatusCode.OK, "no_changes", CodingService.NothingToSave, JsonValueKind.Null),
                (status, body.GetProperty("status").GetString(), body.GetProperty("note").GetString(), body.GetProperty("checkpoint").ValueKind));
            foreach (var label in new[] { "", "   ", new string('x', CodingSchema.MaximumCheckpointLabelLength + 1), "two\nlines" })
                AssertRefused(HttpStatusCode.BadRequest, "label must be one line of 1 to 200 characters", await rig.PostAsync("checkpoints", new { label }));
            AssertRefused(HttpStatusCode.BadRequest, "label must be one line", await rig.PostAsync("checkpoints", new { }));

            // Refused while a turn is queued and in Plan mode, where the tool is refused too.
            var queued = await AdmitTurnAsync(harness, rig.Conversation, "two");
            AssertRefused(HttpStatusCode.Conflict, "Cannot save a milestone while the conversation has an active or queued turn",
                await rig.PostAsync("checkpoints", new { label = "Busy" }));
            await FinishRunAsync(harness, queued);
            await rig.SetModeAsync("plan");
            AssertRefused(HttpStatusCode.Conflict, "Switch to Build first", await rig.PostAsync("checkpoints", new { label = "Planning" }));
            await rig.SetModeAsync("build");

            // Uncommitted work (what a closed terminal or a finished background command leaves) becomes a commit on the
            // branch under the trimmed label: a milestone checkpoint without a run, listed first, its tip queued upstream.
            await File.WriteAllTextAsync(rig.File, "milestone\n", Token);
            (status, body) = await rig.PostAsync("checkpoints", new { label = "  Parser works  " });
            Assert.Equal((HttpStatusCode.OK, "saved"), (status, body.GetProperty("status").GetString()));
            var saved = body.GetProperty("checkpoint");
            Assert.Equal(("milestone", JsonValueKind.Null, "Parser works", 1),
                (saved.GetProperty("kind").GetString(), saved.GetProperty("runId").ValueKind, saved.GetProperty("label").GetString(), saved.GetProperty("filesChanged").GetInt32()));
            var commit = saved.GetProperty("commit").GetString()!;
            Assert.Equal(commit, await rig.HeadAsync());
            Assert.Equal("Parser works", await GitAsync(harness, rig.Worktree.Root, "log", "-1", "--format=%s"));
            var message = await GitAsync(harness, rig.Worktree.Root, "log", "-1", "--format=%B");
            Assert.Contains($"Harness-Checkpoint: {saved.GetProperty("id").GetGuid():D}", message, StringComparison.Ordinal);
            Assert.DoesNotContain("Harness-Run", message, StringComparison.Ordinal);
            Assert.Empty((await harness.Service.Engine.StatusAsync(rig.Worktree.Root, 10, Token)).Item1);
            var listed = (await GetJsonAsync(harness, $"/api/conversations/{rig.Conversation}/checkpoints")).GetProperty("checkpoints")[0];
            Assert.Equal(saved.GetProperty("id").GetGuid(), listed.GetProperty("id").GetGuid());
            Assert.Equal(commit, await harness.Store.NotifiedTipAsync(harness.Owner.Id, rig.Conversation, Token));

            // After a later turn the conversation cannot rewind to the milestone (it belongs to no turn); its files can be
            // restored, which also takes the branch back to its commit.
            await rig.TurnAsync("three");
            var milestone = saved.GetProperty("id").GetGuid();
            AssertRefused(HttpStatusCode.BadRequest, "This milestone was made outside any turn, so only its files can be restored",
                await rig.PostAsync("rewind", new { checkpointId = milestone, scope = "files_and_conversation" }));
            (status, body) = await rig.PostAsync("rewind", new { checkpointId = milestone, scope = "files" });
            Assert.Equal((HttpStatusCode.OK, commit), (status, body.GetProperty("branchResetTo").GetString()));
            Assert.Equal("milestone\n", await File.ReadAllTextAsync(rig.File, Token));
            Assert.Equal(commit, await rig.HeadAsync());
        }
    }
}
