using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed class FixturePolicy : ICommandInterpolationPolicy
    {
        public ValueTask<CommandInterpolationDecision> EvaluateAsync(
            CommandInterpolationRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(request.Command.Contains("forbidden", StringComparison.Ordinal)
                ? new CommandInterpolationDecision(false, "the fixture rule forbids it")
                : CommandInterpolationDecision.Allow);
    }

    // Managed exec (no sidecar) in an owned workspace root, the fixture policy and a
    // model catalog of test-model and alternate-model.
    private static volatile ConversationCompactionOutcome CompactionOutcome = new("not_needed", "Nothing to do.");
    private static volatile Func<Task<ConversationCompactionOutcome>> CompactionWork = () => Task.FromResult(CompactionOutcome);
    private static readonly CompactionWaitClock CompactionClock = new();

    /// <summary>The system clock, except that the channel /compact wait elapses at once while <see cref="Elapsed"/> is set.</summary>
    private sealed class CompactionWaitClock : TimeProvider
    {
        internal volatile bool Elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Elapsed && dueTime == BuiltInCommands.ChannelCompactionWait ? TimeSpan.Zero : dueTime, period);
    }

    private static DatabaseApplicationFactory CommandFactory(string connectionString, CurrentUser owner, string root) =>
        new(connectionString, owner, root, services =>
        {
            services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new ModelCatalogHandler());
            services.RemoveAll<ICommandInterpolationPolicy>();
            services.AddSingleton<ICommandInterpolationPolicy, FixturePolicy>();
            // A manual compaction that ends as the test says (not started, as in every other test, until a test starts it).
            services.RemoveAll<ManualConversationCompactionService>();
            services.AddSingleton(new ManualConversationCompactionService(
                (_, _, _, _) => CompactionWork(), NullLogger.Instance));
            // The test clock for /compact's wait: only that timer can be made to fire at once.
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(CompactionClock);
            services.RemoveAll<CommandInterpolationRunner>();
            services.AddSingleton(sp => new CommandInterpolationRunner(
                new TestOwnerRuntimes(new InProcessExecRuntime(root => sp.GetRequiredService<WorkspaceSettings>().EnsureAgentWorkspace(root.OwnerUserId, root.AgentId))),
                sp.GetRequiredService<ICommandInterpolationPolicy>(), NullLogger<CommandInterpolationRunner>.Instance));
        });

    private static void WriteTemplate(string root, Guid owner, Guid agentId, string directory, string name, string content)
    {
        var path = Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.ToString("D"), agentId.ToString("D"), directory);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, name), content);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    // Templates belong to the instance and outlive the account that made one, so a test removes what it adds.
    private static async Task DeleteCommandTemplateAsync(string connectionString, string name)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM command_templates WHERE name=@name", connection);
        command.Parameters.AddWithValue("name", name);
        await command.ExecuteNonQueryAsync();
    }

    private static Task<HttpResponseMessage> CommandAsync(HttpClient client, Guid conversationId, string name,
        string? arguments = null, string? requestId = null) =>
        client.PostAsJsonAsync($"/api/conversations/{conversationId}/commands", new { name, arguments, requestId });

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CommandRegistryPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task CommandTemplatesAreRevisionedAndResolveWithOwnerPrecedenceAndDiagnostics()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"command-templates-{Guid.NewGuid():N}", "Command Templates"));
            var root = Directory.CreateTempSubdirectory("harness-command-templates-").FullName;
            await DeleteCommandTemplateAsync(connectionString, "review");
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);

                var created = await JsonAsync(await client.PostAsJsonAsync("/api/command-templates", new
                {
                    name = "review",
                    content = "---\ndescription: Global review\nargument-hint: <pr>\n---\nGlobal review of $1"
                }), HttpStatusCode.Created);
                var templateId = created.GetProperty("id").GetGuid();
                Assert.Equal((1, "Global review", "<pr>", false),
                    (created.GetProperty("revision").GetInt32(), created.GetProperty("description").GetString(),
                     created.GetProperty("argumentHint").GetString(), created.GetProperty("subagent").GetBoolean()));
                Assert.Equal("command_name_reserved", (await JsonAsync(await client.PostAsJsonAsync("/api/command-templates",
                    new { name = "cancel", content = "x" }), HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.Equal("command_name_conflict", (await JsonAsync(await client.PostAsJsonAsync("/api/command-templates",
                    new { name = "review", content = "x" }), HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.Contains("not supported", (await JsonAsync(await client.PostAsJsonAsync("/api/command-templates",
                        new { name = "other", content = "---\nallowed-tools: Bash\n---\nx" }), HttpStatusCode.BadRequest))
                    .GetProperty("error").GetString(), StringComparison.Ordinal);
                await JsonAsync(await client.PostAsJsonAsync("/api/command-templates", new { name = "Bad", content = "x" }),
                    HttpStatusCode.BadRequest);
                Assert.Equal("stale_revision", (await JsonAsync(await client.PutAsJsonAsync($"/api/command-templates/{templateId}",
                        new { name = "review", content = "Changed $1", expectedRevision = 7 }), HttpStatusCode.Conflict))
                    .GetProperty("code").GetString());
                await JsonAsync(await client.PutAsJsonAsync($"/api/command-templates/{templateId}",
                    new { name = "review", content = "x" }), HttpStatusCode.BadRequest);
                var updated = await JsonAsync(await client.PutAsJsonAsync($"/api/command-templates/{templateId}",
                    new { name = "review", content = "---\ndescription: Global review\n---\nGlobal review of $1", expectedRevision = 1 }),
                    HttpStatusCode.OK);
                Assert.Equal(2, updated.GetProperty("revision").GetInt32());
                Assert.Contains("review", (await JsonAsync(await client.GetAsync("/api/command-templates"),
                    HttpStatusCode.OK)).EnumerateArray().Select(template => template.GetProperty("name").GetString()));

                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "review.md", "Workspace review");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "deploy.md",
                    "---\ndescription: Deploy\n---\nDeploy $1");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "status.md", "Shadowed status");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "Bad.md", "Bad name");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".opencode/command", "deploy.md", "OpenCode deploy");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".claude/commands", "claude-only.md",
                    "---\nallowed-tools: Bash(git:*)\n---\nFrom Claude");

                Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/commands")).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/commands?conversation_id={Guid.NewGuid()}")).StatusCode);
                var listing = await JsonAsync(await client.GetAsync($"/api/commands?conversation_id={conversation.Id}"), HttpStatusCode.OK);
                var commands = listing.GetProperty("commands").EnumerateArray()
                    .Select(command => (command.GetProperty("name").GetString()!, command.GetProperty("source").GetString()!,
                        command.GetProperty("kind").GetString()!))
                    // The global list is shared with whatever else runs against this instance.
                    .Where(command => command.Item2 != "global" || command.Item1 == "review").ToArray();
                Assert.Equal(
                [
                    ("new", "builtin", "control"), ("stop", "builtin", "control"), ("model", "builtin", "control"),
                    ("think", "builtin", "control"), ("status", "builtin", "control"), ("help", "builtin", "control"),
                    ("compact", "builtin", "control"), ("init", "builtin", "turn"), ("btw", "builtin", "control"),
                    ("goal", "builtin", "turn"), ("mcp", "builtin", "control"),
                    ("claude-only", "claude", "turn"), ("deploy", "workspace", "turn"), ("review", "global", "turn"),
                ], commands);
                var stop = listing.GetProperty("commands")[1];
                Assert.Equal("cancel", Assert.Single(stop.GetProperty("aliases").EnumerateArray()).GetString());
                Assert.Equal(".harness/commands/deploy.md", listing.GetProperty("commands").EnumerateArray()
                    .Single(command => command.GetProperty("name").GetString() == "deploy").GetProperty("path").GetString());
                var diagnostics = listing.GetProperty("diagnostics").EnumerateArray()
                    .Select(item => (item.GetProperty("severity").GetString()!, item.GetProperty("path").GetString()!,
                        item.GetProperty("message").GetString()!)).ToArray();
                Assert.Contains(diagnostics, item => item is ("error", ".harness/commands/Bad.md", _));
                Assert.Contains(diagnostics, item => item.Item2 == ".harness/commands/review.md"
                    && item.Item3.Contains("the global templates", StringComparison.Ordinal));
                Assert.Contains(diagnostics, item => item.Item2 == ".harness/commands/status.md"
                    && item.Item3.Contains("built-in /status", StringComparison.Ordinal));
                Assert.Contains(diagnostics, item => item.Item2 == ".opencode/command/deploy.md"
                    && item.Item3.Contains(".harness/commands/deploy.md", StringComparison.Ordinal));
                Assert.Contains(diagnostics, item => item is ("warning", ".claude/commands/claude-only.md", _));

                Assert.Equal("stale_revision", (await JsonAsync(await client.DeleteAsync(
                    $"/api/command-templates/{templateId}?expectedRevision=1"), HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(
                    $"/api/command-templates/{templateId}?expectedRevision=2")).StatusCode);
                // A template that is already gone says so and what to do, instead of a bare 404.
                Assert.Contains("no longer exists", (await JsonAsync(await client.DeleteAsync(
                    $"/api/command-templates/{templateId}?expectedRevision=2"), HttpStatusCode.NotFound)).GetProperty("error").GetString());
                listing = await JsonAsync(await client.GetAsync($"/api/commands?conversation_id={conversation.Id}"), HttpStatusCode.OK);
                Assert.Equal("workspace", listing.GetProperty("commands").EnumerateArray()
                    .Single(command => command.GetProperty("name").GetString() == "review").GetProperty("source").GetString());
            }
            finally
            {
                await DeleteCommandTemplateAsync(connectionString, "review");
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task WebCommandsRunBuiltInsAndAdmitExpandedTemplateTurns()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"web-commands-{Guid.NewGuid():N}", "Web Commands"));
            var root = Directory.CreateTempSubdirectory("harness-web-commands-").FullName;
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var workspace = Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), conversation.AgentId.ToString("D"));
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "deploy.md",
                    "---\ndescription: Deploy\n---\nDeploy $1 using $2.\nState: !`echo run >> runs.txt; wc -l < runs.txt; printf '%s|' \"$@\"`");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "denied.md", "Never !`forbidden thing`");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "switch.md", "---\nmodel: test-model\n---\nUse $ARGUMENTS");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "unknown-model.md", "---\nmodel: invented\n---\nx");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "aside.md", "---\nsubagent: true\n---\nExplore $ARGUMENTS");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "aside-shell.md",
                    "---\nsubagent: true\n---\nExplore !`echo ran > aside-shell.txt`");

                var status = await JsonAsync(await CommandAsync(client, conversation.Id, "status"), HttpStatusCode.OK);
                Assert.Equal(("status", "reply", "command_status", "info"),
                    (status.GetProperty("command").GetString(), status.GetProperty("outcome").GetString(),
                     status.GetProperty("disposition").GetString(), status.GetProperty("tone").GetString()));
                Assert.Contains("Conversation: Run conversation\n", status.GetProperty("message").GetString(), StringComparison.Ordinal);
                Assert.Contains("Run: idle", status.GetProperty("message").GetString(), StringComparison.Ordinal);
                Assert.Equal("command_arguments_rejected", (await JsonAsync(await CommandAsync(client, conversation.Id, "status", "x"),
                    HttpStatusCode.BadRequest)).GetProperty("code").GetString());
                Assert.Equal("unknown_command", (await JsonAsync(await CommandAsync(client, conversation.Id, "nonexistent"),
                    HttpStatusCode.NotFound)).GetProperty("code").GetString());
                await JsonAsync(await CommandAsync(client, conversation.Id, "/status"), HttpStatusCode.BadRequest);
                Assert.Equal(HttpStatusCode.NotFound, (await CommandAsync(client, Guid.NewGuid(), "status")).StatusCode);
                var help = (await JsonAsync(await CommandAsync(client, conversation.Id, "help"), HttpStatusCode.OK))
                    .GetProperty("message").GetString()!;
                Assert.StartsWith("Harness commands\n/new — start a fresh conversation\n/stop or /cancel [all] — stop the active response; all also stops its subagents\n",
                    help, StringComparison.Ordinal);
                Assert.Contains("\n/deploy — Deploy", help, StringComparison.Ordinal);

                var model = await JsonAsync(await CommandAsync(client, conversation.Id, "model", "alternate-model"), HttpStatusCode.OK);
                Assert.Equal("command_model_selected", model.GetProperty("disposition").GetString());
                Assert.Equal("alternate-model", model.GetProperty("conversation").GetProperty("selectedModel").GetString());
                Assert.Equal("command_thinking_listed", (await JsonAsync(await CommandAsync(client, conversation.Id, "think"),
                    HttpStatusCode.OK)).GetProperty("disposition").GetString());

                var fresh = await JsonAsync(await CommandAsync(client, conversation.Id, "new", requestId: "new-1"), HttpStatusCode.Created);
                var again = await JsonAsync(await CommandAsync(client, conversation.Id, "new", requestId: "new-1"), HttpStatusCode.Created);
                var freshConversation = fresh.GetProperty("conversation");
                Assert.Equal(("conversation", "New conversation", "alternate-model"),
                    (fresh.GetProperty("outcome").GetString(), freshConversation.GetProperty("title").GetString(),
                     freshConversation.GetProperty("selectedModel").GetString()));
                Assert.Equal(freshConversation.GetProperty("id").GetGuid(), again.GetProperty("conversation").GetProperty("id").GetGuid());
                Assert.Equal(2L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM conversations WHERE agent_id=@id", conversation.AgentId));

                var init = await JsonAsync(await CommandAsync(client, conversation.Id, "init", "tests first"), HttpStatusCode.Accepted);
                Assert.Equal("turn", init.GetProperty("outcome").GetString());
                var initContent = init.GetProperty("turn").GetProperty("message").GetProperty("content").GetString()!;
                Assert.StartsWith("[Harness command /init · built-in]\nCreate or improve the AGENTS.md file", initContent, StringComparison.Ordinal);
                Assert.Contains("User focus or constraints (honor these): tests first", initContent, StringComparison.Ordinal);
                var initRun = init.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();

                // Interpolation never runs for a turn admission would refuse.
                Assert.Equal("conversation_busy", (await JsonAsync(await CommandAsync(client, conversation.Id, "deploy", "prod"),
                    HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.False(File.Exists(Path.Combine(workspace, "runs.txt")));
                // Also not for a separate-conversation template: its commands run in this conversation's root.
                Assert.Equal("conversation_busy", (await JsonAsync(await CommandAsync(client, conversation.Id, "aside-shell"),
                    HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.False(File.Exists(Path.Combine(workspace, "aside-shell.txt")));
                await CompleteRunAsync(connectionString, initRun, owner.Id, conversation.Id, "Wrote AGENTS.md");

                var deploy = await JsonAsync(await CommandAsync(client, conversation.Id, "deploy", "prod 'blue green' extra", "deploy-1"),
                    HttpStatusCode.Accepted);
                var deployContent = deploy.GetProperty("turn").GetProperty("message").GetProperty("content").GetString()!;
                Assert.Equal("""
                    [Harness command /deploy · .harness/commands/deploy.md]
                    Deploy prod using blue green extra.
                    State:
                    [Harness command output: `echo run >> runs.txt; wc -l < runs.txt; printf '%s|' "$@"` · exit 0]
                    1
                    prod|blue green|extra|
                    [/Harness command output]
                    """.ReplaceLineEndings("\n"), deployContent);
                var replay = await JsonAsync(await CommandAsync(client, conversation.Id, "deploy", "prod 'blue green' extra", "deploy-1"),
                    HttpStatusCode.Accepted);
                Assert.Equal(deploy.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid(),
                    replay.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid());
                Assert.Equal("run\n", await File.ReadAllTextAsync(Path.Combine(workspace, "runs.txt")));
                await CompleteRunAsync(connectionString, deploy.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid(),
                    owner.Id, conversation.Id, "Deployed");

                var denied = await JsonAsync(await CommandAsync(client, conversation.Id, "denied"), HttpStatusCode.UnprocessableEntity);
                Assert.Equal("command_interpolation_denied", denied.GetProperty("code").GetString());
                Assert.Contains("the fixture rule forbids it", denied.GetProperty("error").GetString(), StringComparison.Ordinal);
                Assert.Equal("command_model_unavailable", (await JsonAsync(await CommandAsync(client, conversation.Id, "unknown-model"),
                    HttpStatusCode.UnprocessableEntity)).GetProperty("code").GetString());

                var switched = await JsonAsync(await CommandAsync(client, conversation.Id, "switch", "the small model"), HttpStatusCode.Accepted);
                Assert.Equal("test-model", switched.GetProperty("conversation").GetProperty("selectedModel").GetString());
                Assert.Equal("[Harness command /switch · .harness/commands/switch.md]\nUse the small model",
                    switched.GetProperty("turn").GetProperty("message").GetProperty("content").GetString());
                await CompleteRunAsync(connectionString, switched.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid(),
                    owner.Id, conversation.Id, "Done");

                var aside = await JsonAsync(await CommandAsync(client, conversation.Id, "aside", "the logs", "aside-1"), HttpStatusCode.Accepted);
                var asideConversation = aside.GetProperty("conversation");
                Assert.Equal(("conversation", "/aside the logs", conversation.AgentId),
                    (aside.GetProperty("outcome").GetString(), asideConversation.GetProperty("title").GetString(),
                     asideConversation.GetProperty("agentId").GetGuid()));
                Assert.Equal(asideConversation.GetProperty("id").GetGuid(),
                    aside.GetProperty("turn").GetProperty("message").GetProperty("conversationId").GetGuid());
                var asideReplay = await JsonAsync(await CommandAsync(client, conversation.Id, "aside", "the logs", "aside-1"), HttpStatusCode.Accepted);
                Assert.Equal(asideConversation.GetProperty("id").GetGuid(), asideReplay.GetProperty("conversation").GetProperty("id").GetGuid());
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id));

                var stop = await JsonAsync(await CommandAsync(client, asideConversation.GetProperty("id").GetGuid(), "cancel"), HttpStatusCode.OK);
                Assert.Equal(("command_run_cancelled", "success"),
                    (stop.GetProperty("disposition").GetString(), stop.GetProperty("tone").GetString()));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task StopLeavesTheSubagentsAndStopAllStopsThemToo()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"stop-commands-{Guid.NewGuid():N}", "Stop Commands"));
            var root = Directory.CreateTempSubdirectory("harness-stop-commands-").FullName;
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                async Task<Guid> RunAsync()
                {
                    var run = Guid.NewGuid();
                    await SchemaVersionFivePostgreSqlTests.ExecuteAsync(connectionString, """
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at) VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                        """, ("run", run), ("owner", owner.Id), ("conversation", conversation.Id));
                    return run;
                }
                async Task<Guid> SubagentAsync(Guid main, string handle)
                {
                    var child = Guid.NewGuid();
                    await SchemaVersionFivePostgreSqlTests.ExecuteAsync(connectionString, """
                        INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@child, @owner, @agent, 'Part');
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at) VALUES (@activation, @owner, @child, 'running', clock_timestamp());
                        INSERT INTO team_members (id, owner_user_id, team_conversation_id, parent_conversation_id, conversation_id, handle, title)
                            VALUES (@member, @owner, @parent, @parent, @child, @handle, 'Part');
                        INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id, child_conversation_id, member_id)
                            SELECT @activation, @owner, @parent, @main, execution_scope_id, @child, @member FROM runs WHERE id=@main;
                        """, ("child", child), ("owner", owner.Id), ("agent", conversation.AgentId), ("activation", Guid.NewGuid()),
                        ("member", Guid.NewGuid()), ("parent", conversation.Id), ("handle", handle), ("main", main));
                    return child;
                }
                async Task<string> StopAsync(Guid id, string? arguments = null) =>
                    (await JsonAsync(await CommandAsync(client, id, "stop", arguments), HttpStatusCode.OK)).GetProperty("message").GetString()!;
                Task<long> WorkingAsync() => ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM runs WHERE owner_user_id=@id AND status IN ('queued','running')", owner.Id);

                var main = await RunAsync();
                var first = await SubagentAsync(main, "part-1");
                await SubagentAsync(main, "part-2");
                await SubagentAsync(main, "part-3");
                Assert.Equal(4L, await WorkingAsync());
                Assert.StartsWith("Nothing was stopped.", await StopAsync(conversation.Id, "everything"), StringComparison.Ordinal);
                Assert.Equal(4L, await WorkingAsync());
                Assert.Equal("Stopped the active Harness response. 3 subagents are still working; /stop all stops them too.", await StopAsync(conversation.Id));
                // In a subagent's own transcript it is that subagent.
                Assert.Equal("Stopped the active Harness response.", await StopAsync(first));
                Assert.Equal(2L, await WorkingAsync());
                Assert.Equal("No Harness response is currently active. Pending autonomous follow-ups were stopped. 2 subagents are still working; /stop all stops them too.",
                    await StopAsync(conversation.Id));
                await RunAsync();
                Assert.Equal("Stopped the active Harness response and 2 subagents.", await StopAsync(conversation.Id, "all"));
                Assert.Equal(0L, await WorkingAsync());
                Assert.Equal("No Harness response is currently active. Pending autonomous follow-ups were stopped.", await StopAsync(conversation.Id, "ALL"));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task SubagentChildTranscriptsNeitherListNorRunTemplates()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"child-commands-{Guid.NewGuid():N}", "Child Commands"));
            var root = Directory.CreateTempSubdirectory("harness-child-commands-").FullName;
            await DeleteCommandTemplateAsync(connectionString, "owned");
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var workspace = Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), conversation.AgentId.ToString("D"));
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "mark.md", "Mark !`echo ran > child-marker.txt`");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "elsewhere.md",
                    "---\nsubagent: true\n---\nExplore $ARGUMENTS");
                await JsonAsync(await client.PostAsJsonAsync("/api/command-templates",
                    new { name = "owned", content = "Global $ARGUMENTS" }), HttpStatusCode.Created);

                var child = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                        SELECT @child,owner_user_id,agent_id,'Delegated child',provider_id,selected_model
                        FROM conversations WHERE id=@conversation;
                        INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                        VALUES(@parent,@owner,@conversation,'running',clock_timestamp());
                        INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                            provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status)
                        VALUES(@tool,@owner,@agent,@conversation,@parent,1,1,'delegate',gen_random_uuid(),
                            'subagent_create','{}','subagent_create','pending');
                        INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                        VALUES(@task,@owner,@child,'running',clock_timestamp());
                        INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@task,@owner,@conversation,@conversation,@child,'task-1','Child task',@tool);
                        INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,
                            parent_execution_scope_id,child_conversation_id,member_id)
                        SELECT @task,@owner,@conversation,@parent,execution_scope_id,@child,@task
                        FROM runs WHERE id=@parent;
                        UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id IN (@parent,@task);
                        """, connection);
                    command.Parameters.AddWithValue("child", child);
                    command.Parameters.AddWithValue("conversation", conversation.Id);
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("agent", conversation.AgentId);
                    command.Parameters.AddWithValue("parent", Guid.NewGuid());
                    command.Parameters.AddWithValue("tool", Guid.NewGuid());
                    command.Parameters.AddWithValue("task", Guid.NewGuid());
                    await command.ExecuteNonQueryAsync();
                }

                static string[] Names(JsonElement listing) => listing.GetProperty("commands").EnumerateArray()
                    .Select(command => command.GetProperty("name").GetString()!).ToArray();
                var parentNames = Names(await JsonAsync(await client.GetAsync($"/api/commands?conversation_id={conversation.Id}"),
                    HttpStatusCode.OK));
                Assert.Contains("mark", parentNames);
                Assert.Contains("owned", parentNames);

                // docs/commands.md: in a delegated transcript only /stop, /status and /help.
                var childListing = await JsonAsync(await client.GetAsync($"/api/commands?conversation_id={child}"), HttpStatusCode.OK);
                Assert.Equal(["stop", "status", "help"], Names(childListing));
                Assert.Empty(childListing.GetProperty("diagnostics").EnumerateArray());
                var help = (await JsonAsync(await CommandAsync(client, child, "help"), HttpStatusCode.OK)).GetProperty("message").GetString()!;
                Assert.Equal(4, help.Split('\n').Length);
                foreach (var name in new[] { "mark", "elsewhere", "owned" })
                    Assert.Equal("unknown_command", (await JsonAsync(await CommandAsync(client, child, name, "x", $"child-{name}"),
                        HttpStatusCode.NotFound)).GetProperty("code").GetString());
                Assert.Equal("command_unavailable", (await JsonAsync(await CommandAsync(client, child, "mcp"),
                    HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.False(File.Exists(Path.Combine(workspace, "child-marker.txt")));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM conversations WHERE owner_user_id=@id AND title LIKE '/elsewhere%'", owner.Id));
            }
            finally
            {
                await DeleteCommandTemplateAsync(connectionString, "owned");
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task ConcurrentSeparateConversationRetriesReturnTheAdmittedTurn()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"separate-race-{Guid.NewGuid():N}", "Separate Race"));
            var root = Directory.CreateTempSubdirectory("harness-separate-race-").FullName;
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "aside.md", "---\nsubagent: true\n---\nExplore $ARGUMENTS");
                const string requestId = "aside-race";
                var created = CommandConversationIds.For(conversation.Id, requestId);
                var content = "[Harness command /aside · .harness/commands/aside.md]\nExplore the logs";

                // The first request's transaction: its conversation and turn are written but not yet committed
                // when the second request (same requestId) finds no replay and inserts the same conversation.
                await using var first = new NpgsqlConnection(connectionString);
                await first.OpenAsync();
                await using var transaction = await first.BeginTransactionAsync();
                await using (var insert = new NpgsqlCommand("""
                    INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model, reasoning_effort)
                    SELECT @id, owner_user_id, agent_id, '/aside the logs', provider_id, selected_model, reasoning_effort
                    FROM conversations WHERE id=@source;
                    """, first, transaction))
                {
                    insert.Parameters.AddWithValue("id", created);
                    insert.Parameters.AddWithValue("source", conversation.Id);
                    Assert.Equal(1, await insert.ExecuteNonQueryAsync());
                }
                var admitted = await factory.Services.GetRequiredService<ConversationTurnAdmissionService>()
                    .AdmitInTransactionAsync(first, transaction, owner.Id, created, content, requestId, [], CancellationToken.None);
                Assert.Equal(ConversationTurnAdmissionStatus.Admitted, admitted.Status);

                var second = CommandAsync(client, conversation.Id, "aside", "the logs", requestId);
                var waiting = false;
                await using (var observer = new NpgsqlConnection(connectionString))
                {
                    await observer.OpenAsync();
                    await using var blocked = new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                            WHERE datname=current_database() AND wait_event_type='Lock'
                              AND application_name = current_setting('application_name')
                              AND query LIKE '%INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id%')
                        """, observer);
                    for (var attempt = 0; attempt < 600 && !waiting && !second.IsCompleted; attempt++)
                    {
                        waiting = (bool)(await blocked.ExecuteScalarAsync())!;
                        if (!waiting) await Task.Delay(50);
                    }
                }
                Assert.True(waiting, "The second request did not reach the conversation insert.");
                await transaction.CommitAsync();

                var replayed = await JsonAsync(await second, HttpStatusCode.Accepted);
                Assert.Equal((created, admitted.RunId!.Value),
                    (replayed.GetProperty("conversation").GetProperty("id").GetGuid(),
                     replayed.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid()));
                Assert.Equal(1L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM runs WHERE conversation_id=@id", created));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        [PostgreSqlFact]
        public async Task ChannelGenericCommandsKeepBuiltInsAndAdmitTemplateMessagesInOrder()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-registry-{Guid.NewGuid():N}", "Channel Registry"));
            var root = Directory.CreateTempSubdirectory("harness-channel-commands-").FullName;
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "deploy.md", "Deploy $1: !`echo ok`");
                WriteTemplate(root, owner.Id, conversation.AgentId, ".harness/commands", "aside.md", "---\nsubagent: true\n---\nExplore");
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));

                async Task<ChannelInboundReceipt> ProcessAsync(ChannelInboundEnvelope envelope)
                {
                    await inbox.ReceiveAsync(account, envelope, CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return receipt;
                }
                Task<string> Disposition(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", id);
                Task<string> Response(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_outbox WHERE source_event_id=@id", id);
                ChannelInboundEnvelope Command(string id, string name, string? argument = null) =>
                    Envelope(id, "allowed", argument) with { Kind = "command", CommandName = name };

                using (var page = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>().Subscribe(owner.Id, conversation.Id)!)
                {
                    var stop = await ProcessAsync(Command("stop", "stop"));
                    Assert.Equal("command_no_active_run", await Disposition(stop.Id));
                    Assert.True(page.DurableStateChanges.TryRead(out _)); // It pauses an active goal, which an open page shows.
                }
                var help = await ProcessAsync(Command("help", "help"));
                var helpText = await Response(help.Id);
                Assert.StartsWith("""
                    Harness commands
                    /new — start a fresh conversation
                    /stop or /cancel [all] — stop the active response; all also stops its subagents
                    /model [exact-model-id] — show or select the model
                    /think [level|default] — show or select the thinking level
                    /status — show this conversation's status
                    /help — show this message
                    """.ReplaceLineEndings("\n"), helpText, StringComparison.Ordinal);
                Assert.Contains("\n/deploy — Template from .harness/commands/deploy.md", helpText, StringComparison.Ordinal);
                // A subagent template runs in a separate conversation, which a binding refuses: channel help leaves it out.
                Assert.DoesNotContain("/aside", helpText, StringComparison.Ordinal);

                // What the adapter refused is answered after authorization, with nothing of the message stored.
                var manyFiles = await ProcessAsync(Command("rejected-files", ChannelRejections.CommandName, "too_many_files"));
                Assert.Equal("attachment_limit", await Disposition(manyFiles.Id));
                Assert.Equal($"Harness accepts at most {AttachmentLimits.TurnLimitDescription}.", await Response(manyFiles.Id));
                var longArgument = await ProcessAsync(Command("rejected-argument", ChannelRejections.CommandName, "argument_too_long:btw"));
                Assert.Equal("command_argument_too_long", await Disposition(longArgument.Id));
                Assert.Equal("The text after /btw is too long for a channel command (at most 500 characters). Shorten it, or send it as an ordinary message.",
                    await Response(longArgument.Id));
                await inbox.ReceiveAsync(account, Envelope("rejected-stranger", "stranger", "too_many_files") with
                { Kind = "command", CommandName = ChannelRejections.CommandName }, CancellationToken.None);
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_outbox o JOIN channel_inbound_events e ON e.id=o.source_event_id WHERE e.owner_user_id=@id AND e.native_user_id='stranger'", owner.Id));

                // A background command that outlives its run: /new waits for it, and both replies say what is going on.
                await using (var seed = new NpgsqlConnection(connectionString))
                {
                    await seed.OpenAsync();
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, provider_id, provider_name, provider_type, provider_model,
                                provider_request_timeout_seconds, execution_scope_id, started_at, completed_at)
                            SELECT @run, c.owner_user_id, c.id, 'succeeded', p.id, p.name, p.type, p.model, 60,
                                (SELECT id FROM execution_scopes WHERE conversation_id=c.id AND kind='ordinary'), clock_timestamp(), clock_timestamp()
                            FROM conversations c JOIN providers p ON p.id=c.provider_id WHERE c.id=@conversation;
                        INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id, status, started_at, command)
                            VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'call', 'running', clock_timestamp(), 'sleep 100');
                        INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command, status, started_at)
                            VALUES (gen_random_uuid(), @owner, @agent, @conversation, @run, @tool, 'sleep 100', 'running', clock_timestamp());
                        """, seed);
                    insert.Parameters.AddWithValue("run", Guid.NewGuid());
                    insert.Parameters.AddWithValue("tool", Guid.NewGuid());
                    insert.Parameters.AddWithValue("owner", owner.Id);
                    insert.Parameters.AddWithValue("agent", conversation.AgentId);
                    insert.Parameters.AddWithValue("conversation", conversation.Id);
                    await insert.ExecuteNonQueryAsync();
                }
                Assert.EndsWith("\nRun: idle\nBackground commands: 1 running",
                    await Response((await ProcessAsync(Command("status-background", "status"))).Id), StringComparison.Ordinal);
                var busy = await ProcessAsync(Command("new-background", "new"));
                Assert.Equal("conversation_busy", await Disposition(busy.Id));
                Assert.Equal("The current Harness conversation is still working: a response is running or a background command has not finished. Try /new again when it is done.",
                    await Response(busy.Id));
                await using (var seed = new NpgsqlConnection(connectionString))
                {
                    await seed.OpenAsync();
                    await using var settle = new NpgsqlCommand("DELETE FROM exec_jobs WHERE conversation_id=@conversation", seed);
                    settle.Parameters.AddWithValue("conversation", conversation.Id);
                    await settle.ExecuteNonQueryAsync();
                }

                // A run paused for its provider: /status says since when, and that it continues by itself.
                var paused = Guid.NewGuid();
                await using (var seed = new NpgsqlConnection(connectionString))
                {
                    await seed.OpenAsync();
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, provider_id, provider_name, provider_type, provider_model,
                                provider_request_timeout_seconds, execution_scope_id, started_at, provider_wait_since, provider_wait_state)
                            SELECT @run, c.owner_user_id, c.id, 'running', p.id, p.name, p.type, p.model, 60,
                                (SELECT id FROM execution_scopes WHERE conversation_id=c.id AND kind='ordinary'), clock_timestamp(),
                                '2026-11-08T14:03:00Z', '{}'::jsonb
                            FROM conversations c JOIN providers p ON p.id=c.provider_id WHERE c.id=@conversation;
                        """, seed);
                    insert.Parameters.AddWithValue("run", paused);
                    insert.Parameters.AddWithValue("conversation", conversation.Id);
                    await insert.ExecuteNonQueryAsync();
                }
                Assert.Matches(@"\nRun: running \(paused: .+ has not responded since 14:03 UTC; it continues by itself\)$",
                    await Response((await ProcessAsync(Command("status-paused", "status"))).Id));
                await using (var seed = new NpgsqlConnection(connectionString))
                {
                    await seed.OpenAsync();
                    await using var remove = new NpgsqlCommand("DELETE FROM runs WHERE id=@run", seed);
                    remove.Parameters.AddWithValue("run", paused);
                    await remove.ExecuteNonQueryAsync();
                }
                // Arguments for a command without one, unknown names and turn commands sent as
                // controls are answered with help, as native argument errors are.
                foreach (var (id, name, argument) in new[] { ("status-args", "status", "extra"), ("unknown", "nonexistent", null),
                             ("turn-control", "init", null) })
                {
                    var receipt = await ProcessAsync(Command(id, name, argument));
                    Assert.Equal("command_help", await Disposition(receipt.Id));
                    Assert.Equal(helpText, await Response(receipt.Id));
                }
                var compact = await ProcessAsync(Command("compact", "compact"));
                Assert.Equal("command_compaction_unavailable", await Disposition(compact.Id));
                // A channel has only the reply: /compact waits for the compaction it started and says how it ended.
                var compaction = factory.Services.GetRequiredService<ManualConversationCompactionService>();
                await compaction.StartAsync(CancellationToken.None);
                try
                {
                    foreach (var (id, outcome, disposition, reply) in new[]
                    {
                        ("compact-done", new ConversationCompactionOutcome("compacted", "Committed.", UsageBefore: 9000, UsageAfter: 3000, UsageUnit: "tokens"),
                            "command_compaction_finished", "Compacted older conversation history: context use went from 9,000 to 3,000 tokens."),
                        ("compact-none", new ConversationCompactionOutcome("not_needed", "Usage is below the automatic maintenance threshold."),
                            "command_compaction_not_needed", "Nothing was compacted. Usage is below the automatic maintenance threshold."),
                        ("compact-failed", new ConversationCompactionOutcome("failed", "The summarizer did not answer."),
                            "command_compaction_failed", "Compaction failed; the conversation is unchanged. The summarizer did not answer."),
                    })
                    {
                        CompactionOutcome = outcome;
                        var finished = await ProcessAsync(Command(id, "compact"));
                        Assert.Equal(disposition, await Disposition(finished.Id));
                        Assert.Equal(reply, await Response(finished.Id));
                        // The supervisor frees the conversation's admission after observing the result.
                        for (var attempt = 0; attempt < 500 && compaction.Operation(owner.Id, conversation.Id) is not null; attempt++)
                            await Task.Delay(10);
                    }

                    // One that outlasts the wait (the clock says 90 seconds passed): the reply says it is still running.
                    var unfinished = new TaskCompletionSource<ConversationCompactionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                    CompactionWork = () => unfinished.Task;
                    CompactionClock.Elapsed = true;
                    try
                    {
                        var slow = await ProcessAsync(Command("compact-slow", "compact"));
                        Assert.Equal("command_compaction_started", await Disposition(slow.Id));
                        Assert.Equal("Compacting older conversation history; it is taking a while. New messages wait until it is done, and /status shows when that is.",
                            await Response(slow.Id));
                    }
                    finally
                    {
                        CompactionClock.Elapsed = false;
                        unfinished.SetResult(new("not_needed", "Done late."));
                        CompactionWork = () => Task.FromResult(CompactionOutcome);
                    }
                    for (var attempt = 0; attempt < 500 && compaction.Operation(owner.Id, conversation.Id) is not null; attempt++)
                        await Task.Delay(10);

                    // While a compaction is pending, /status says so (new messages wait for it).
                    var pending = Guid.NewGuid();
                    await using (var seed = new NpgsqlConnection(connectionString))
                    {
                        await seed.OpenAsync();
                        await using var insert = new NpgsqlCommand("""
                            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id,
                                    cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest, model,
                                    provider_id, provider_name, provider_type, provider_model, provider_request_timeout_seconds)
                                SELECT @id, c.owner_user_id, c.id, 'pending', 'ordinary_turn', gen_random_uuid(), clock_timestamp(), 1, 0,
                                    repeat('a', 64), p.model, p.id, p.name, p.type, p.model, 60
                                FROM conversations c JOIN providers p ON p.id=c.provider_id WHERE c.id=@conversation AND c.owner_user_id=@owner;
                            """, seed);
                        insert.Parameters.AddWithValue("id", pending);
                        insert.Parameters.AddWithValue("owner", owner.Id);
                        insert.Parameters.AddWithValue("conversation", conversation.Id);
                        await insert.ExecuteNonQueryAsync();
                    }
                    Assert.EndsWith("\nRun: idle\nCompaction: summarizing older history; new messages wait until it is done",
                        await Response((await ProcessAsync(Command("status-compacting", "status"))).Id), StringComparison.Ordinal);
                    await using (var seed = new NpgsqlConnection(connectionString))
                    {
                        await seed.OpenAsync();
                        await using var remove = new NpgsqlCommand("DELETE FROM conversation_compactions WHERE id=@id", seed);
                        remove.Parameters.AddWithValue("id", pending);
                        await remove.ExecuteNonQueryAsync();
                    }
                }
                finally { await compaction.StopAsync(CancellationToken.None); }
                await inbox.ReceiveAsync(account, Envelope("denied-stop", "stranger", null) with { Kind = "command", CommandName = "stop" }, CancellationToken.None);
                await AssertRefusedAtIngressAsync(connectionString, accountId, "message:denied-stop");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));

                var aside = await ProcessAsync(Envelope("aside", "allowed", "/aside now"));
                Assert.Equal(("failed", "command_separate_conversation_unavailable"),
                    (await ScalarAsync<string>(connectionString, "SELECT status FROM channel_inbound_events WHERE id=@id", aside.Id),
                     await Disposition(aside.Id)));

                var deploy = await ProcessAsync(Envelope("deploy", "allowed", "/deploy prod"));
                var deployRun = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", deploy.Id);
                Assert.Equal("""
                    [Harness command /deploy · .harness/commands/deploy.md]
                    Deploy prod:
                    [Harness command output: `echo ok` · exit 0]
                    ok
                    [/Harness command output]
                    """.ReplaceLineEndings("\n"), await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", deployRun));

                // A later template message on the same route waits for the active run without
                // running its interpolation; ordinary slash text stays a message.
                var queued = await ProcessAsync(Envelope("deploy-again", "allowed", "/deploy staging"));
                Assert.Equal(("received", "waiting_for_active_run"),
                    (await ScalarAsync<string>(connectionString, "SELECT status FROM channel_inbound_events WHERE id=@id", queued.Id),
                     await Disposition(queued.Id)));
                await CompleteRunAsync(connectionString, deployRun, owner.Id, conversation.Id, "Deployed");
                await ExecuteAsync(connectionString,
                    "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", queued.Id);
                var queuedReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(queued.Id, queuedReceipt.Id);
                await worker.ProcessAsync(queuedReceipt, CancellationToken.None);
                var stagingRun = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", queued.Id);
                Assert.Contains("Deploy staging:", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", stagingRun), StringComparison.Ordinal);
                await CompleteRunAsync(connectionString, stagingRun, owner.Id, conversation.Id, "Deployed");

                var plain = await ProcessAsync(Envelope("plain", "allowed", "/usr/local is full"));
                var plainRun = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", plain.Id);
                Assert.Equal("/usr/local is full", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", plainRun));
                await CompleteRunAsync(connectionString, plainRun, owner.Id, conversation.Id, "Noted");

                var init = await ProcessAsync(Envelope("init", "allowed", "/init keep it short"));
                var initRun = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", init.Id);
                Assert.StartsWith("[Harness command /init · built-in]\n", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", initRun), StringComparison.Ordinal);

                // The expanded turn keeps the message's provenance: its answer replies there.
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                Assert.Equal("Deployed", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_outbox WHERE source_event_id=@id", deploy.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        // A restart with the final kind and content checks installed keeps them (no drop, re-add and
        // full-table revalidation under an exclusive lock): their constraint rows, and so their OIDs,
        // survive initialization. An installed check with an older definition is still replaced.
        [PostgreSqlFact]
        public async Task InboundEventKindChecksAreKeptWhenAlreadyFinal()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            var connectionString = schema.ConnectionString;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"command-kind-skip-{Guid.NewGuid():N}", "Command Kind Skip");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                async Task<Dictionary<string, (uint Oid, string Definition)>> ChecksAsync()
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var read = new NpgsqlCommand("""
                        SELECT conname, oid, pg_get_constraintdef(oid) FROM pg_constraint
                        WHERE conrelid='channel_inbound_events'::regclass AND contype='c'
                          AND conname IN ('channel_inbound_events_kind_check', 'channel_inbound_events_content_by_kind_check',
                                          'channel_inbound_events_check');
                        """, connection);
                    await using var reader = await read.ExecuteReaderAsync();
                    var checks = new Dictionary<string, (uint, string)>();
                    while (await reader.ReadAsync()) checks.Add(reader.GetString(0), (reader.GetFieldValue<uint>(1), reader.GetString(2)));
                    return checks;
                }
                var installed = await ChecksAsync();
                Assert.Equal(["channel_inbound_events_content_by_kind_check", "channel_inbound_events_kind_check"], installed.Keys.Order());
                await TestDatabase.InitializeAsync(configuration);
                Assert.Equal(installed, await ChecksAsync());

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var older = new NpgsqlCommand("""
                        ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_kind_check;
                        ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_kind_check
                            CHECK (kind IN ('message', 'command', 'start_fresh'));
                        """, connection);
                    await older.ExecuteNonQueryAsync();
                }
                await TestDatabase.InitializeAsync(configuration);
                var replaced = await ChecksAsync();
                Assert.Equal(installed["channel_inbound_events_kind_check"].Definition, replaced["channel_inbound_events_kind_check"].Definition);
                Assert.Equal(installed["channel_inbound_events_content_by_kind_check"].Definition,
                    replaced["channel_inbound_events_content_by_kind_check"].Definition);
                Assert.Equal(2, replaced.Count);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task LegacySemanticCommandKindsMigrateToGenericCommands()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            var connectionString = schema.ConnectionString;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"command-kind-migration-{Guid.NewGuid():N}", "Command Kind Migration");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var accountId = Guid.NewGuid();
            var ids = new Dictionary<string, Guid>();
            try
            {
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await using (var setup = new NpgsqlCommand("""
                        ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_kind_check;
                        ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_content_by_kind_check;
                        INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state, enabled)
                        VALUES (@account, @owner, 'Migration', 'cloak', '{}'::jsonb, 'authenticated', TRUE);
                        """, connection, transaction))
                    {
                        setup.Parameters.AddWithValue("account", accountId);
                        setup.Parameters.AddWithValue("owner", owner.Id);
                        await setup.ExecuteNonQueryAsync();
                    }
                    foreach (var (kind, content) in new[] { ("start_fresh", (string?)null), ("cancel", null), ("status", null),
                                 ("model", "alternate-model"), ("think", "high"), ("help", null) })
                    {
                        ids[kind] = Guid.NewGuid();
                        await using var insert = new NpgsqlCommand("""
                            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                                native_scope_id, native_conversation_id, native_user_id, native_message_id, content)
                            VALUES (@id, @owner, @account, @key, @kind, 'group', 'server', 'channel', 'allowed', @key, @content);
                            """, connection, transaction);
                        insert.Parameters.AddWithValue("id", ids[kind]);
                        insert.Parameters.AddWithValue("owner", owner.Id);
                        insert.Parameters.AddWithValue("account", accountId);
                        insert.Parameters.AddWithValue("key", $"legacy:{kind}");
                        insert.Parameters.AddWithValue("kind", kind);
                        insert.Parameters.Add("content", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)content ?? DBNull.Value;
                        await insert.ExecuteNonQueryAsync();
                    }
                    await transaction.CommitAsync();
                }
                await TestDatabase.InitializeAsync(configuration);
                foreach (var (kind, name, content) in new[] { ("start_fresh", "new", (string?)null), ("cancel", "cancel", null),
                             ("status", "status", null), ("model", "model", "alternate-model"), ("think", "think", "high"), ("help", "help", null) })
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var read = new NpgsqlCommand(
                        "SELECT kind, command_name, content, status FROM channel_inbound_events WHERE id=@id", connection);
                    read.Parameters.AddWithValue("id", ids[kind]);
                    await using var reader = await read.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(("command", name, content, "received"),
                        (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
                }
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var legacy = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                            native_scope_id, native_conversation_id, native_user_id, native_message_id)
                        VALUES (gen_random_uuid(), @owner, @account, 'legacy:after', 'status', 'group', 'server', 'channel', 'allowed', 'after');
                        """, connection);
                    legacy.Parameters.AddWithValue("owner", owner.Id);
                    legacy.Parameters.AddWithValue("account", accountId);
                    var violation = await Assert.ThrowsAsync<PostgresException>(() => legacy.ExecuteNonQueryAsync());
                    Assert.Equal(PostgresErrorCodes.CheckViolation, violation.SqlState);
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
