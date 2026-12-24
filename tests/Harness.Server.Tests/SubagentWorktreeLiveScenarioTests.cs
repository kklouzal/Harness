using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Release 4's isolated worktree members against a live TensorFold model, in coding mode, with the real run, wake and
/// subagent workers in process and real git (the managed sandbox path): the root creates two <c>isolation: worktree</c>
/// members that edit a small repository in parallel, waits for all, reviews each with <c>git_inspect diff ref</c> and
/// merges each with <c>git_sync start source</c>. In the conflict variant both change the same line: the root merges one,
/// and the other brings the root's branch into its own (<c>git_sync start source: parent</c>), resolves the conflict and is
/// merged after. Opt-in like <see cref="SubagentLiveScenarioTests"/> (provider chosen by environment:
/// <see cref="LiveProvider"/>). The requests avoid "in one turn": gemma4 in coding mode emits one call per response and
/// then re-created the first member to "do it in one turn" (release verification run 4). Prints activations, tokens and every tool call that failed, for the record.
/// </summary>
public sealed class SubagentWorktreeLiveScenarioTests(ITestOutputHelper output)
{
    private const string Greeting = "def greet(name):\n    return \"Hello, \" + name\n";
    private const string Numbers = "LIMIT = 10\n\n\ndef total(values):\n    return sum(values)\n";

    private const string ParallelRequest = """
        This repository has greeting.py and numbers.py. Use two isolated subagents that work in parallel, exactly as follows,
        and do not edit any file yourself.
        1. Create these two subagents with the subagent tool (one create call each, never more), each with isolation "worktree":
           - title "Greeting", prompt: "In greeting.py, make greet return "Hello, <name>!" (add an exclamation mark after the name). Edit only greeting.py, with the file tools."
           - title "Numbers", prompt: "In numbers.py, add a function square(x) that returns x * x at the end of the file. Edit only numbers.py, with the file tools."
           Once both exist, call subagent wait with for "all".
        2. When both reports have arrived, review each subagent's work with git_inspect (action diff, ref: its handle), then merge
           each into your branch with git_sync (action start, source: its handle).
        3. Reply with one line naming the files that changed.
        """;

    private const string ConflictRequest = """
        This repository has numbers.py, whose first line is LIMIT = 10. Use two isolated subagents that work in parallel,
        exactly as follows, and do not edit any file yourself.
        1. Create these two subagents with the subagent tool (one create call each, never more), each with isolation "worktree":
           - title "Limit", prompt: "In numbers.py, change the first line to LIMIT = 20. Edit only that line, with the file tools."
           - title "Square", prompt: "In numbers.py, change the first line to LIMIT = 15 and add a function square(x) that returns x * x at the end of the file. Use the file tools."
           Once both exist, call subagent wait with for "all".
        2. When both reports have arrived, merge the Limit subagent into your branch with git_sync (action start, source: its handle).
        3. Then merge the Square subagent the same way. Its change to the first line conflicts with the one you just merged: if
           git_sync reports conflicts, abort that sync (git_sync action abort) and send the Square subagent this message with
           subagent send: "Your branch conflicts with your parent's. Bring your parent's branch into yours with git_sync (action
           start, source: parent), resolve the conflict in numbers.py by keeping LIMIT = 20 and your square function, then
           git_sync action continue." Then subagent wait for all.
        4. When it reports, review its work with git_inspect (action diff, ref: its handle) and merge it with git_sync (action
           start, source: its handle).
        5. Reply with one line: the first line of numbers.py and whether square exists.
        """;

    [Fact]
    public Task TwoIsolatedMembersEditDifferentFilesAndTheRootMergesBoth() => RunAsync(ParallelRequest, root =>
    {
        var greeting = File.ReadAllText(Path.Combine(root, "greeting.py"));
        var numbers = File.ReadAllText(Path.Combine(root, "numbers.py"));
        Assert.Contains("!", greeting, StringComparison.Ordinal);
        Assert.Contains("def square(x)", numbers, StringComparison.Ordinal);
        Assert.StartsWith("LIMIT = 10\n", numbers, StringComparison.Ordinal);
    });

    [Fact]
    public Task TwoIsolatedMembersEditTheSameLineAndOneSyncsFromItsParent() => RunAsync(ConflictRequest, root =>
    {
        var numbers = File.ReadAllText(Path.Combine(root, "numbers.py"));
        Assert.StartsWith("LIMIT = 20\n", numbers, StringComparison.Ordinal);
        Assert.Contains("def square(x)", numbers, StringComparison.Ordinal);
        Assert.DoesNotContain("<<<<<<<", numbers, StringComparison.Ordinal);
    });

