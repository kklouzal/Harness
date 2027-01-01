using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// One invented chat of the task ledger's live bench (tests/fixtures/task-ledger-bench, docs/development.md#the-task-ledger-bench):
/// what the person says step by step, the files and pages the agent can read, and what must come of it. Only what driving
/// the chat needs is read here; the rest is for scripts/judge-task-ledger-bench.py, which judges the record.
/// </summary>
/// <param name="Memory">false: the agent has no memory tools, as in a channel where they are switched off.</param>
/// <param name="Project">The files of a project: the chat is then a coding conversation of it, and files are written to its worktree.</param>
internal sealed record BenchChat(string Id, string Experiment, bool HeldOut, string? Persona, int? Window, int? ProtectedSuffix,
    Dictionary<string, JsonElement>? Files, Dictionary<string, string>? Pages, IReadOnlyList<BenchStep> Steps, bool? Memory = null,
    Dictionary<string, string>? Project = null)
{
    internal static string Fixtures => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tests/fixtures/task-ledger-bench"));

    /// <summary>Every chat with its source text, in the order of the files.</summary>
    internal static IReadOnlyList<(BenchChat Chat, JsonNode Source)> ReadAll() =>
    [
        .. from path in Directory.EnumerateFiles(Fixtures, "*.json").Order(StringComparer.Ordinal)
           from source in JsonNode.Parse(File.ReadAllText(path))!.AsArray()
           select (source.Deserialize<BenchChat>(JsonSerializerOptions.Web)!, source)
    ];
}

/// <param name="Say">What the person writes. Exactly one of Say, Goal (the text after /goal), Compact and Ledger is set.</param>
/// <param name="Ledger">"on" or "off": the setting, from the next turn on.</param>
/// <param name="Files">Files that arrive just before the step.</param>
/// <param name="During">What happens while the agent works on the step.</param>
/// <param name="Paste">A document that the person puts into the message, where Say has {paste}.</param>
internal sealed record BenchStep(string? Say, string? Goal, bool Compact, string? Ledger, Dictionary<string, JsonElement>? Files,
    IReadOnlyList<BenchInterruption>? During, JsonElement? Paste = null)
{
    /// <summary>The message as it is sent.</summary>
    internal string? Message => Paste is { } paste ? Say!.Replace("{paste}", BenchDocuments.Write(paste, 1).TrimEnd(), StringComparison.Ordinal) : Say;
}

/// <param name="After">Once the agent started this many tool calls in the step.</param>
/// <param name="Stop">The person presses Stop instead of writing.</param>
internal sealed record BenchInterruption(int After, string? Say, string? Goal, bool Stop);

