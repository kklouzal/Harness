using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Coding bindings (docs/channels.md#coding-bindings) against the test database and real sandboxed
/// git: every conversation a project binding creates is a coding conversation of the project,
/// commands work for the binding's allowed users, and a coding turn's final reply carries its change
/// summary (and the optional bounded diff) exactly once.
/// </summary>
public sealed class ChannelCodingBindingPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Fixture : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal required HttpClient Client { get; init; }
        internal required string Root { get; init; }
        internal List<Guid> ExtraUsers { get; } = [];
        internal CodingService Service => Factory.Services.GetRequiredService<CodingService>();
        internal ChannelInboxStore Inbox => Factory.Services.GetRequiredService<ChannelInboxStore>();
        internal ChannelOutboxStore Outbox => Factory.Services.GetRequiredService<ChannelOutboxStore>();
        internal static string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;
        internal Guid AccountId { get; set; }

        internal ChannelAccountContext Account => new(AccountId, Owner.Id, CodingChannelPlugin.Type,
            JsonSerializer.SerializeToElement(new { }));

        internal ChannelInboxWorker Worker() => new(
            Inbox,
            Factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
            Factory.Services.GetRequiredService<ChannelCommandService>(),
            Factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
            Factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
            Factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
            Factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
            Factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
            Factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
            Factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
            Factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
            NullLogger<ChannelInboxWorker>.Instance);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            // Deleting the owner removes bound projects and their bindings in one statement.
            await PostgresTestSupport.DeleteUsers(ConnectionString, [Owner.Id, .. ExtraUsers]);
            if (Directory.Exists(Root))
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private static async Task<Fixture> StartAsync(string prefix)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{prefix}-{Guid.NewGuid():N}", "Coding binding fixture"));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-coding-binding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(root))));
            services.AddSingleton<IChannelPlugin>(new CodingChannelPlugin());
        });
        var fixture = new Fixture { Owner = owner, Factory = factory, Client = factory.CreateClient(), Root = root };
        using var account = await fixture.Client.PostAsJsonAsync("/api/channel-accounts",
            new { name = "Coding bot", type = CodingChannelPlugin.Type, configuration = new { } }, Token);
        Assert.Equal(HttpStatusCode.Created, account.StatusCode);
        fixture.AccountId = (await Json(account)).GetProperty("id").GetGuid();
        await ExecuteAsync("UPDATE channel_accounts SET enabled=TRUE, authentication_state='authenticated' WHERE id=@id",
            fixture.AccountId);
        return fixture;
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

    private static async Task<Guid> CreateProjectAsync(Fixture fixture, Guid agent, string name)
    {
        using var created = await fixture.Client.PostAsJsonAsync("/api/projects", new { name, defaultAgentId = agent }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
    }

    private static Dictionary<string, object?> Binding(Fixture fixture, Guid agent, string name, string channel, string routing,
        Guid? project, bool? attachDiff = null) => new()
        {
            ["accountId"] = fixture.AccountId,
            ["agentId"] = agent,
            ["displayName"] = name,
            ["conversationKind"] = "group",
            ["nativeScopeId"] = "server",
            ["nativeConversationId"] = channel,
            ["routingMode"] = routing,
            ["channelMode"] = "text",
            ["enabled"] = true,
            ["projectId"] = project,
            ["attachDiff"] = attachDiff,
            ["allowedUsers"] = new[] { new { nativeUserId = "allowed", enabled = true } }
        };

    private static async Task<JsonElement> CreateBindingAsync(Fixture fixture, Dictionary<string, object?> body)
    {
        using var response = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static async Task<JsonElement[]> ProjectConversationsAsync(Fixture fixture, Guid project) =>
        (await fixture.Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/conversations", Token))!;

    private static ChannelInboundEnvelope Message(string id, string user, string? content, ChannelNativeAddress address) => new(
        $"message:{id}", "message", "group", address, user, user, id, "group", content, DateTime.UtcNow);

    private static ChannelInboundEnvelope Command(string id, string user, string name, ChannelNativeAddress address,
        string? argument = null) =>
        Message(id, user, argument, address) with { Kind = "command", CommandName = name };

    private static async Task<ChannelInboundReceipt> ProcessAsync(Fixture fixture, ChannelInboxWorker worker,
        ChannelInboundEnvelope envelope)
    {
        await fixture.Inbox.ReceiveAsync(fixture.Account, envelope, Token);
        var receipt = await fixture.Inbox.ClaimAsync(Token) ?? throw new InvalidOperationException("No inbound event was claimed.");
        await worker.ProcessAsync(receipt, Token);
        return receipt;
    }

    private static async Task<(Guid Conversation, Guid Run)> AdmitAsync(Fixture fixture, ChannelInboxWorker worker, string id,
        string content, ChannelNativeAddress address)
    {
        var receipt = await ProcessAsync(fixture, worker, Message(id, "allowed", content, address));
        Assert.Equal("admitted", await ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@id", receipt.Id));
        return (await ScalarAsync<Guid>("SELECT conversation_id FROM channel_inbound_events WHERE id=@id", receipt.Id),
            await ScalarAsync<Guid>("SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id));
    }

    private static async Task CompleteRunAsync(Fixture fixture, Guid run, Guid conversation, string content)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run;
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 1, 'assistant', @content);
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
            """, connection);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("owner", fixture.Owner.Id);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("content", content);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<string> CommandReplyAsync(Guid eventId) =>
        await ScalarAsync<string>("SELECT content FROM channel_outbox WHERE source_event_id=@id", eventId);

    private static async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    private static async Task ExecuteAsync(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(Token);
    }

    [PostgreSqlFact]
    public async Task ProjectBindingsRouteForumPostsTextChannelsAndRotationsToCodingConversations()
    {
        SkipWithoutGit();
        await using var fixture = await StartAsync("coding-binding-routes");
        var agent = await CreateAgentAsync(fixture.Client);
        var project = await CreateProjectAsync(fixture, agent, "Parser");
        var mainCommit = await ScalarAsync<string>("SELECT main_commit FROM projects WHERE id=@id", project);
        var forum = await CreateBindingAsync(fixture, Binding(fixture, agent, "Builds forum", "forum", "subconversation", project));
        var text = await CreateBindingAsync(fixture, Binding(fixture, agent, "Parser chat", "text", "single", project));
        Assert.Equal(project, text.GetProperty("projectId").GetGuid());
        Assert.Equal("Parser", text.GetProperty("projectName").GetString());
        Assert.False(text.GetProperty("attachDiff").GetBoolean());

        // The text channel's canonical conversation codes in the project (worktree created lazily);
        // the forum's binding conversation stays the plain template children are cloned from.
        var textConversation = text.GetProperty("conversationId").GetGuid();
        var listed = await ProjectConversationsAsync(fixture, project);
        var canonical = Assert.Single(listed, row => row.GetProperty("conversationId").GetGuid() == textConversation);
        Assert.Equal(CodingSchema.BranchName("Parser chat", textConversation), canonical.GetProperty("branchName").GetString());
        Assert.StartsWith("harness/parser-chat-", canonical.GetProperty("branchName").GetString());
        Assert.Equal("pending", canonical.GetProperty("worktree").GetProperty("state").GetString());
        Assert.Equal(mainCommit, canonical.GetProperty("baseCommit").GetString());
        Assert.DoesNotContain(listed, row => row.GetProperty("conversationId").GetGuid() == forum.GetProperty("conversationId").GetGuid());

        var worker = fixture.Worker();
        var postA = await AdmitAsync(fixture, worker, "post-a-1", "Fix the lexer", new("server", "forum", "post-a"));
        var postB = await AdmitAsync(fixture, worker, "post-b-1", "Add tests", new("server", "forum", "post-b"));
        var turn = await AdmitAsync(fixture, worker, "text-1", "Explain the parser", new("server", "text", null));
        Assert.Equal(textConversation, turn.Conversation);
        listed = await ProjectConversationsAsync(fixture, project);
        foreach (var child in new[] { postA.Conversation, postB.Conversation })
        {
            var row = Assert.Single(listed, item => item.GetProperty("conversationId").GetGuid() == child);
            Assert.Equal(CodingSchema.BranchName("Builds forum", child), row.GetProperty("branchName").GetString());
            Assert.Equal(mainCommit, row.GetProperty("baseCommit").GetString());
        }
        Assert.NotEqual(postA.Conversation, postB.Conversation);

        // An unlisted sender is still refused before any conversation is created.
        await fixture.Inbox.ReceiveAsync(fixture.Account, Message("post-c-1", "stranger", "hello", new("server", "forum", "post-c")), Token);
        Assert.Null(await fixture.Inbox.ClaimAsync(Token));
        await ChannelTransportPostgreSqlTests.AssertRefusedAtIngressAsync(PostgreSqlFactAttribute.ConnectionString!, fixture.Account.Id, "message:post-c-1");
        Assert.Equal(3, (await ProjectConversationsAsync(fixture, project)).Length);

        foreach (var (conversation, run) in new[] { postA, postB, turn })
            await CompleteRunAsync(fixture, run, conversation, "done");

        // A worktree created by the first run (or a command) puts the branch ref in the repository.
        var textBranch = (await fixture.Service.Store.GetBranchAsync(fixture.Owner.Id, textConversation, Token))!;
        await fixture.Service.EnsureWorktreeAsync(textBranch, Token);

        // /new in the text channel: a fresh coding conversation on a new branch from main; the
        // previous conversation keeps its branch and stays in the project.
        var rotate = await ProcessAsync(fixture, worker, Command("text-new", "allowed", "new", new("server", "text", null)));
        var rotated = await ScalarAsync<Guid>("SELECT conversation_id FROM channel_bindings WHERE id=@id", text.GetProperty("id").GetGuid());
        Assert.NotEqual(textConversation, rotated);
        var rotatedBranch = CodingSchema.BranchName("Parser chat", rotated);
        Assert.Contains($"new branch {rotatedBranch}", await CommandReplyAsync(rotate.Id), StringComparison.Ordinal);
        listed = await ProjectConversationsAsync(fixture, project);
        var fresh = Assert.Single(listed, row => row.GetProperty("conversationId").GetGuid() == rotated);
        Assert.Equal(mainCommit, fresh.GetProperty("baseCommit").GetString());
        var previous = Assert.Single(listed, row => row.GetProperty("conversationId").GetGuid() == textConversation);
        Assert.Equal("active", previous.GetProperty("status").GetString());
        Assert.NotNull(await fixture.Service.Engine.ResolveAsync(textBranch.ProjectRoot, "refs/heads/" + textBranch.BranchName, Token));

        // /new inside a forum post rotates only that post, again to a coding conversation.
        await ProcessAsync(fixture, worker, Command("post-a-new", "allowed", "new", new("server", "forum", "post-a")));
        var rotatedA = await ScalarAsync<Guid>("""
            SELECT conversation_id FROM channel_binding_subconversations WHERE native_subconversation_id='post-a' AND binding_id=@id
            """, forum.GetProperty("id").GetGuid());
        Assert.NotEqual(postA.Conversation, rotatedA);
        Assert.Contains(await ProjectConversationsAsync(fixture, project), row => row.GetProperty("conversationId").GetGuid() == rotatedA);

        // Coding commands from Cloak act on the route's coding conversation for allowed users only.
        var plan = await ProcessAsync(fixture, worker, Command("post-b-plan", "allowed", "plan", new("server", "forum", "post-b")));
        Assert.Equal("coding_mode_set", await ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@id", plan.Id));
        Assert.Equal("plan", await ScalarAsync<string>("SELECT mode FROM coding_conversations WHERE conversation_id=@id", postB.Conversation));
        // /status in a coding conversation names its branch and mode: a channel has no other place to see them.
        var status = await CommandReplyAsync((await ProcessAsync(fixture, worker, Command("post-b-status", "allowed", "status", new("server", "forum", "post-b")))).Id);
        Assert.EndsWith($"\nBranch: {await ScalarAsync<string>("SELECT branch_name FROM project_branches WHERE conversation_id=@id", postB.Conversation)}\nMode: plan",
            status, StringComparison.Ordinal);
        await fixture.Inbox.ReceiveAsync(fixture.Account, Command("post-b-build", "stranger", "build", new("server", "forum", "post-b")), Token);
        Assert.Null(await fixture.Inbox.ClaimAsync(Token));
        Assert.Equal("plan", await ScalarAsync<string>("SELECT mode FROM coding_conversations WHERE conversation_id=@id", postB.Conversation));
        var checkpoints = await ProcessAsync(fixture, worker, Command("text-checkpoints", "allowed", "checkpoints", new("server", "text", null)));
        Assert.Equal("coding_checkpoints", await ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@id", checkpoints.Id));

        // /pr is available once the project has an upstream and the branch exists.
        var help = await ProcessAsync(fixture, worker, Command("help-1", "allowed", "help", new("server", "text", null)));
        var helpText = await CommandReplyAsync(help.Id);
        Assert.Contains("/plan", helpText, StringComparison.Ordinal);
        Assert.DoesNotContain("/pr ", helpText, StringComparison.Ordinal);
        var unavailable = await ProcessAsync(fixture, worker, Command("pr-1", "allowed", "pr", new("server", "text", null)));
        Assert.Equal("command_unavailable", await ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@id", unavailable.Id));
        var saved = await fixture.Factory.Services.GetRequiredService<UpstreamStore>().SaveAsync(fixture.Owner.Id, project, null,
            new(new("octo", "parser"), "main", "harness/", false, null, null, false, null), Token);
        Assert.Equal(UpstreamSaveStatus.Saved, saved.Status);
        var freshBranch = (await fixture.Service.Store.GetBranchAsync(fixture.Owner.Id, rotated, Token))!;
        await fixture.Service.EnsureWorktreeAsync(freshBranch, Token);
        var helpWithUpstream = await ProcessAsync(fixture, worker, Command("help-2", "allowed", "help", new("server", "text", null)));
        Assert.Contains("/pr — push this branch", await CommandReplyAsync(helpWithUpstream.Id), StringComparison.Ordinal);

        // Coding and upstream built-ins are registered natively with the others, within Cloak's bound.
        var native = fixture.Factory.Services.GetRequiredService<CommandRegistry>().NativeChannelCommands.Commands;
        Assert.InRange(native.Count, 1, ChannelNativeCommandSet.Maximum);
        foreach (var name in new[] { "plan", "build", "undo", "redo", "checkpoints", "diff", "pr" })
            Assert.Equal("control", Assert.Single(native, command => command.Name == name).Kind);
    }

    [Fact]
    public void AChangeSummaryThatDoesNotFitTheReplyIsLeftOutWithItsDiff()
    {
        var fits = ChannelOutboxStore.WithChanges(new("Done.", null), "Changed 1 file(s).");
        Assert.Equal("Done.\n\nChanged 1 file(s).", fits?.Content);
        // The caller then drops the generated diff too (it never travels without its summary).
        Assert.Null(ChannelOutboxStore.WithChanges(new(new string('a', ChannelOutboxStore.MaxOutboxContentCharacters), null),
            "Changed 1 file(s)."));
        // A changed file's name may end in a space; the section that lists it stays valid.
        var spaced = ChannelOutboxStore.WithChanges(new("Done.", new(ChannelPresentationKind.TurnResult, "Harness response", "Done.",
            [new(ChannelPresentationSectionKind.Answer, "Response", "Done.")])), "Changed 1 file(s).\n- notes ");
        Assert.Equal("Changed 1 file(s).\n- notes",
            ChannelPresentationContract.Validate(spaced!.Presentation!).Sections[1].Content);
    }

    [PostgreSqlFact]
    public async Task TheFirstMessageWithAnAttachmentCreatesThePendingWorktreeForItsInbox()
    {
        SkipWithoutGit();
        await using var fixture = await StartAsync("coding-binding-attachment");
        var agent = await CreateAgentAsync(fixture.Client);
        var project = await CreateProjectAsync(fixture, agent, "Crashes");
        var text = await CreateBindingAsync(fixture, Binding(fixture, agent, "Crash chat", "text", "single", project));
        var conversation = text.GetProperty("conversationId").GetGuid();
        var address = new ChannelNativeAddress("server", "text", null);
        var envelope = Message("attach-1", "allowed", "Why does this crash?", address) with
        {
            Attachments = [new ChannelAttachmentReference("native-log", "crash.log", "file", "text/plain",
                CodingChannelPlugin.AttachmentBytes.Length, address)]
        };
        var receipt = await ProcessAsync(fixture, fixture.Worker(), envelope);
        Assert.Equal("admitted", await ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@id", receipt.Id));
        var branch = (await fixture.Service.Store.GetBranchAsync(fixture.Owner.Id, conversation, Token))!;
        Assert.Equal("present", branch.WorktreeState);
        var path = await ScalarAsync<string>("SELECT workspace_relative_path FROM message_attachments WHERE source_channel_event_id=@id",
            receipt.Id);
        Assert.Equal(CodingChannelPlugin.AttachmentBytes,
            await File.ReadAllBytesAsync(Path.Combine(fixture.Service.Worktree(branch).ServerPath, path), Token));
    }

    [PostgreSqlFact]
    public async Task ProjectBindingApiValidatesTheProjectAndBoundProjectsCannotBeDeleted()
    {
        SkipWithoutGit();
        await using var fixture = await StartAsync("coding-binding-api");
        var agent = await CreateAgentAsync(fixture.Client);
        var project = await CreateProjectAsync(fixture, agent, "Service");
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            Fixture.ConnectionString, $"coding-binding-other-{Guid.NewGuid():N}", "Other owner"));
        fixture.ExtraUsers.Add(other.Id);
        var store = fixture.Service.Store;
        var foreign = await store.InsertProjectAsync(other.Id, "Foreign", "main", null, null, null, Token);
        var creating = await store.InsertProjectAsync(fixture.Owner.Id, "Unfinished", "main", null, null, null, Token);

        foreach (var (request, status, error) in new (Dictionary<string, object?>, HttpStatusCode, string)[]
                 {
                     (Binding(fixture, agent, "x", "c1", "single", Guid.NewGuid()), HttpStatusCode.NotFound, "project was not found"),
                     (Binding(fixture, agent, "x", "c2", "single", foreign.Id), HttpStatusCode.NotFound, "project was not found"),
                     (Binding(fixture, agent, "x", "c3", "single", creating.Id), HttpStatusCode.Conflict, "still being created"),
                     (Binding(fixture, agent, "x", "c4", "single", Guid.Empty), HttpStatusCode.BadRequest, "Project ID"),
                     (Binding(fixture, agent, "x", "c5", "single", null, attachDiff: true), HttpStatusCode.BadRequest, "Attaching diffs"),
                     (new Dictionary<string, object?>(Binding(fixture, agent, "x", "c6", "single", project)) { ["channelMode"] = "voice" },
                         HttpStatusCode.BadRequest, "text channel"),
                 })
        {
            using var refused = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", request, Token);
            Assert.Equal(status, refused.StatusCode);
            Assert.Contains(error, await refused.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }
        Assert.Empty((await fixture.Client.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings", Token))!);

        var body = Binding(fixture, agent, "Service chat", "service", "single", project, attachDiff: true);
        var binding = await CreateBindingAsync(fixture, body);
        Assert.True(binding.GetProperty("attachDiff").GetBoolean());
        var first = binding.GetProperty("conversationId").GetGuid();

        using (var refused = await fixture.Client.DeleteAsync($"/api/projects/{project}", Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("channel binding(s) (Service chat)", await refused.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }
        // The pre-check names the same blocker, so a client deletes no conversation for a project that would stay.
        using (var check = await fixture.Client.GetAsync($"/api/projects/{project}/deletion", Token))
        {
            Assert.Equal(HttpStatusCode.OK, check.StatusCode);
            Assert.Contains("channel binding(s) (Service chat)", await check.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }

        // An update that keeps the project keeps the conversation; omitted attachDiff keeps its value.
        body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
        body.Remove("attachDiff");
        body["displayName"] = "Service channel";
        binding = await PutAsync(fixture, binding, body);
        Assert.Equal(first, binding.GetProperty("conversationId").GetGuid());
        Assert.True(binding.GetProperty("attachDiff").GetBoolean());

        // Removing the project starts a plain conversation and keeps the coding one in the project.
        body["projectId"] = null;
        body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
        binding = await PutAsync(fixture, binding, body);
        var plain = binding.GetProperty("conversationId").GetGuid();
        Assert.NotEqual(first, plain);
        Assert.Equal(JsonValueKind.Null, binding.GetProperty("projectId").ValueKind);
        Assert.False(binding.GetProperty("attachDiff").GetBoolean());
        Assert.False(await ScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM coding_conversations WHERE conversation_id=@id)", plain));
        Assert.Contains(await ProjectConversationsAsync(fixture, project), row => row.GetProperty("conversationId").GetGuid() == first);
        using (var refused = await fixture.Client.DeleteAsync($"/api/projects/{project}", Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("still has 1 conversation(s)", await refused.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        }

        // Setting it again starts a new coding conversation on its own branch.
        body["projectId"] = project;
        body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
        binding = await PutAsync(fixture, binding, body);
        var again = binding.GetProperty("conversationId").GetGuid();
        Assert.NotEqual(plain, again);
        Assert.Equal(project, await ScalarAsync<Guid>("SELECT project_id FROM coding_conversations WHERE conversation_id=@id", again));

        // The database enforces the shape and owner consistency independently of the API.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            $"UPDATE channel_bindings SET project_id='{foreign.Id}' WHERE id=@id", binding.GetProperty("id").GetGuid()));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "UPDATE channel_bindings SET project_id=NULL, attach_diff=TRUE WHERE id=@id", binding.GetProperty("id").GetGuid()));
    }

    private static async Task<JsonElement> PutAsync(Fixture fixture, JsonElement binding, Dictionary<string, object?> body)
    {
        using var response = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await Json(response);
    }

    [PostgreSqlFact]
    public async Task CodingRepliesCarryTheirChangeSummaryOnceWithABoundedDiff()
    {
        SkipWithoutGit();
        await using var fixture = await StartAsync("coding-binding-replies");
        var agent = await CreateAgentAsync(fixture.Client);
        var project = await CreateProjectAsync(fixture, agent, "Replies");
        var binding = await CreateBindingAsync(fixture, Binding(fixture, agent, "Reply chat", "replies", "single", project, attachDiff: true));
        var bindingId = binding.GetProperty("id").GetGuid();
        var conversation = binding.GetProperty("conversationId").GetGuid();
        var address = new ChannelNativeAddress("server", "replies", null);
        var worker = fixture.Worker();
        var hooks = fixture.Factory.Services.GetRequiredService<CodingRunHooks>();
        var branch = await fixture.Service.EnsureWorktreeAsync(
            (await fixture.Service.Store.GetBranchAsync(fixture.Owner.Id, conversation, Token))!, Token);
        var worktree = fixture.Service.Worktree(branch).ServerPath;
        RunWorker.RunClaim Claim(Guid run) => new(run, fixture.Owner.Id, conversation, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
            null, "test-model", null, TimeSpan.FromSeconds(30), AgentId: agent);

        // Turn 1 changes three files, one larger than the diff bound and one with a control character in its name.
        var first = await AdmitAsync(fixture, worker, "reply-1", "Write the files", address);
        Directory.CreateDirectory(Path.Combine(worktree, "src"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "src", "app.txt"), "hello\n", Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, "odd\u0001name.txt"), "odd\n", Token);
        var big = new StringBuilder();
        for (var line = 0; big.Length < 300 * 1024; line++) big.Append("line ").Append(line).Append(" ünïcödé\n");
        await File.WriteAllTextAsync(Path.Combine(worktree, "big.txt"), big.ToString(), Token);
        await CompleteRunAsync(fixture, first.Run, conversation, "I wrote the files.");

        // The final reply waits for the turn commit instead of being sent without its summary.
        Assert.False(await fixture.Outbox.PrepareNextPresentationAsync(fixture.Owner.Id, Token));
        Assert.Null(await fixture.Outbox.ClaimAsync(Token));
        // While held it wakes no outbox pass (the worker would otherwise spin until the settlement).
        var outboxWake = fixture.Factory.Services.GetRequiredService<ChannelTransportWakeSignal>();
        while (await outboxWake.WaitAsync(TimeSpan.Zero, Token)) { }
        await fixture.Outbox.ProjectResponsesAsync(Token);
        Assert.False(await outboxWake.WaitAsync(TimeSpan.Zero, Token));
        await hooks.CommitTurnAsync(Claim(first.Run), Token);
        Assert.True(await ScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM coding_turn_settlements WHERE run_id=@id)", first.Run));
        var commit = await ScalarAsync<string>("SELECT commit_sha FROM coding_checkpoints WHERE run_id=@id AND kind='turn'", first.Run);

        var item = await fixture.Outbox.ClaimAsync(Token) ?? throw new InvalidOperationException("The reply was not released.");
        var content = item.Delivery.Content;
        Assert.StartsWith("I wrote the files.\n\nChanged 3 files, +", content, StringComparison.Ordinal);
        Assert.Contains($"on {branch.BranchName} (commit {commit[..12]}).", content, StringComparison.Ordinal);
        Assert.Contains("\n- big.txt\n- odd?name.txt\n- src/app.txt", content, StringComparison.Ordinal);
        Assert.DoesNotContain('\u0001', content);
        var changes = Assert.Single(item.Delivery.Presentation!.Sections, section => section.Heading == "Changes");
        Assert.Equal(ChannelPresentationSectionKind.Detail, changes.Kind);
        var diff = Assert.Single(item.Delivery.Attachments!);
        Assert.Equal($"{branch.BranchName["harness/".Length..]}-{commit[..12]}.diff", diff.FileName);
        Assert.Equal("text/x-diff", diff.MediaType);
        var bytes = await ReadAsync(diff);
        Assert.Equal(diff.ByteLength, bytes.Length);
        Assert.InRange(bytes.Length, CodingChannelReplies.MaximumDiffBytes / 2, CodingChannelReplies.MaximumDiffBytes + 512);
        var patch = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("diff --git a/big.txt b/big.txt", patch, StringComparison.Ordinal);
        Assert.EndsWith($"[Harness: this diff was cut at 256 KiB; the complete change is commit {commit} on {branch.BranchName}.]\n", patch,
            StringComparison.Ordinal);
        Assert.DoesNotContain('�', patch);

        // A retried delivery resends the same reply and file; the summary is not appended again.
        await fixture.Outbox.CompleteAsync(item, new(ChannelSendOutcome.Retryable, "transient"), Token);
        await ExecuteAsync("UPDATE channel_outbox SET available_at=clock_timestamp() WHERE id=@id", item.Id);
        var retry = await fixture.Outbox.ClaimAsync(Token) ?? throw new InvalidOperationException("The retry was not claimed.");
        Assert.Equal(item.Id, retry.Id);
        Assert.Equal(content, retry.Delivery.Content);
        Assert.Equal(1, content.Split("Changed 3 files").Length - 1);
        Assert.Equal(bytes, await ReadAsync(Assert.Single(retry.Delivery.Attachments!)));
        await fixture.Outbox.CompleteAsync(retry, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-1"), Token);

        // Turn 2 changes nothing: no summary and no file.
        var second = await AdmitAsync(fixture, worker, "reply-2", "Just answer", address);
        await CompleteRunAsync(fixture, second.Run, conversation, "Nothing to change.");
        await hooks.CommitTurnAsync(Claim(second.Run), Token);
        var unchanged = await fixture.Outbox.ClaimAsync(Token) ?? throw new InvalidOperationException("The second reply was not released.");
        Assert.Equal("Nothing to change.", unchanged.Delivery.Content);
        Assert.Empty(unchanged.Delivery.Attachments!);
        await fixture.Outbox.CompleteAsync(unchanged, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-2"), Token);

        // Turn 3 without attachDiff: the summary only.
        await ExecuteAsync("UPDATE channel_bindings SET attach_diff=FALSE WHERE id=@id", bindingId);
        var third = await AdmitAsync(fixture, worker, "reply-3", "Edit the app", address);
        await File.WriteAllTextAsync(Path.Combine(worktree, "src", "app.txt"), "hello\nworld\n", Token);
        await CompleteRunAsync(fixture, third.Run, conversation, "Edited.");
        await hooks.CommitTurnAsync(Claim(third.Run), Token);
        var summaryOnly = await fixture.Outbox.ClaimAsync(Token) ?? throw new InvalidOperationException("The third reply was not released.");
        Assert.StartsWith("Edited.\n\nChanged 1 file, +1/-0, on ", summaryOnly.Delivery.Content, StringComparison.Ordinal);
        Assert.EndsWith("\n- src/app.txt", summaryOnly.Delivery.Content, StringComparison.Ordinal);
        Assert.Empty(summaryOnly.Delivery.Attachments!);
        await fixture.Outbox.CompleteAsync(summaryOnly, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-3"), Token);

        // A settlement that never arrives (a restart before the commit) delays the reply only for its bound.
        var fourth = await AdmitAsync(fixture, worker, "reply-4", "Again", address);
        await CompleteRunAsync(fixture, fourth.Run, conversation, "Answered.");
        Assert.Null(await fixture.Outbox.ClaimAsync(Token));
        await ExecuteAsync($"UPDATE runs SET completed_at=clock_timestamp() - interval '{CodingChannelReplies.SettlementWaitSeconds + 5} seconds' WHERE id=@id",
            fourth.Run);
        var released = await fixture.Outbox.ClaimAsync(Token) ?? throw new InvalidOperationException("The unsettled reply was not released.");
        Assert.Equal("Answered.", released.Delivery.Content);
    }

    private static async Task<byte[]> ReadAsync(ChannelAttachmentUpload attachment)
    {
        await using var stream = await attachment.OpenReadAsync(Token);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Token);
        return copy.ToArray();
    }

    [Fact]
    public void ChangeSummaryPathsCannotForgeLinesAndStayBoundedWithoutSplittingPairs()
    {
        Assert.Equal("a?b?c", CodingChannelReplies.DisplayPath("a\nb\u0007c"));
        var emoji = new string('x', CodingChannelReplies.MaximumPathCharacters - 2) + "😀😀";
        var bounded = CodingChannelReplies.DisplayPath(emoji);
        // The cut before the pair keeps the pair whole: one character shorter than the bound.
        Assert.Equal(CodingChannelReplies.MaximumPathCharacters - 1, bounded.Length);
        Assert.Equal(new string('x', CodingChannelReplies.MaximumPathCharacters - 2) + "…", bounded);
        Assert.EndsWith("…", bounded, StringComparison.Ordinal);
        Assert.True(TextBounds.IsPersistable(bounded));
        Assert.Equal("src/app.ts", CodingChannelReplies.DisplayPath("src/app.ts"));
    }

    private sealed class CodingChannelPlugin : IChannelPlugin, IChannelInboundTextCapability,
        IChannelInboundGroupMessagesCapability, IChannelInboundThreadsCapability, IChannelInboundAttachmentsCapability
    {
        internal const string Type = "test-coding-channel";
        internal static readonly byte[] AttachmentBytes = "crash log\n"u8.ToArray();

        public Task DownloadAsync(ChannelAccountContext account, ChannelAttachmentReference attachment, Func<long, Stream> openDestination,
            CancellationToken cancellationToken) => openDestination(AttachmentBytes.Length).WriteAsync(AttachmentBytes, cancellationToken).AsTask();

        public long DownloadMemoryWeight(ChannelAttachmentReference attachment) => AttachmentBytes.Length;

        public ChannelPluginDescriptor Descriptor { get; } = new(
            Type,
            "Test coding channel",
            ChannelCapabilities.InboundText | ChannelCapabilities.InboundGroupMessages | ChannelCapabilities.InboundThreads
            | ChannelCapabilities.InboundAttachments,
            [],
            ChannelBindingPresentationDescriptor.Generic with
            {
                Group = ChannelBindingPresentationDescriptor.Generic.Group! with
                {
                    ThreadId = new("Native thread ID", "The exact provider thread ID.", Required: false),
                    Subconversations = new("One conversation per child", "Dynamically route child conversations.")
                }
            });
    }
}