    private async Task RunAsync(string request, Action<string> verify)
    {
        var live = LiveProvider.Require();
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = live.Configuration(cs, $"subagent-worktree-live-{Guid.NewGuid():N}");
        var started = DateTime.UtcNow;
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        var managed = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-worktree-live-" + Guid.NewGuid().ToString("N"));
        var workspaces = TestWorkspaces.Create(managed);
        try
        {
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await live.PrepareDatabaseAsync(connection, token);
            }
            await using var factory = new DatabaseApplicationFactory(cs, owner, managed, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new SandboxedRuntime(workspaces)));
                live.ConfigureServices(services);
                services.AddHostedService<RunWorker>();
                services.AddHostedService<ConversationWakeWorker>();
                services.AddHostedService<SubagentWorker>();
                if (Environment.GetEnvironmentVariable("HARNESS_TEST_CAPTURE_DIR") is { Length: > 0 } capture)
                    services.AddHttpClient(OpenAiChatTransport.HttpClientName).AddHttpMessageHandler(() => new CaptureHandler(capture));
            });
            using var client = factory.CreateClient();
            factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
            await live.RegisterAsync(client, token);
            var agent = (await PostgresTestSupport.CreateConversation(client)).AgentId;
            // The repository: the agent workspace's seed directory, imported as the project's first commit.
            var seed = Path.Combine(workspaces.EnsureAgentWorkspace(owner.Id, agent), "seed");
            Directory.CreateDirectory(seed);
            await File.WriteAllTextAsync(Path.Combine(seed, "greeting.py"), Greeting, token);
            await File.WriteAllTextAsync(Path.Combine(seed, "numbers.py"), Numbers, token);
            var coding = factory.Services.GetRequiredService<CodingService>();
            var project = (await coding.CreateProjectAsync(owner.Id, "Live team " + Guid.NewGuid().ToString("N")[..6], "main", agent, null, null,
                agent, "seed", token)).Project;
            var root = (await coding.CreateConversationAsync(owner.Id, project, agent, "Lead", null, token)).Branch;
            await live.UseAsync(cs, root.ConversationId, token);
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{root.ConversationId}/turns",
                new { content = request, requestId = "worktree-live" }, token))
                Assert.Equal(System.Net.HttpStatusCode.Accepted, admitted.StatusCode);

            await QuietAsync(cs, TimeSpan.FromMinutes(15), token);
            await RecordAsync(cs, root.ConversationId, token);
            SubagentLiveScenarioTests.Record(output, $"Provider {live.Label}; wall {(DateTime.UtcNow - started).TotalSeconds:F0} s");
            verify(coding.Worktree((await coding.Store.GetBranchAsync(owner.Id, root.ConversationId, token))!).ServerPath);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            foreach (var file in Directory.EnumerateFiles(managed, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(managed, recursive: true);
        }
    }

    /// <summary>Waits until nothing is queued or running and no wake can start a run, for a quiet interval; false at the limit.</summary>
    internal static async Task<bool> QuietAsync(string cs, TimeSpan limit, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + limit;
        var quietSince = (DateTime?)null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            var busy = await ScalarAsync<bool>(cs, $"""
                SELECT EXISTS(SELECT 1 FROM runs WHERE status IN ('queued','running'))
                    OR EXISTS(SELECT 1 FROM subagent_tasks WHERE reported_at IS NULL)
                    OR EXISTS(SELECT 1 FROM conversation_wakes wake WHERE wake.delivered_at IS NULL AND wake.wake_at <= clock_timestamp()
                        AND {ConversationWakeStore.AutonomousWakeSql})
                """, token);
            if (busy) { quietSince = null; continue; }
            quietSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(12)) return true;
        }
        return false;
    }

    // Per conversation: activations, provider turns that called tools, tokens (each run's sum over all its provider calls, so
    // one activation's prompt tokens repeat the fixed prefix once per call) and its tool calls (name:action, ! for a failed
    // one); then each failed call with its arguments and error (the model's slips), the branch states and the final answer.
    private async Task RecordAsync(string cs, Guid root, CancellationToken token)
    {
        await using var read = new NpgsqlConnection(cs);
        await read.OpenAsync(token);
        await using (var summary = new NpgsqlCommand("""
            SELECT COALESCE(m.handle,'root'),count(DISTINCT r.id),COALESCE(sum(r.prompt_tokens),0),COALESCE(sum(r.completion_tokens),0),
                COALESCE(sum(extract(epoch FROM r.completed_at-r.started_at)),0)::numeric(10,1),
                (SELECT string_agg(te.provider_tool_name || ':' || COALESCE(CASE WHEN te.provider_arguments_json IS JSON OBJECT THEN te.provider_arguments_json::jsonb->>'action' ELSE '?' END,'')
                    || CASE WHEN te.status='succeeded' THEN '' ELSE '!' END, ' ' ORDER BY te.sequence)
                    FROM tool_executions te WHERE te.conversation_id=c.id),
                string_agg(DISTINCT r.status, ','),COALESCE(sum(r.cached_prompt_tokens),0),
                (SELECT count(DISTINCT te.provider_turn_id) FROM tool_executions te WHERE te.conversation_id=c.id)
            FROM conversations c JOIN runs r ON r.conversation_id=c.id LEFT JOIN team_members m ON m.conversation_id=c.id
            GROUP BY c.id,m.handle,m.created_at ORDER BY m.created_at NULLS FIRST;
            """, read))
        await using (var reader = await summary.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                SubagentLiveScenarioTests.Record(output, $"{reader.GetString(0)}: runs {reader.GetInt64(1)}, tool turns {reader.GetInt64(8)}, " +
                    $"prompt {reader.GetInt64(2)} (cached {reader.GetInt64(7)}), " +
                    $"completion {reader.GetInt64(3)}, run seconds {reader.GetDecimal(4)}, statuses {reader.GetString(6)}, " +
                    $"tools [{(reader.IsDBNull(5) ? "" : reader.GetString(5))}]");
        await using (var failed = new NpgsqlCommand("""
            SELECT COALESCE(m.handle,'root'),te.provider_tool_name,COALESCE(te.provider_arguments_json,''),te.status,
                COALESCE(te.error,te.provider_result_content,'')
            FROM tool_executions te LEFT JOIN team_members m ON m.conversation_id=te.conversation_id
            WHERE te.status<>'succeeded' OR te.provider_result_content LIKE '%conflict%' ORDER BY te.requested_at,te.sequence;
            """, read))
        await using (var reader = await failed.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                SubagentLiveScenarioTests.Record(output, $"  {reader.GetString(0)} {reader.GetString(1)} {reader.GetString(2)} -> {reader.GetString(3)}: " +
                    TextBounds.Truncate(reader.GetString(4).ReplaceLineEndings(" "), 300));
        await using (var branches = new NpgsqlCommand("""
            SELECT COALESCE(m.handle,'root'),b.branch_name,b.status,COALESCE(b.unmerged::text,'-')
            FROM project_branches b LEFT JOIN team_members m ON m.conversation_id=b.conversation_id ORDER BY b.created_at;
            """, read))
        await using (var reader = await branches.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                SubagentLiveScenarioTests.Record(output, $"  branch {reader.GetString(0)}: {reader.GetString(1)} {reader.GetString(2)} unmerged {reader.GetString(3)}");
        await using var final = new NpgsqlCommand("SELECT content FROM messages WHERE conversation_id=@c AND role='assistant' ORDER BY created_at DESC LIMIT 1", read);
        final.Parameters.AddWithValue("c", root);
        SubagentLiveScenarioTests.Record(output, "Final answer: " + (await final.ExecuteScalarAsync(token) as string ?? "(none)"));
    }

    private static async Task<T> ScalarAsync<T>(string cs, string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(token))!;
    }

    // Git as ManagedGitRuntime runs it, and exec in the same Landlock sandbox policy a worktree root gets (writable worktree,
    // read-only elsewhere), in this process: the members check their edits with commands, as they would in an owner's Pod.
    internal sealed class SandboxedRuntime(WorkspaceSettings workspaces) : IExecRuntime
    {
        private readonly ManagedGitRuntime _git = new(workspaces);
        public ExecFileFence? FileExecutionFence => _git.FileExecutionFence;
        public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken) => _git.GetPlaywrightOwnershipAsync(cancellationToken);
        public Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token) => _git.RunGitAsync(request, token);
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes)
        {
            var prepared = ExecSandboxRoots.Prepare(workspaces.EnsureOwner(root.OwnerUserId), root);
            return ExecTool.ExecuteAsync(command, prepared.WorkingDirectory, timeout, cancellationToken, executionId, policy: prepared.Policy);
        }
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit, CancellationToken cancellationToken) => _git.ExecuteInteractiveAsync(root, runId, arguments, activeSessionLimit, cancellationToken);
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken) => _git.ExecutePlaywrightAsync(agentId, runId, conversationId, arguments, cancellationToken);
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => _git.ReadInteractiveAsync(agentId, runId, sessionId, offset, waitSeconds, cancellationToken);
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
            _git.ListInteractiveSessionsAsync(agentId, runId, cancellationToken);
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Diagnostics (HARNESS_TEST_CAPTURE_DIR): each chat request body and its streamed response, as they arrive.
    private sealed class CaptureHandler(string directory) : DelegatingHandler
    {
        private int _sequence;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = Path.Combine(directory, $"{Interlocked.Increment(ref _sequence):D3}-{DateTime.UtcNow:HHmmss}");
            if (request.Content is not null) await File.WriteAllTextAsync(name + "-request.json", await request.Content.ReadAsStringAsync(cancellationToken), cancellationToken);
            var response = await base.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            var replaced = new StreamContent(new TeeStream(body, File.Create(name + "-response.txt")));
            foreach (var header in response.Content.Headers) replaced.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = replaced;
            return response;
        }
    }

    private sealed class TeeStream(Stream inner, Stream copy) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Tee(buffer.AsSpan(offset, inner.Read(buffer, offset, count)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            copy.Write(buffer.Span[..read]);
            copy.Flush();
            return read;
        }
        private int Tee(ReadOnlySpan<byte> data) { copy.Write(data); copy.Flush(); return data.Length; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); copy.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