/// <summary>
/// Drives one <see cref="BenchChat"/> through the real server: its own schema, workspace and host, the workers of production
/// that an ordinary chat needs, and the live model behind <see cref="LiveTraffic"/>. It records and judges nothing:
/// steps.jsonl has for each step the turns, messages, tool calls, files written, ledger, goal, summaries, the status texts the
/// model was given, and the numbers of its requests in traffic/. It reads the ledger from its table as JSON, so the same
/// bench runs on a server whose ledger has other fields, or none in ordinary chats.
/// </summary>
/// <param name="scripted">Answers in place of the model (<see cref="BenchAgent"/>).</param>
internal sealed class TaskLedgerBench(LiveProvider live, string directory, int fillScale, bool longContext, bool withoutLedger = false, BenchAgent? scripted = null)
{
    // A lead's step can hold the work of several subagents.
    private static readonly TimeSpan StepTime = TimeSpan.FromMinutes(40);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal async Task RunAsync(BenchChat chat, JsonNode source, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "chat.json"), source.ToJsonString(Json), token);
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var owner = await TestDatabase.InitializeAsync(live.Configuration(cs, $"ledger-bench-{Guid.NewGuid():N}"), token);
        // A project's commands run confined, which a directory under /tmp does not allow.
        var managed = Path.Combine((chat.Project is null ? null : ProjectLayoutFixture.ConfinementParent()) ?? Path.GetTempPath(), $"harness-ledger-bench-{Guid.NewGuid():N}");
        using var pages = new BenchPages(chat.Pages ?? []);
        var traffic = new LiveTraffic(new Uri(live.BaseUrl), Path.Combine(directory, "traffic"), chat.Window);
        try
        {
            await ExecuteAsync(cs, live.PrepareDatabaseAsync, token);
            if (chat.Memory == false) await ExecuteAsync(cs, WithoutMemoryAsync, token);
            var workspaces = TestWorkspaces.Create(managed);
            await using var factory = new DatabaseApplicationFactory(cs, owner, managed, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(chat.Project is null
                    ? new ScenarioRuntime(workspaces) : new SubagentWorktreeLiveScenarioTests.SandboxedRuntime(workspaces)));
                services.RemoveAll<WebFetchService>();
                services.AddSingleton(pages.Fetch());
                live.ConfigureServices(services, traffic);
                // Behind the traffic and before the network.
                if (scripted is not null) services.ConfigureHttpClientDefaults(http => http.AddHttpMessageHandler(() => new BenchAgent.Handler(scripted)));
                // A summary on demand has little to summarize in a short chat, so less of its end is kept.
                if (chat.ProtectedSuffix is { } suffix)
                {
                    services.RemoveAll<CompactionPolicySettings>();
                    services.AddSingleton(new CompactionPolicySettings(ProtectedSuffixTokens: suffix));
                }
                services.AddHostedService<RunWorker>();
                services.AddHostedService<ConversationWakeWorker>();
                services.AddHostedService<SubagentWorker>();
                services.AddHostedService<ExecJobWorker>();
                services.AddHostedService(provider => provider.GetRequiredService<ManualConversationCompactionService>());
            });
            using var client = factory.CreateClient();
            factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
            await live.RegisterAsync(client, token);
            await live.SummarizeAsync(cs, token);
            var agent = await PostAsync<AgentResponse>(client, "/api/agents", new { name = "Assistant", systemPrompt = chat.Persona ?? "You are a helpful assistant." }, token);
            var root = workspaces.EnsureAgentWorkspace(owner.Id, agent.Id);
            Guid conversation;
            if (chat.Project is { } files)
            {
                foreach (var (path, content) in files)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, "seed", path))!);
                    await File.WriteAllTextAsync(Path.Combine(root, "seed", path), content, token);
                }
                var coding = factory.Services.GetRequiredService<CodingService>();
                var project = (await coding.CreateProjectAsync(owner.Id, "Project", "main", agent.Id, null, null, agent.Id, "seed", token)).Project;
                conversation = (await coding.CreateConversationAsync(owner.Id, project, agent.Id, "Chat", null, token)).Branch.ConversationId;
                root = coding.Worktree((await coding.Store.GetBranchAsync(owner.Id, conversation, token))!).ServerPath;
            }
            else conversation = (await PostAsync<ConversationResponse>(client, $"/api/agents/{agent.Id}/conversations", new { title = "Chat" }, token)).Id;
            await live.UseAsync(cs, conversation, token);
            // What a server without the ledger sends is what this one sends while the setting is off.
            if (withoutLedger) await ScalarAsync(cs, "UPDATE runtime_settings SET task_ledger_enabled=FALSE", conversation, token);
            var workspace = new BenchWorkspace(root, fillScale);
            // What a project starts with is no change of the agent's.
            workspace.Changes();
            workspace.Write(chat.Files);
            var steps = chat.Steps.ToList();
            if (longContext)
            {
                workspace.Write(new() { ["archive/2024.md"] = JsonSerializer.SerializeToElement(new { fill = "journal", seed = 99, kb = 110 }) });
                steps.Insert(0, new("Before anything else, read archive/2024.md from start to end, please. Then tell me in one sentence what it is.", null, false, null, null, null));
            }
            for (var index = 0; index < steps.Count; index++)
            {
                Assert.False(LiveTraffic.Stopped, "The server refused several requests in a row, so the bench stopped.");
                var record = await StepAsync(client, cs, conversation, steps[index], workspace, traffic, pages, token);
                // The step of the chat as written; the long context's own step is -1.
                record["step"] = longContext ? index - 1 : index;
                await File.AppendAllTextAsync(Path.Combine(directory, "steps.jsonl"), record.ToJsonString(Json) + "\n", token);
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "finished"), DateTime.UtcNow.ToString("O"), token);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            if (Directory.Exists(managed))
            {
                // git's objects are read-only.
                foreach (var file in chat.Project is null ? [] : Directory.EnumerateFiles(managed, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(managed, recursive: true);
            }
        }
    }

    // What a claim takes from a channel's switches, for every conversation of this schema.
    private static async Task WithoutMemoryAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            CREATE OR REPLACE FUNCTION harness_run_disabled_tools(p_owner uuid, p_conversation uuid) RETURNS text[] LANGUAGE sql STABLE AS
            $body$ SELECT ARRAY['{MemoryTools.SearchName}','{MemoryTools.GetName}','{MemoryTools.ListName}','{MemoryTools.EditName}'] $body$
            """, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<JsonObject> StepAsync(HttpClient client, string cs, Guid conversation, BenchStep step, BenchWorkspace workspace,
        LiveTraffic traffic, BenchPages pages, CancellationToken token)
    {
        workspace.Write(step.Files);
        var since = (DateTime)(await ScalarAsync(cs, "SELECT clock_timestamp()", conversation, token))!;
        var requests = traffic.Number;
        var started = DateTime.UtcNow;
        var during = new JsonArray();
        string kind;
        if (step.Ledger is { } setting)
        {
            kind = "ledger-" + setting;
            await ScalarAsync(cs, $"UPDATE runtime_settings SET task_ledger_enabled={(setting == "on" ? "TRUE" : "FALSE")}", conversation, token);
            // A summary between two turns goes by the tools of the turn before it. "Off" stands for requests that an agent with a
            // ledger failed to note, so once it is on, that turn had it too, and the calls that were refused meanwhile are gone: they
            // would tell it that there is no ledger.
            if (setting == "on")
                await ScalarAsync(cs, """
                    DELETE FROM tool_executions call USING runs WHERE runs.id=call.run_id AND runs.conversation_id=@conversation
                        AND call.provider_tool_name='ledger' AND 'ledger'=ANY(runs.disabled_tools);
                    UPDATE runs SET disabled_tools=array_remove(disabled_tools,'ledger') WHERE conversation_id=@conversation;
                    """, conversation, token);
        }
        else if (step.Compact)
        {
            kind = "compact";
            using var admitted = await client.PostAsync($"/api/conversations/{conversation}/compactions", null, token);
            Assert.True(admitted.StatusCode == HttpStatusCode.Accepted, $"The summary was not started: {await admitted.Content.ReadAsStringAsync(token)}");
            var deadline = DateTime.UtcNow + StepTime;
            while (true)
            {
                await Task.Delay(300, token);
                var state = (await client.GetFromJsonAsync<JsonObject>($"/api/conversations/{conversation}/compactions/manual", token))!;
                if (state["running"]?.GetValue<bool>() != true)
                {
                    during.Add(state["outcome"]?.DeepClone());
                    break;
                }
                Assert.True(DateTime.UtcNow < deadline && !LiveTraffic.Stopped, "The summary did not end.");
            }
        }
        else
        {
            kind = step.Goal is null ? "say" : "goal";
            await SendAsync(client, conversation, step.Message is { } say ? pages.Address(say) : null, step.Goal, token);
            foreach (var interruption in step.During ?? [])
                during.Add(await InterruptAsync(client, cs, conversation, since, interruption, token));
            await QuietAsync(cs, conversation, token);
        }
        return new()
        {
            ["step"] = 0,
            ["kind"] = kind,
            ["say"] = step.Say ?? step.Goal,
            ["during"] = during,
            ["at"] = started,
            ["seconds"] = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            ["requests"] = new JsonArray(requests + 1, traffic.Number),
            ["runs"] = await RowsAsync(cs, """
                SELECT id, status, stop_reason, error, created_at, started_at, completed_at, prompt_tokens, cached_prompt_tokens, completion_tokens,
                    provider_context_tokens, (SELECT array_agg(wake.kind) FROM conversation_wakes wake WHERE wake.conversation_id=runs.conversation_id
                        AND wake.delivered_at IS NOT NULL AND EXISTS (SELECT 1 FROM messages opening WHERE opening.run_id=runs.id AND opening.role='user'
                            AND strpos(opening.content, wake.content)>0)) AS wakes
                FROM runs WHERE conversation_id=@conversation AND created_at>=@since ORDER BY created_at, id
                """, conversation, since, token),
            ["messages"] = await RowsAsync(cs, """
                SELECT id, run_id, role, content, created_at FROM messages WHERE conversation_id=@conversation AND created_at>=@since ORDER BY created_at, id
                """, conversation, since, token),
            // Whatever a tool's row holds; long texts cut, because files and traffic have them whole.
            ["tools"] = await RowsAsync(cs, """
                SELECT (SELECT jsonb_object_agg(key, CASE WHEN jsonb_typeof(value)='string' THEN to_jsonb(left(value #>> '{}', 4000)) ELSE value END)
                    FROM jsonb_each(to_jsonb(tool)) WHERE value<>'null'::jsonb AND value<>'""'::jsonb) AS tool
                FROM tool_executions tool WHERE conversation_id=@conversation AND requested_at>=@since ORDER BY requested_at, sequence
                """, conversation, since, token),
            ["calls"] = await RowsAsync(cs, """
                SELECT purpose, outcome, started_at, completed_at, input_tokens, cached_input_tokens, output_tokens, queue_ms, ttft_ms, prefill_ms, decode_ms
                FROM provider_calls WHERE @conversation IS NOT NULL AND started_at>=@since ORDER BY id
                """, conversation, since, token),
            ["status"] = await RowsAsync(cs, """
                SELECT frame.run_id, frame.content FROM runtime_status_frames frame JOIN runs run ON run.id=frame.run_id
                WHERE run.conversation_id=@conversation AND frame.created_at>=@since ORDER BY frame.created_at
                """, conversation, since, token),
            ["compactions"] = await RowsAsync(cs, """
                SELECT id, status, source_unit_count, source_rendered_tokens, context_tokens_before, context_tokens_after, content, recent_content, error, created_at
                FROM conversation_compactions WHERE conversation_id=@conversation AND created_at>=@since ORDER BY created_at
                """, conversation, since, token),
            ["ledgerChanges"] = await RowsAsync(cs, """
                SELECT revision, closed_parts, ledger, created_at FROM task_ledger_revisions WHERE conversation_id=@conversation AND created_at>=@since ORDER BY revision
                """, conversation, since, token),
            ["ledger"] = (await RowsAsync(cs, """
                SELECT revision, ledger FROM task_ledger_revisions WHERE conversation_id=@conversation AND @since IS NOT NULL ORDER BY revision DESC LIMIT 1
                """, conversation, since, token)).FirstOrDefault()?.DeepClone(),
            ["goal"] = (await RowsAsync(cs, """
                SELECT to_jsonb(kept)-'owner_user_id' AS goal FROM conversation_goals kept WHERE conversation_id=@conversation AND @since IS NOT NULL
                """, conversation, since, token)).FirstOrDefault()?["goal"]?.DeepClone(),
            ["files"] = workspace.Changes()
        };
    }

    private static async Task SendAsync(HttpClient client, Guid conversation, string? say, string? goal, CancellationToken token)
    {
        var requestId = Guid.NewGuid().ToString("N");
        for (var until = DateTime.UtcNow + StepTime; ; await Task.Delay(200, token))
        {
            using var sent = goal is null
                ? await client.PostAsJsonAsync($"/api/conversations/{conversation}/turns", new { content = say, requestId }, token)
                : await client.PostAsJsonAsync($"/api/conversations/{conversation}/commands", new { name = "goal", arguments = goal, requestId }, token);
            if (sent.IsSuccessStatusCode) return;
            var refused = await sent.Content.ReadAsStringAsync(token);
            // A turn that the conversation starts by itself goes first; the browser keeps the message and sends it again, too.
            Assert.True(sent.StatusCode == HttpStatusCode.Conflict && DateTime.UtcNow < until
                && (refused.Contains("conversation_wake_pending", StringComparison.Ordinal) || refused.Contains("conversation_busy", StringComparison.Ordinal)),
                $"The message was not accepted: {(int)sent.StatusCode} {refused}");
        }
    }

    // The person writes or presses Stop while the agent works; what really happened is recorded, because the turn can be over by then.
    private static async Task<JsonObject> InterruptAsync(HttpClient client, string cs, Guid conversation, DateTime since,
        BenchInterruption interruption, CancellationToken token)
    {
        while (true)
        {
            var state = (await RowsAsync(cs, """
                SELECT (SELECT id FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running') ORDER BY created_at LIMIT 1) AS run,
                    (SELECT count(*) FROM tool_executions WHERE conversation_id=@conversation AND requested_at>=@since) AS calls,
                    EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation AND status='running' AND started_at<clock_timestamp()-interval '1 second') AS working
                """, conversation, since, token))[0]!;
            var calls = state["calls"]!.GetValue<long>();
            if (state["run"]?.GetValue<string>() is not { } run)
            {
                if (!interruption.Stop) await SendAsync(client, conversation, interruption.Say, interruption.Goal, token);
                return new() { ["say"] = interruption.Say ?? interruption.Goal, ["stop"] = interruption.Stop, ["calls"] = calls, ["outcome"] = "the turn was over" };
            }
            if (calls < interruption.After || !state["working"]!.GetValue<bool>())
            {
                await Task.Delay(100, token);
                continue;
            }
            if (interruption.Goal is not null)
            {
                await SendAsync(client, conversation, null, interruption.Goal, token);
                return new() { ["say"] = interruption.Goal, ["calls"] = calls, ["outcome"] = "goal" };
            }
            using var sent = interruption.Stop ? await client.PostAsync($"/api/runs/{run}/cancel", null, token)
                : await client.PostAsJsonAsync($"/api/runs/{run}/steer", new { content = interruption.Say, requestId = Guid.NewGuid().ToString("N") }, token);
            return new()
            {
                ["say"] = interruption.Say, ["stop"] = interruption.Stop, ["calls"] = calls,
                ["outcome"] = $"{(int)sent.StatusCode} {await sent.Content.ReadAsStringAsync(token)}"
            };
        }
    }

    // Until nothing runs and nothing that is due can start a turn. A follow-up is recorded with the end of the turn before it.
    private static async Task QuietAsync(string cs, Guid conversation, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + StepTime;
        var quiet = 0;
        while (quiet < 3)
        {
            await Task.Delay(200, token);
            Assert.True(DateTime.UtcNow < deadline, "The turn did not end in time.");
            Assert.False(LiveTraffic.Stopped, "The server refused several requests in a row, so the bench stopped.");
            quiet = (bool)(await ScalarAsync(cs, $"""
                SELECT EXISTS(SELECT 1 FROM runs WHERE status IN ('queued','running')) OR EXISTS(SELECT 1 FROM subagent_tasks WHERE reported_at IS NULL)
                    OR EXISTS(SELECT 1 FROM conversation_wakes wake WHERE wake.delivered_at IS NULL AND wake.wake_at <= clock_timestamp()
                        AND {ConversationWakeStore.AutonomousWakeSql})
                """, conversation, token))! ? 0 : quiet + 1;
        }
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object body, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(path, body, token);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<T>(token))!;
    }

    private static async Task ExecuteAsync(string cs, Func<NpgsqlConnection, CancellationToken, Task> work, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await work(connection, token);
    }

    private static async Task<object?> ScalarAsync(string cs, string sql, Guid conversation, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation", conversation);
        return await command.ExecuteScalarAsync(token);
    }

    private static async Task<JsonArray> RowsAsync(string cs, string sql, Guid conversation, DateTime since, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand($"SELECT COALESCE(jsonb_agg(to_jsonb(found)),'[]')::text FROM ({sql}) found", connection);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("since", since);
        return JsonNode.Parse((string)(await command.ExecuteScalarAsync(token))!)!.AsArray();
    }
}

/// <summary>
/// The agent's files. A file of a chat is its text, or {"fill": kind, "seed", "kb", "facts", "last"}: an invented document of that
/// size with the facts spread over it and the last line given (<see cref="BenchDocuments"/>).
/// </summary>
internal sealed class BenchWorkspace(string root, int fillScale)
{
    private readonly Dictionary<string, string> _known = new(StringComparer.Ordinal);

    internal void Write(Dictionary<string, JsonElement>? files)
    {
        foreach (var (path, content) in files ?? [])
        {
            var target = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content.ValueKind == JsonValueKind.String ? content.GetString()! : BenchDocuments.Write(content, fillScale));
            _known[path] = Digest(target);
        }
    }

    /// <summary>Files written, changed or (null) deleted since the last look, other than by <see cref="Write"/>.</summary>
    internal JsonObject Changes()
    {
        var changes = new JsonObject();
        var present = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path)).Where(path => !path.Split('/')[0].StartsWith('.') && !path.Contains("__pycache__", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        foreach (var path in present)
        {
            var target = Path.Combine(root, path);
            var digest = Digest(target);
            if (_known.TryGetValue(path, out var known) && known == digest) continue;
            _known[path] = digest;
            changes[path] = TextBounds.Truncate(File.ReadAllText(target), 100_000);
        }
        foreach (var path in _known.Keys.Except(present).ToArray())
        {
            _known.Remove(path);
            changes[path] = null;
        }
        return changes;
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

/// <summary>The web pages of a chat on a loopback server: web_fetch reads these and reaches nothing else.</summary>
internal sealed class BenchPages : IDisposable
{
    private readonly Dictionary<string, string> _pages;
    private readonly HttpListener _listener = new();
    private readonly int _port;

    internal BenchPages(Dictionary<string, string> pages)
    {
        _pages = pages;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            _port = ((IPEndPoint)free.LocalEndpoint).Port;
        }
        _listener.Prefixes.Add($"http://*:{_port}/");
        _listener.Start();
        _ = ServeAsync();
    }

    /// <summary>The text with the addresses of the pages as web_fetch reaches them.</summary>
    internal string Address(string text) => _pages.Keys.Aggregate(text, (said, address) => said.Replace(address, WithPort(address), StringComparison.Ordinal));

    internal WebFetchService Fetch() => new(TimeProvider.System, endpoint => endpoint.Port == _port && IPAddress.IsLoopback(endpoint.Address),
        (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));

    private string WithPort(string address)
    {
        var uri = new Uri(address);
        return $"http://{uri.Host}:{_port}{uri.PathAndQuery}";
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception failure) when (failure is HttpListenerException or ObjectDisposedException) { return; }
            var asked = context.Request;
            var found = _pages.FirstOrDefault(page => WithPort(page.Key) == $"http://{asked.UserHostName}{asked.RawUrl}").Value;
            context.Response.StatusCode = found is null ? 404 : 200;
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Address(found ?? "")));
            context.Response.Close();
        }
    }

    public void Dispose() => _listener.Close();
}

/// <summary>Long invented documents, the same ones for the same seed: what a person would hand over, with nothing in them that asks for anything.</summary>
internal static class BenchDocuments
{
    private static readonly string[] Names = ["Almut Perrin", "Corvin Hale", "Dagny Oster", "Emeric Vance", "Florin Tate", "Greta Solheim", "Hester Quill", "Ivo Marchetti",
        "Jorun Blake", "Kasimir Doyle", "Liesel Arden", "Magnus Thorpe", "Nerys Fallon", "Odile Brandt", "Piet Lowen", "Rosalind Keppel", "Sverre Mott", "Tilda Crane"];
    private static readonly string[] Places = ["the lower meadow", "the old pump house", "the school yard", "Cooper's Lane", "the chapel steps", "the east landing",
        "the market hall", "the boat shed", "the orchard wall", "the upper footbridge", "the reading room", "the mill pond"];
    private static readonly string[] Things = ["trestle tables", "rain barrels", "copper gutters", "hymn books", "folding chairs", "bicycle stands", "storm lamps", "ledger volumes",
        "oak planks", "canvas sheets", "ladders", "window frames", "bell ropes", "paint tins", "garden benches", "coat hooks"];
    private static readonly string[] Happenings = ["was looked at again and found to be in fair condition", "took longer than expected because of the wet ground",
        "had been moved without anybody writing it down", "cost a little less than the year before", "gave rise to a long talk about who had last used it",
        "was left as it is until the weather turns", "was counted twice, with the same result both times", "needs a second coat, in the opinion of most",
        "was praised by visitors from the next valley", "was found behind the stage, dusty but complete", "was returned with one corner damaged",
        "has been lent out since the spring and came back in good order"];
    private static readonly string[] Asides = ["Nobody objected.", "There was some laughter about this.", "The older members remembered it differently.",
        "A short pause followed while the window was closed.", "This had been said in much the same words the year before.", "The figure was read out twice.",
        "No decision was needed.", "It was agreed that this was good news.", "The matter was then left alone.", "Somebody had brought cake."];

    private static readonly string[] Months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    internal static string Write(JsonElement asked, int scale)
    {
        var kind = asked.GetProperty("fill").GetString()!;
        var random = new Random(asked.GetProperty("seed").GetInt32());
        var size = asked.GetProperty("kb").GetInt32() * 1024 * scale;
        var facts = asked.TryGetProperty("facts", out var given) ? given.EnumerateArray().Select(fact => fact.GetString()!).ToArray() : [];
        var text = new StringBuilder(asked.TryGetProperty("title", out var title) ? $"# {title.GetString()}\n\n" : "");
        var number = 0;
        for (var placed = 0; text.Length < size || placed < facts.Length;)
        {
            text.Append(Paragraph(kind, random, ++number)).Append("\n\n");
            // Spread from about a tenth to nine tenths of the document.
            if (placed < facts.Length && text.Length >= size * (0.1 + 0.8 * (placed + 0.5) / facts.Length)) text.Append(facts[placed++]).Append("\n\n");
        }
        if (asked.TryGetProperty("last", out var last)) text.Append(last.GetString()).Append('\n');
        return text.ToString();
    }

    private static string Paragraph(string kind, Random random, int number)
    {
        string Pick(string[] from) => from[random.Next(from.Length)];
        return kind switch
        {
            "minutes" => $"{number}. {Pick(Names)} reported on {Pick(Things)} at {Pick(Places)}: the lot {Pick(Happenings)}. {Pick(Names)} added that {random.Next(3, 60)} of them " +
                $"were counted in {Pick(Months)}, {random.Next(1, 9)} fewer than the list says. {Pick(Asides)} {Pick(Names)} and {Pick(Names)} will keep an eye on it. {Pick(Asides)}",
            "offers" => $"Item {number:000}: {Pick(Things)}, {random.Next(4, 80)} pieces, lot {random.Next(1000, 9999)}-{(char)('A' + random.Next(26))}. Price per piece {random.Next(3, 190)}.{random.Next(10, 99)}, " +
                $"delivery to {Pick(Places)} {random.Next(15, 140)}.00, ready in {random.Next(2, 30)} days. Contact {Pick(Names)}. Remark: a similar lot {Pick(Happenings)}.",
            "register" => $"| {number:0000} | {random.Next(1874, 1961)} | {Pick(Names)} | {Pick(Places)} | {Pick(Things)} ({random.Next(1, 40)}) | {Pick(Happenings)} | {Pick(Asides)} |",
            "letters" => $"{random.Next(1, 29)} {Pick(Months)}. Dear {Pick(Names).Split(' ')[0]}, thank you for your lines about {Pick(Places)}. Of the {Pick(Things)} I can only say that the lot {Pick(Happenings)}. " +
                $"{Pick(Names)} sends regards, and so does {Pick(Names)}, who walked here from {Pick(Places)} in {random.Next(20, 190)} minutes. {Pick(Asides)} Yours, {Pick(Names).Split(' ')[0]}.",
            "journal" => $"{random.Next(1, 29)} {Pick(Months)}, {random.Next(6, 21):00}:{random.Next(0, 60):00}. Went to {Pick(Places)} with {Pick(Names)}. The {Pick(Things)} there: the lot {Pick(Happenings)}. " +
                $"{random.Next(2, 24)} degrees, wind from the {new[] { "north", "south", "east", "west" }[random.Next(4)]}. {Pick(Asides)} Back after {random.Next(1, 9)} hours, {random.Next(2, 31)} km on foot.",
            "log" => $"2026-{random.Next(10, 13)}-{random.Next(1, 29):00}T{random.Next(0, 24):00}:{random.Next(0, 60):00}:{random.Next(0, 60):00} request={number} attempt={random.Next(1, 3)} " +
                $"answer after {random.Next(40, 900)} ms, {random.Next(18, 60)} bytes, signal {random.Next(41, 99)} %, line {Pick(["steady", "noisy", "steady", "slow to open", "steady"])}",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such document.")
        };
    }
}
