using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The sidecar's interactive endpoint logic in process: a real session manager and scope registry,
/// a python PTY relay that speaks the launcher's frame protocol around a real Bash, and real git.
/// Landlock is not applied on this path (the container check covers the sandbox).
/// </summary>
internal sealed class ManagedTerminalRuntime(WorkspaceSettings workspaces) : IExecRuntime, IAsyncDisposable
{
    private const string Relay = """
        import os, pty, select, signal, sys, time
        rows, columns = int(sys.argv[2]), int(sys.argv[3])
        def size(fd, r, c):
            import fcntl, struct, termios
            fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", r, c, 0, 0))
        pid, master = pty.fork()
        if pid == 0:
            # As the launcher does: a test runner started under nohup must not leave the shell deaf to the hangup.
            signal.signal(signal.SIGHUP, signal.SIG_DFL)
            os.execv("/bin/bash", ["/bin/bash", "--noprofile", "--norc", "-c", sys.argv[1]])
        size(master, rows, columns)
        # As the launcher does: a stop is signalled, then forced after a bounded wait. Bash can lose a hangup
        # that arrives while it is still starting, and an unforced stop would then never end.
        pending, sources, kill_at = b"", [0, master], None
        def stop():
            global kill_at
            os.kill(pid, signal.SIGHUP)
            if kill_at is None:
                kill_at = time.monotonic() + 2
        while master in sources:
            if kill_at is not None and time.monotonic() >= kill_at:
                os.kill(pid, signal.SIGKILL)
                kill_at = float("inf")
            wait = None if kill_at is None else max(0, min(kill_at - time.monotonic(), 2))
            readable, _, _ = select.select(sources, [], [], wait)
            if master in readable:
                try:
                    data = os.read(master, 8192)
                except OSError:
                    data = b""
                if data:
                    os.write(1, data)
                else:
                    sources.remove(master)
            if 0 in readable:
                chunk = os.read(0, 65536)
                if not chunk:
                    sources.remove(0)
                    stop()
                    continue
                pending += chunk
                while len(pending) >= 5 and len(pending) >= 5 + int.from_bytes(pending[1:5], "big"):
                    length = int.from_bytes(pending[1:5], "big")
                    operation, payload, pending = pending[0], pending[5:5 + length], pending[5 + length:]
                    if operation == 1:
                        os.write(master, payload)
                    elif operation == 2:
                        size(master, int.from_bytes(payload[0:2], "big"), int.from_bytes(payload[2:4], "big"))
                        os.kill(pid, signal.SIGWINCH)
                    elif operation == 3:
                        stop()
        _, status = os.waitpid(pid, 0)
        print("Harness interactive cleanup confirmed all owned descendants stopped.", file=sys.stderr)
        sys.exit(os.waitstatus_to_exitcode(status) & 0xff)
        """;

    private readonly ManagedGitRuntime _git = new(workspaces);
    private readonly TrackedFileExecutionRegistry _scopes = new(Guid.NewGuid());
    private InteractiveSessionManager? _sessions;
    private InteractiveSessionManager Sessions => _sessions ??= new(_scopes, (workspace, command, rows, columns) =>
    {
        var info = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workspace
        };
        foreach (var argument in new[] { "-u", "-c", Relay, command, rows.ToString(), columns.ToString() })
            info.ArgumentList.Add(argument);
        return info;
    });

    internal int ScopeCloses;

    public ExecFileFence? FileExecutionFence => _scopes.State().Fence;

    public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlaywrightOwnershipCatalog(FileExecutionFence!, []));

    public Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token) => _git.RunGitAsync(request, token);

    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
        Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();

    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId,
        ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) =>
        Sessions.ExecuteAsync(root.AgentId, runId, string.Empty, arguments, activeSessionLimit, cancellationToken, FileExecutionFence,
            arguments.Action == "start" ? () => ExecSandboxRoots.Prepare(workspaces.EnsureOwner(root.OwnerUserId), root) : null);

    public Task<InteractiveResult> StartWindowedInteractiveAsync(ExecRootDescriptor root, Guid scopeId, string command, int rows,
        int columns, CancellationToken cancellationToken) =>
        Sessions.ExecuteAsync(root.AgentId, scopeId, string.Empty,
            new("start", command, null, null, null, false, 0, rows, columns), 1, cancellationToken, FileExecutionFence,
            () => ExecSandboxRoots.Prepare(workspaces.EnsureOwner(root.OwnerUserId), root), InteractiveRetention.Window);

    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
        PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
        CancellationToken cancellationToken) => Sessions.ReadAsync(agentId, runId, sessionId, offset, waitSeconds, cancellationToken);

    /// <summary>When set, the next session listing is read and then held until this completes (ListHeld signals it).</summary>
    internal TaskCompletionSource? HoldNextList;
    internal TaskCompletionSource ListHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>When set, scope closes fail with it (an unconfirmed cleanup).</summary>
    internal Exception? CloseFailure;
    /// <summary>Introduce work between the locked mode checks, during the first confirmed terminal close.</summary>
    internal Func<Task>? BeforeNextClose;

    public async Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
        CancellationToken cancellationToken)
    {
        var sessions = Sessions.List(agentId, runId);
        if (Interlocked.Exchange(ref HoldNextList, null) is { } hold)
        {
            ListHeld.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken);
        }
        return sessions;
    }

    public async Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref ScopeCloses);
        if (Interlocked.Exchange(ref BeforeNextClose, null) is { } beforeClose) await beforeClose();
        if (CloseFailure is { } failure) throw failure;
        var response = await ExecRuntimeHost.JoinScopeCleanupAsync(
            _scopes.CloseForegroundScopeAsync(agentId, runId, cancellationToken), Sessions.CloseRunAsync(agentId, runId));
        Assert.True(response.ForegroundSettlementConfirmed);
    }

    public async Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
        await ExecRuntimeHost.JoinScopeCleanupAsync(_scopes.CloseAllForegroundAsync(cancellationToken), Sessions.CloseAllAsync());

    public async ValueTask DisposeAsync()
    {
        if (_sessions is not null) await _sessions.DisposeAsync();
        await _scopes.DisposeAsync();
    }
}

/// <summary>
/// Project terminals end to end: the API, the worktree shell and exec environment, window output
/// over SSE, the mode each terminal runs under, the Plan switch and rewind guards, deletion, the
/// per-conversation limit, and the sweep and startup recovery with a controlled clock.
/// </summary>
public sealed class CodingTerminalsPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Harness : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal required HttpClient Client { get; init; }
        internal required string Root { get; init; }
        internal required ControlledClock Clock { get; init; }
        internal required ManagedTerminalRuntime Runtime { get; init; }
        internal CodingTerminalService Terminals => Factory.Services.GetRequiredService<CodingTerminalService>();
        internal CodingService Service => Factory.Services.GetRequiredService<CodingService>();
        internal string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await Runtime.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id);
            if (Directory.Exists(Root))
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private static async Task<Harness> StartAsync(string prefix, bool recover = true)
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{prefix}-{Guid.NewGuid():N}", "Terminal fixture"));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-terminal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var clock = new ControlledClock(DateTimeOffset.UtcNow);
        var runtime = new ManagedTerminalRuntime(TestWorkspaces.Create(root));
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        var harness = new Harness { Owner = owner, Factory = factory, Client = factory.CreateClient(), Root = root, Clock = clock, Runtime = runtime };
        if (recover) await RecoverAsync(harness);
        return harness;
    }

    private static async Task RecoverAsync(Harness harness)
    {
        var readiness = harness.Factory.Services.GetRequiredService<ServerRecoveryReadiness>();
        readiness.MarkRunsRecovered();
        readiness.MarkJobsRecovered();
        await harness.Terminals.RecoverAsync(Token);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    private static async Task<(Guid Agent, Guid Project, Guid Conversation)> ConversationAsync(Harness harness)
    {
        using var agentResponse = await harness.Client.PostAsJsonAsync("/api/agents", new { name = "Coder", systemPrompt = "Code." }, Token);
        var agent = (await Json(agentResponse)).GetProperty("id").GetGuid();
        using var created = await harness.Client.PostAsJsonAsync("/api/projects",
            new { name = "Terminal " + Guid.NewGuid().ToString("N")[..6], defaultAgentId = agent }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
        using var conversation = await harness.Client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Shell work" }, Token);
        Assert.Equal(HttpStatusCode.Created, conversation.StatusCode);
        return (agent, project, (await Json(conversation)).GetProperty("conversation").GetProperty("conversationId").GetGuid());
    }

    private static string Terminals(Guid conversation) => $"/api/conversations/{conversation}/terminals";

    private static async Task<JsonElement> OpenAsync(Harness harness, Guid conversation, int columns = 100, int rows = 30)
    {
        using var response = await harness.Client.PostAsJsonAsync(Terminals(conversation), new { columns, rows }, Token);
        var body = await Json(response);
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        return body;
    }

    private static async Task TypeAsync(Harness harness, Guid conversation, Guid terminal, string text)
    {
        using var response = await harness.Client.PostAsJsonAsync($"{Terminals(conversation)}/{terminal}/input",
            new { data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) }, Token);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<string> OutputUntilAsync(Harness harness, Guid agent, Guid terminal, Guid session, string expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var text = new StringBuilder();
        long offset = 0;
        while (!text.ToString().Contains(expected, StringComparison.Ordinal))
        {
            var result = await harness.Runtime.ReadInteractiveAsync(agent, terminal, session, offset, 1, timeout.Token);
            text.Append(result.Output);
            offset = result.NextOffset;
            Assert.True(result.Status == "running" || result.HasMore, $"Terminal ended ({result.Status}) before '{expected}': {text}");
        }
        return text.ToString();
    }

    private static async Task<long> RowsAsync(Harness harness, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM coding_terminals WHERE conversation_id = @id;", connection);
        command.Parameters.AddWithValue("id", conversation);
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    [PostgreSqlFact]
    public async Task TerminalsRunTheWorktreeShellWithTheExecEnvironmentAndStreamWindowOutput()
    {
        await using var harness = await StartAsync("terminal-shell");
        var (agent, project, conversation) = await ConversationAsync(harness);
        var worktree = harness.Service.Worktree((await harness.Service.Store.GetBranchAsync(harness.Owner.Id, conversation, Token))!);

        var opened = await OpenAsync(harness, conversation);
        var terminal = opened.GetProperty("id").GetGuid();
        Assert.Equal("build", opened.GetProperty("mode").GetString());
        Assert.False(opened.GetProperty("readOnly").GetBoolean());
        Assert.Equal("open", opened.GetProperty("state").GetString());
        var session = opened.GetProperty("session");
        Assert.Equal("running", session.GetProperty("status").GetString());
        Assert.Equal(100, session.GetProperty("columns").GetInt32());
        var sessionId = session.GetProperty("sessionId").GetGuid();
        await using (var connection = new NpgsqlConnection(harness.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            var snapshot = (await CodingStateSnapshot.ReadAsync(connection, transaction, harness.Owner.Id, conversation, Token))!;
            Assert.Equal(terminal, Assert.Single(snapshot.Terminals).Id);
            Assert.Equal("build", snapshot.Terminals[0].Mode);
        }

        await TypeAsync(harness, conversation, terminal, "printf terminal-made > made.txt; echo \"home=$HOME term=$TERM\"; cd .harness && pwd\n");
        var output = await OutputUntilAsync(harness, agent, terminal, sessionId, "./.harness $ ");
        Assert.Contains($"home={worktree.ServerPath}/.home term=xterm-256color", output, StringComparison.Ordinal);
        Assert.Contains(". $ ", output, StringComparison.Ordinal);
        Assert.Equal("terminal-made", await File.ReadAllTextAsync(Path.Combine(worktree.ServerPath, "made.txt"), Token));

        // The SSE stream uses the run observer's frames; the first starts at the requested offset.
        using (var events = new HttpRequestMessage(HttpMethod.Get, $"{Terminals(conversation)}/{terminal}/events?offset=0"))
        using (var stream = await harness.Client.SendAsync(events, HttpCompletionOption.ResponseHeadersRead, Token))
        {
            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(Token));
            string? line;
            while ((line = await reader.ReadLineAsync(Token)) is not null && !line.StartsWith("data: ", StringComparison.Ordinal)) { }
            using var frame = JsonDocument.Parse(line![6..]);
            Assert.Equal(sessionId, frame.RootElement.GetProperty("sessionId").GetGuid());
            Assert.Equal(0, frame.RootElement.GetProperty("startOffset").GetInt64());
            Assert.Contains("home=", frame.RootElement.GetProperty("output").GetString(), StringComparison.Ordinal);
        }

        using (var resize = await harness.Client.PostAsJsonAsync($"{Terminals(conversation)}/{terminal}/resize", new { columns = 90, rows = 20 }, Token))
            Assert.Equal(HttpStatusCode.NoContent, resize.StatusCode);
        using (var list = await harness.Client.GetAsync(Terminals(conversation), Token))
        {
            var listed = Assert.Single((await Json(list)).EnumerateArray());
            Assert.Equal(90, listed.GetProperty("session").GetProperty("columns").GetInt32());
            Assert.Equal(20, listed.GetProperty("session").GetProperty("rows").GetInt32());
        }

        // Boundary validation and ownership.
        foreach (var data in new[] { "", "not base64!", Convert.ToBase64String(new byte[CodingTerminalService.MaxInputBytes + 1]) })
        {
            using var invalid = await harness.Client.PostAsJsonAsync($"{Terminals(conversation)}/{terminal}/input", new { data }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using (var oversized = await harness.Client.PostAsJsonAsync(Terminals(conversation), new { columns = 501, rows = 20 }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        using (var badResize = await harness.Client.PostAsJsonAsync($"{Terminals(conversation)}/{terminal}/resize", new { columns = 0, rows = 20 }, Token))
            Assert.Equal(HttpStatusCode.BadRequest, badResize.StatusCode);
        using (var missing = await harness.Client.DeleteAsync($"{Terminals(conversation)}/{Guid.NewGuid()}", Token))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using (var foreign = await harness.Client.DeleteAsync($"{Terminals(Guid.NewGuid())}/{terminal}", Token))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using (var foreignEvents = await harness.Client.GetAsync($"{Terminals(Guid.NewGuid())}/{terminal}/events", Token))
            Assert.Equal(HttpStatusCode.NotFound, foreignEvents.StatusCode);
        using (var plainConversation = await harness.Client.PostAsJsonAsync($"/api/agents/{agent}/conversations", new { title = "Plain" }, Token))
        {
            var plain = (await Json(plainConversation)).GetProperty("id").GetGuid();
            using var refused = await harness.Client.PostAsJsonAsync(Terminals(plain), new { columns = 80, rows = 24 }, Token);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        using (var closed = await harness.Client.DeleteAsync($"{Terminals(conversation)}/{terminal}", Token))
            Assert.Equal(HttpStatusCode.NoContent, closed.StatusCode);
        Assert.Equal(0, await RowsAsync(harness, conversation));
        Assert.Empty(await harness.Runtime.ListInteractiveSessionsAsync(agent, terminal, Token));
        using (var list = await harness.Client.GetAsync(Terminals(conversation), Token))
            Assert.Empty((await Json(list)).EnumerateArray());
        using (var gone = await harness.Client.PostAsJsonAsync($"{Terminals(conversation)}/{terminal}/input",
                   new { data = Convert.ToBase64String("x"u8.ToArray()) }, Token))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        _ = project;
    }

    // A listing that read the runtime's session while the terminal stopped being open (here its
    // close became unsettled meanwhile) does not attach that session: it is present exactly while
    // the state is open (docs/api.md).
    [PostgreSqlFact]
    public async Task ATerminalThatStoppedBeingOpenDuringItsListingCarriesNoSession()
    {
        await using var harness = await StartAsync("terminal-view");
        var (_, _, conversation) = await ConversationAsync(harness);
        var terminal = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Runtime.HoldNextList = release;
        var listing = harness.Client.GetAsync($"/api/conversations/{conversation}/terminals", Token);
        await harness.Runtime.ListHeld.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);

        harness.Runtime.CloseFailure = new IOException("cleanup not confirmed");
        using (var close = await harness.Client.DeleteAsync($"/api/conversations/{conversation}/terminals/{terminal}", Token))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, close.StatusCode);
        release.SetResult();
        using var listed = await listing;
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var view = Assert.Single((await Json(listed)).EnumerateArray());
        Assert.Equal("unsettled", view.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("session").ValueKind);

        harness.Runtime.CloseFailure = null;
        using (var close = await harness.Client.DeleteAsync($"/api/conversations/{conversation}/terminals/{terminal}", Token))
            Assert.Equal(HttpStatusCode.NoContent, close.StatusCode);
    }

    [PostgreSqlFact]
    public async Task PlanConfirmationStopsOnlyTheNamedWorkAndRefusesNewJobsDuringCleanup()
    {
        await using var harness = await StartAsync("terminal-confirm");
        var (agent, _, conversation) = await ConversationAsync(harness);
        var path = $"/api/conversations/{conversation}/coding/mode";
        var job = Guid.NewGuid();
        var later = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        async Task StartJobAsync(Guid id)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO runs (id, owner_user_id, conversation_id, status, execution_scope_id, started_at, completed_at)
                VALUES (@run, @owner, @conversation, 'succeeded',
                    (SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'),
                    clock_timestamp(), clock_timestamp());
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, status, started_at, command)
                VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'call', 'running', clock_timestamp(), 'fixture');
                INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id,
                    command, status, started_at)
                VALUES (@job, @owner, @agent, @conversation, @run, @tool, 'fixture', 'running', clock_timestamp());
                """, connection);
            command.Parameters.AddWithValue("job", id);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("owner", harness.Owner.Id);
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("run", Guid.NewGuid());
            command.Parameters.AddWithValue("tool", Guid.NewGuid());
            await command.ExecuteNonQueryAsync(Token);
        }

        async Task<string?> StatusAsync(Guid id)
        {
            await using var command = new NpgsqlCommand("SELECT status FROM exec_jobs WHERE id=@job", connection);
            command.Parameters.AddWithValue("job", id);
            return (string?)await command.ExecuteScalarAsync(Token);
        }

        async Task<JsonElement> PutAsync(object request, HttpStatusCode expected)
        {
            using var response = await harness.Client.PutAsJsonAsync(path, request, Token);
            var body = await Json(response);
            Assert.True(response.StatusCode == expected, body.ToString());
            return body;
        }

        static object Confirm(Guid[] jobs, Guid[] terminals) => new
        {
            mode = "plan",
            revision = 1,
            cancelRunning = true,
            expectedRunningJobs = jobs,
            expectedOpenTerminals = terminals
        };

        // All blockers may have finished since the UI asked. The stale request must not switch modes.
        var gone = await PutAsync(Confirm([job], []), HttpStatusCode.Conflict);
        Assert.Contains("Nothing was stopped", gone.GetProperty("error").GetString(), StringComparison.Ordinal);
        var first = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        var second = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        await StartJobAsync(job);
        await PutAsync(new { mode = "plan", cancelRunning = true, expectedRunningJobs = new[] { job } }, HttpStatusCode.BadRequest);
        await PutAsync(new { mode = "plan", cancelRunning = true, expectedRunningJobs = (Guid[]?)null, expectedOpenTerminals = (Guid[]?)null },
            HttpStatusCode.BadRequest);
        await PutAsync(new { mode = "build", cancelRunning = true, expectedRunningJobs = new[] { job }, expectedOpenTerminals = new[] { first } },
            HttpStatusCode.BadRequest);
        await PutAsync(new { mode = "plan", cancelRunning = false, expectedRunningJobs = new[] { job }, expectedOpenTerminals = new[] { first } },
            HttpStatusCode.BadRequest);
        await PutAsync(Confirm([], []), HttpStatusCode.BadRequest);
        await PutAsync(Confirm([Guid.Empty], [first, second]), HttpStatusCode.BadRequest);
        await PutAsync(Confirm([job], [first, first]), HttpStatusCode.BadRequest);
        await PutAsync(Confirm([job], [first, second, Guid.NewGuid()]), HttpStatusCode.BadRequest);
        var oversized = Enumerable.Range(0, ExecJobSchedulingPolicy.MaximumOwnerLimit + 1).Select(_ => Guid.NewGuid()).ToArray();
        await PutAsync(Confirm(oversized, [first, second]), HttpStatusCode.BadRequest);
        var wrongJob = await PutAsync(Confirm([later], [first, second]), HttpStatusCode.Conflict);
        var wrongTerminal = await PutAsync(Confirm([job], [first, Guid.NewGuid()]), HttpStatusCode.Conflict);
        Assert.False(wrongJob.TryGetProperty("runningJobs", out _));
        Assert.False(wrongTerminal.TryGetProperty("openTerminals", out _));
        Assert.Equal("running", await StatusAsync(job));
        Assert.Equal(2, await RowsAsync(harness, conversation));
        Assert.Equal(0, harness.Runtime.ScopeCloses);

        // Order is irrelevant. Matching work is stopped, but a job that appears while the
        // terminals close remains running and prevents Plan from taking effect.
        harness.Runtime.BeforeNextClose = () => StartJobAsync(later);
        var changed = await PutAsync(Confirm([job], [second, first]), HttpStatusCode.Conflict);
        Assert.Contains("after cleanup", changed.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal("cancelled", await StatusAsync(job));
        Assert.Equal("running", await StatusAsync(later));
        Assert.Equal(0, await RowsAsync(harness, conversation));
        var refusal = await PutAsync(new { mode = "plan", revision = 1 }, HttpStatusCode.Conflict);
        // Both jobs still lack a process settlement. The existing cancellation is safe to acknowledge again.
        Assert.Equal(2, refusal.GetProperty("runningJobs").GetArrayLength());
        Assert.Empty(refusal.GetProperty("openTerminals").EnumerateArray());
        var accepted = await PutAsync(Confirm([later, job], []), HttpStatusCode.OK);
        Assert.Equal("plan", accepted.GetProperty("mode").GetString());
        Assert.Equal(2, accepted.GetProperty("revision").GetInt64());
        Assert.Equal("cancelled", await StatusAsync(later));
    }

    [PostgreSqlFact]
    public async Task PlanSwitchClosesBuildTerminalsRewindsRefuseAndTerminalsFollowTheMode()
    {
        await using var harness = await StartAsync("terminal-mode");
        var (agent, _, conversation) = await ConversationAsync(harness);
        var build = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();

        using (var refused = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "plan" }, Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var body = await Json(refused);
            Assert.Empty(body.GetProperty("runningJobs").EnumerateArray());
            Assert.Equal(build, Assert.Single(body.GetProperty("openTerminals").EnumerateArray()).GetGuid());
            Assert.Contains("Terminals of this conversation", body.GetProperty("error").GetString(), StringComparison.Ordinal);
            // The message names the request field as the API spells it.
            Assert.Contains("Retry with cancelRunning: true to close them", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        using (var checkpoints = await harness.Client.GetAsync($"/api/conversations/{conversation}/checkpoints", Token))
        {
            var baseCheckpoint = (await Json(checkpoints)).GetProperty("checkpoints").EnumerateArray().Last().GetProperty("id").GetGuid();
            using var rewind = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/rewind",
                new { checkpointId = baseCheckpoint, scope = "files" }, Token);
            Assert.Equal(HttpStatusCode.Conflict, rewind.StatusCode);
            Assert.Contains("an open terminal", (await Json(rewind)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        using (var plan = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode",
                   new { mode = "plan", cancelRunning = true }, Token))
            Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
        Assert.Equal(0, await RowsAsync(harness, conversation));
        Assert.Empty(await harness.Runtime.ListInteractiveSessionsAsync(agent, build, Token));

        var planTerminal = await OpenAsync(harness, conversation);
        Assert.Equal("plan", planTerminal.GetProperty("mode").GetString());
        Assert.True(planTerminal.GetProperty("readOnly").GetBoolean());
        // Returning to Build keeps the (narrower) Plan terminal open.
        using (var buildMode = await harness.Client.PutAsJsonAsync($"/api/conversations/{conversation}/coding/mode", new { mode = "build" }, Token))
            Assert.Equal(HttpStatusCode.OK, buildMode.StatusCode);
        var second = await OpenAsync(harness, conversation);
        Assert.Equal("build", second.GetProperty("mode").GetString());
        using (var third = await harness.Client.PostAsJsonAsync(Terminals(conversation), new { columns = 80, rows = 24 }, Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);
            Assert.Contains($"already has {CodingTerminalService.PerConversationLimit} open terminals",
                (await Json(third)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        // Deletion closes both and removes the conversation.
        using (var deleted = await harness.Client.DeleteAsync($"/api/conversations/{conversation}", Token))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(0, await RowsAsync(harness, conversation));
        Assert.Empty(await harness.Runtime.ListInteractiveSessionsAsync(agent, planTerminal.GetProperty("id").GetGuid(), Token));
        Assert.Empty(await harness.Runtime.ListInteractiveSessionsAsync(agent, second.GetProperty("id").GetGuid(), Token));
    }

    [PostgreSqlFact]
    public async Task OfTwoTerminalsOpenedAtOnceTheOneOverTheLimitIsRefused()
    {
        await using var harness = await StartAsync("terminal-concurrent");
        var (_, _, conversation) = await ConversationAsync(harness);
        for (var count = 1; count < CodingTerminalService.PerConversationLimit; count++) await OpenAsync(harness, conversation);
        await using var holder = new NpgsqlConnection(harness.ConnectionString);
        await holder.OpenAsync(Token);
        await using var hold = await holder.BeginTransactionAsync(Token);
        await using (var fence = new NpgsqlCommand("SELECT 1 FROM coding_conversations WHERE conversation_id = @id FOR UPDATE;", holder, hold))
        {
            fence.Parameters.AddWithValue("id", conversation);
            await fence.ExecuteScalarAsync(Token);
        }
        var opening = Enumerable.Range(0, 2).Select(_ => harness.Client.PostAsJsonAsync(Terminals(conversation), new { columns = 80, rows = 24 }, Token)).ToArray();
        await PostgresTestSupport.WaitForLockWaitersAsync(harness.ConnectionString, holder.ProcessID, opening.Length, Token);
        await hold.CommitAsync(Token);
        var responses = await Task.WhenAll(opening);
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], responses.Select(response => response.StatusCode).Order());
        foreach (var response in responses) response.Dispose();
        Assert.Equal(CodingTerminalService.PerConversationLimit, await RowsAsync(harness, conversation));
    }

    [PostgreSqlFact]
    public async Task SweepSettlesEndedLostAndIdleTerminalsAndStartupRemovesStaleRows()
    {
        await using var harness = await StartAsync("terminal-sweep", recover: false);
        var (agent, _, conversation) = await ConversationAsync(harness);
        using (var unavailable = await harness.Client.PostAsJsonAsync(Terminals(conversation), new { columns = 80, rows = 24 }, Token))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        await using (var connection = new NpgsqlConnection(harness.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var stale = new NpgsqlCommand("""
                INSERT INTO coding_terminals(id, owner_user_id, conversation_id, agent_id, mode)
                VALUES (@id, @owner, @conversation, @agent, 'build');
                """, connection);
            stale.Parameters.AddWithValue("id", Guid.NewGuid());
            stale.Parameters.AddWithValue("owner", harness.Owner.Id);
            stale.Parameters.AddWithValue("conversation", conversation);
            stale.Parameters.AddWithValue("agent", agent);
            await stale.ExecuteNonQueryAsync(Token);
        }
        await RecoverAsync(harness);
        Assert.Equal(0, await RowsAsync(harness, conversation));

        // A shell that exits is settled by the next sweep (no stream attached).
        var exited = await OpenAsync(harness, conversation);
        var exitedId = exited.GetProperty("id").GetGuid();
        await TypeAsync(harness, conversation, exitedId, "exit 7\n");
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while ((await harness.Runtime.ListInteractiveSessionsAsync(agent, exitedId, timeout.Token)).Single().Status == "running")
                await Task.Delay(50, timeout.Token);
        }
        Assert.Equal("failed", (await harness.Runtime.ListInteractiveSessionsAsync(agent, exitedId, Token)).Single().Status);
        await harness.Terminals.SweepAsync(Token);
        Assert.Equal(0, await RowsAsync(harness, conversation));

        // Idle: no input and no stream for the idle timeout.
        var idle = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        harness.Clock.Now += CodingTerminalService.IdleTimeout - TimeSpan.FromSeconds(1);
        await harness.Terminals.SweepAsync(Token);
        Assert.Equal(1, await RowsAsync(harness, conversation));
        harness.Clock.Now += TimeSpan.FromSeconds(2);
        await harness.Terminals.SweepAsync(Token);
        Assert.Equal(0, await RowsAsync(harness, conversation));
        Assert.Empty(await harness.Runtime.ListInteractiveSessionsAsync(agent, idle, Token));

        // A runtime that lost the session (it restarted) has its terminal settled by the sweep or a listing.
        var lost = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        await harness.Runtime.CloseInteractiveSessionsAsync(agent, lost, Token);
        await harness.Terminals.SweepAsync(Token);
        Assert.Equal(0, await RowsAsync(harness, conversation));
        var lostListed = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        await harness.Runtime.CloseInteractiveSessionsAsync(agent, lostListed, Token);
        using (var list = await harness.Client.GetAsync(Terminals(conversation), Token))
            Assert.Empty((await Json(list)).EnumerateArray());
        Assert.Equal(0, await RowsAsync(harness, conversation));

        // Agent deletion closes the terminals of its conversations.
        var last = (await OpenAsync(harness, conversation)).GetProperty("id").GetGuid();
        using (var deleted = await harness.Client.DeleteAsync($"/api/agents/{agent}", Token))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await harness.Runtime.ListInteractiveSessionsAsync(agent, last, Token));
        Assert.Equal(0, await RowsAsync(harness, conversation));
    }
}
