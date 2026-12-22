using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UpstreamPostgreSqlTests
{
    private const string Token = "github_pat_upstream_fixture_0123456789abcdef";

    private sealed class Harness : IAsyncDisposable
    {
        internal required CurrentUser Owner { get; init; }
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal required HttpClient Client { get; init; }
        internal required GitHttpFixture Git { get; init; }
        internal required FakeGitHubApi Api { get; init; }
        internal required FakeUpstreamDirectory Directory { get; init; }
        internal required string Root { get; init; }
        internal required Guid ProjectId { get; init; }
        internal required string Seed { get; init; }
        internal string ProjectRepository => ProjectRepositoryOf(ProjectId);
        internal string ProjectRepositoryOf(Guid project) => RepositoryOf(Root, Owner.Id, project);
        internal string Upstream => Git.Repository("octo", "widgets");
        internal UpstreamService Service => Factory.Services.GetRequiredService<UpstreamService>();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await Api.DisposeAsync();
            await Git.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(PostgreSqlFactAttribute.ConnectionString!, Owner.Id);
            if (System.IO.Directory.Exists(Root)) System.IO.Directory.Delete(Root, recursive: true);
        }
    }

    private static string RepositoryOf(string root, Guid owner, Guid project) =>
        Path.Combine(root, WorkspaceSettings.UsersDirectory, owner.ToString("D"), "projects", project.ToString("D"), "repo.git");

    private static async Task<Harness> StartAsync(Action<IServiceCollection>? configureServices = null)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"upstream-{Guid.NewGuid():N}", "Upstream fixture"));
        var root = Path.Combine(Path.GetTempPath(), "harness-upstream-" + Guid.NewGuid().ToString("N"));
        var git = await GitHttpFixture.StartAsync(Path.Combine(root, "github"), Token);
        var api = await FakeGitHubApi.StartAsync(git);
        var upstream = git.Repository("octo", "widgets");
        FixtureGit.InitBare(upstream);
        var seed = FixtureGit.Commit(upstream, null, "seed", "seed");
        FixtureGit.Run(upstream, "update-ref", "refs/heads/main", seed);
        var directory = new FakeUpstreamDirectory { Owner = owner.Id };
        var project = Guid.NewGuid();
        directory.Projects[project] = new(project, owner.Id, "Demo Project", "main");
        await ProjectRowAsync(owner.Id, project, "Demo Project", seed);
        FixtureGit.InitBare(RepositoryOf(root, owner.Id, project));
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IUpstreamProjectDirectory>();
            services.AddSingleton<IUpstreamProjectDirectory>(directory);
            services.RemoveAll<UpstreamEndpoints>();
            services.AddSingleton(UpstreamEndpoints.Loopback(git.BaseAddress, api.BaseAddress));
            services.RemoveAll<UpstreamCredentialProtector>();
            services.AddSingleton(new UpstreamCredentialProtector(RandomNumberGenerator.GetBytes(32)));
            configureServices?.Invoke(services);
        });
        return new Harness
        {
            Owner = owner,
            Factory = factory,
            Client = factory.CreateClient(),
            Git = git,
            Api = api,
            Directory = directory,
            Root = root,
            ProjectId = project,
            Seed = seed
        };
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> Configure(Harness harness, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await harness.Client.PutAsJsonAsync($"/api/projects/{harness.ProjectId}/upstream", body,
            TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{response.StatusCode}: {text}");
        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static Task<JsonElement> ConfigureWithToken(Harness harness, long? revision = null, bool autoUpdate = true) =>
        Configure(harness, new
        {
            expectedRevision = revision,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = autoUpdate,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        });

    private static async Task MakePollDue(Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE project_pull_requests SET next_poll_at=clock_timestamp() - interval '1 second' WHERE conversation_id=@c", connection);
        command.Parameters.AddWithValue("c", conversationId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>What the projects module does: fetch main, then commit the conversation's work on its branch.</summary>
    private static async Task<(Guid Conversation, string Tip)> StartBranchAsync(Harness harness, string slug, Guid? conversation = null)
    {
        using (var sync = await harness.Client.PostAsync($"/api/projects/{harness.ProjectId}/upstream/sync", null,
                   TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        var main = FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main")!;
        var tip = FixtureGit.Commit(harness.ProjectRepository, main, slug + " work", $"Agent: {slug}");
        var id = conversation ?? Guid.NewGuid();
        harness.Directory.Branches[id] = new(harness.ProjectId, id, slug, tip, $"Work on {slug}", [$"Agent: start {slug}"]);
        await BranchRowAsync(harness.Owner.Id, harness.ProjectId, id, slug, tip);
        return (id, tip);
    }

    // Upstream rows reference the projects module's rows (project_upstreams_project_fk,
    // project_pull_requests_branch_fk); the fake directory answers lookups, these rows satisfy the keys.
    private static async Task ProjectRowAsync(Guid owner, Guid project, string name, string? main)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO projects(id, owner_user_id, name, default_branch, state, main_commit)
            VALUES (@id, @owner, @name, 'main', CASE WHEN @main IS NULL THEN 'creating' ELSE 'ready' END, @main);
            """, connection);
        command.Parameters.AddWithValue("id", project);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.Add(new NpgsqlParameter("main", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)main ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task BranchRowAsync(Guid owner, Guid project, Guid conversation, string slug, string tip)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO project_branches(conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
            VALUES (@conversation, @project, @owner, gen_random_uuid(), @branch, @tip, 'removed')
            ON CONFLICT (conversation_id) DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("project", project);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("branch", "harness/" + slug);
        command.Parameters.AddWithValue("tip", tip);
        await command.ExecuteNonQueryAsync();
    }

    [PostgreSqlFact]
    public async Task SettingsAreValidatedAgainstGitHubAndTheTokenIsWriteOnly()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        using (var unknown = await harness.Client.GetAsync($"/api/projects/{Guid.NewGuid()}/upstream", token))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var empty = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream", token))
        {
            var view = await Json(empty);
            Assert.False(view.GetProperty("configured").GetBoolean());
            Assert.Equal("harness/demo-project/", view.GetProperty("defaultBranchPrefix").GetString());
            Assert.True(view.GetProperty("credentialStorageAvailable").GetBoolean());
        }

        var rejected = await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = "github_pat_wrong"
        }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("credentials_rejected", rejected.GetProperty("code").GetString());
        harness.Api.CanPush = false;
        Assert.Equal("permission_missing", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        }, HttpStatusCode.UnprocessableEntity)).GetProperty("code").GetString());
        harness.Api.CanPush = true;
        Assert.Equal("invalid_request", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            extra = 1
        }, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        Assert.Equal("invalid_request", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = "yes",
            fetchIntervalSeconds = 900
        }, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        Assert.Equal("invalid_settings", (await Configure(harness, new
        {
            url = "http://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900
        }, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        Assert.Equal("invalid_settings", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            token = Token
        }, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        Assert.Equal("invalid_settings", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            branchPrefix = "main/",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900
        }, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        using (var still = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream", token))
            Assert.False((await Json(still)).GetProperty("configured").GetBoolean());

        var saved = await ConfigureWithToken(harness);
        Assert.Equal(1, saved.GetProperty("revision").GetInt64());
        Assert.Equal("https://github.com/octo/widgets", saved.GetProperty("url").GetString());
        Assert.Equal("main", saved.GetProperty("defaultBranch").GetString());
        Assert.Equal("harness/demo-project/", saved.GetProperty("branchPrefix").GetString());
        Assert.True(saved.GetProperty("credentialConfigured").GetBoolean());
        Assert.True(saved.GetProperty("credentialUsable").GetBoolean());
        Assert.Equal(new DateTime(2027, 1, 31, 12, 0, 0, DateTimeKind.Utc), saved.GetProperty("credentialExpiresAt").GetDateTime().ToUniversalTime());
        var credentialTime = saved.GetProperty("credentialUpdatedAt").GetDateTime();
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT credential_ciphertext FROM project_upstreams WHERE project_id=@p", connection);
            command.Parameters.AddWithValue("p", harness.ProjectId);
            var stored = (byte[])(await command.ExecuteScalarAsync(token))!;
            Assert.Equal(-1, stored.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Token)));
        }

        Assert.Equal("settings_conflict", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900
        }, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        var kept = await Configure(harness, new
        {
            expectedRevision = 1,
            url = "https://github.com/octo/widgets.git",
            autoUpdatePullRequests = false,
            fetchIntervalSeconds = (int?)null
        });
        Assert.Equal(2, kept.GetProperty("revision").GetInt64());
        Assert.True(kept.GetProperty("credentialConfigured").GetBoolean());
        Assert.Equal(credentialTime, kept.GetProperty("credentialUpdatedAt").GetDateTime());
        Assert.False(kept.GetProperty("autoUpdatePullRequests").GetBoolean());
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("fetchIntervalSeconds").ValueKind);

        // Removing the token leaves a fetch-only (public) upstream.
        var removed = await Configure(harness, new
        {
            expectedRevision = 2,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "remove"
        });
        Assert.False(removed.GetProperty("credentialConfigured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("credentialUpdatedAt").ValueKind);

        using (var conflict = await harness.Client.DeleteAsync($"/api/projects/{harness.ProjectId}/upstream?expectedRevision=1", token))
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var delete = await harness.Client.DeleteAsync($"/api/projects/{harness.ProjectId}/upstream?expectedRevision=3", token))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using (var gone = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream", token))
            Assert.False((await Json(gone)).GetProperty("configured").GetBoolean());
        using (var again = await harness.Client.DeleteAsync($"/api/projects/{harness.ProjectId}/upstream", token))
            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [PostgreSqlFact]
    public async Task PullRequestsArePushedUpdatedForceLeasedOnlyOnRewritesAndSettledOnSquashMerge()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, tip) = await StartBranchAsync(harness, "fix-login");
        const string remote = "harness/demo-project/fix-login";

        using (var opened = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation}/pull-request",
                   new { conversationUrl = "https://harness.local/?conversation=abc" }, token))
        {
            var body = await Json(opened);
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
            Assert.True(body.GetProperty("created").GetBoolean());
            Assert.Equal("created", body.GetProperty("push").GetString());
            var pull = body.GetProperty("pullRequest");
            Assert.Equal(1, pull.GetProperty("number").GetInt32());
            Assert.Equal("open", pull.GetProperty("state").GetString());
            Assert.Equal(remote, pull.GetProperty("remoteBranch").GetString());
            Assert.Equal(tip, pull.GetProperty("pushedCommit").GetString());
        }
        Assert.Equal(tip, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        var created = Assert.Single(harness.Api.Pulls);
        Assert.Equal(("main", "Work on fix-login"), (created.Base, created.Title));
        Assert.Contains("[open in Harness](https://harness.local/?conversation=abc)", created.Body, StringComparison.Ordinal);
        Assert.Contains("- Agent: start fix-login", created.Body, StringComparison.Ordinal);

        // Idempotent: the open pull request is reused and nothing new is pushed.
        using (var again = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
        {
            var body = await Json(again);
            Assert.False(body.GetProperty("created").GetBoolean());
            Assert.Equal("up_to_date", body.GetProperty("push").GetString());
        }
        Assert.Equal(1, harness.Api.Creates);

        // A turn commit is queued and pushed by the worker, and the summary region refreshed.
        var second = FixtureGit.Commit(harness.ProjectRepository, tip, "second", "Agent: second");
        harness.Directory.Branches[conversation] = harness.Directory.Branches[conversation] with
        { TipCommit = second, TurnSummaries = ["Agent: start fix-login", "Agent: second turn"] };
        Assert.Equal(UpstreamQueueStatus.Queued,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, second, false, token));
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(second, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        Assert.Contains("- Agent: second turn", harness.Api.Pulls[0].Body, StringComparison.Ordinal);
        var record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal((second, (string?)null, (DateTime?)null), (record.PushedCommit, record.PendingCommit, record.ForcedAt));

        // A rewind rewrote the branch: force-with-lease on what Harness last pushed.
        var rewritten = FixtureGit.Commit(harness.ProjectRepository, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"),
            "rewritten", "Agent: rewritten");
        await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, rewritten, true, token);
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(rewritten, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        Assert.NotNull((await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.ForcedAt);

        // Settings that made this conversation's kept branch name the default branch: never pushed.
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var reconfigure = new NpgsqlCommand(
                "UPDATE project_upstreams SET default_branch=@branch, branch_prefix='other/' WHERE project_id=@project", connection);
            reconfigure.Parameters.AddWithValue("branch", remote);
            reconfigure.Parameters.AddWithValue("project", harness.ProjectId);
            await reconfigure.ExecuteNonQueryAsync(token);
        }
        var onDefault = FixtureGit.Commit(harness.ProjectRepository, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"),
            "on default", "Agent: on default");
        await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, onDefault, true, token);
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(rewritten, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal("invalid_settings", JsonSerializer.SerializeToElement(record.PushError).GetProperty("code").GetString());
        using (var direct = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal("invalid_settings", (await Json(direct)).GetProperty("code").GetString());
        Assert.Equal(rewritten, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var restore = new NpgsqlCommand(
                "UPDATE project_upstreams SET default_branch='main', branch_prefix='harness/demo-project/' WHERE project_id=@project", connection);
            restore.Parameters.AddWithValue("project", harness.ProjectId);
            await restore.ExecuteNonQueryAsync(token);
        }

        // Someone pushed to the branch on GitHub: Harness never overwrites it.
        var foreign = FixtureGit.Commit(harness.Upstream, rewritten, "foreign", "Update branch");
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/" + remote, foreign);
        var next = FixtureGit.Commit(harness.ProjectRepository, rewritten, "next", "Agent: next");
        await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, next, false, token);
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(foreign, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal(next, record.PendingCommit);
        Assert.Equal("remote_branch_changed", JsonSerializer.SerializeToElement(record.PushError).GetProperty("code").GetString());
        using (var direct = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal("remote_branch_changed", (await Json(direct)).GetProperty("code").GetString());

        // Merged on GitHub with a squash commit (not a descendant of the branch).
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/" + remote, rewritten);
        var squash = harness.Api.SquashMerge(1);
        // Opening again before a poll noticed the merge neither pushes nor opens a second pull request.
        using (var late = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Equal("pull_request_merged", (await Json(late)).GetProperty("code").GetString());
        }
        Assert.Equal((1, rewritten), (harness.Api.Creates, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote)));
        await harness.Service.RunDueWorkAsync(16, token);
        record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal(("merged", squash, true), (record.State, record.MergeCommit, record.MergeSettled));
        Assert.Null(record.PendingCommit);
        Assert.Equal(squash, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));
        Assert.Contains((conversation, (string?)squash), harness.Directory.Merged);
        Assert.Contains((harness.ProjectId, squash), harness.Directory.DefaultBranchUpdates);
        Assert.Equal(UpstreamQueueStatus.NoOpenPullRequest,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, next, false, token));

        // Auto-update off: nothing is queued.
        var (other, _) = await StartBranchAsync(harness, "other-work");
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{other}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var revision = (await harness.Service.GetAsync(harness.Owner.Id, harness.ProjectId, token))!.Revision;
        await ConfigureWithToken(harness, revision, autoUpdate: false);
        Assert.Equal(UpstreamQueueStatus.AutoUpdateDisabled,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, other, next, false, token));
    }

    // A queued push whose token is gone fails as a push too: without that its past-due push time
    // would claim the row first on every pass (a busy worker that starves the other rows).
    [PostgreSqlFact]
    public async Task AQueuedPushWithoutATokenIsNotClaimedAgainEveryPass()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, tip) = await StartBranchAsync(harness, "tokenless");
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var next = FixtureGit.Commit(harness.ProjectRepository, tip, "next", "Agent: next");
        Assert.Equal(UpstreamQueueStatus.Queued,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, next, false, token));
        var revision = (await harness.Service.GetAsync(harness.Owner.Id, harness.ProjectId, token))!.Revision;
        await Configure(harness, new
        {
            expectedRevision = revision,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "remove"
        });

        Assert.True(await harness.Service.RunDueWorkAsync(16, token) >= 1);
        var record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal("credential_missing", JsonSerializer.SerializeToElement(record.PushError).GetProperty("code").GetString());
        Assert.Equal(next, record.PendingCommit);
        // Not claimable again (a permanent push failure waits for the next turn commit or /pr). The
        // row's own state is asserted, not the pass's count: the test database is shared.
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var due = new NpgsqlCommand("SELECT next_push_at FROM project_pull_requests WHERE conversation_id = @c;", connection);
            due.Parameters.AddWithValue("c", conversation);
            Assert.IsType<DBNull>(await due.ExecuteScalarAsync(token));
        }
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(next, (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.PendingCommit);
        Assert.Equal(tip, FixtureGit.Ref(harness.Upstream, "refs/heads/harness/demo-project/tokenless"));
    }

    // An interactive push landed a descendant of a queued commit: the worker drops the stale queued
    // commit instead of force-pushing it over the newer one.
    [PostgreSqlFact]
    public async Task AQueuedCommitAlreadyContainedInAnInteractivePushIsNotPushedOverIt()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, tip) = await StartBranchAsync(harness, "ahead");
        const string remote = "harness/demo-project/ahead";
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var queued = FixtureGit.Commit(harness.ProjectRepository, tip, "queued", "Agent: queued");
        Assert.Equal(UpstreamQueueStatus.Queued,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, queued, false, token));
        var newer = FixtureGit.Commit(harness.ProjectRepository, queued, "newer", "Agent: newer");
        harness.Directory.Branches[conversation] = harness.Directory.Branches[conversation] with { TipCommit = newer };
        using (var pushed = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
        {
            Assert.Equal(HttpStatusCode.OK, pushed.StatusCode);
            Assert.Equal("fast_forwarded", (await Json(pushed)).GetProperty("push").GetString());
        }

        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(newer, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
        var record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal((newer, (string?)null, (DateTime?)null, (object?)null),
            (record.PushedCommit, record.PendingCommit, record.ForcedAt, record.PushError));
    }

    // A rewind across a pushed turn commit moves the branch back to an ancestor of what GitHub holds. That queued tip is
    // a rewrite, not a stale commit: dropping it would leave the rewound work in the pull request.
    [PostgreSqlFact]
    public async Task ARewindToAnAncestorOfThePushedCommitReachesGitHub()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, kept) = await StartBranchAsync(harness, "rewound");
        const string remote = "refs/heads/harness/demo-project/rewound";
        var undone = FixtureGit.Commit(harness.ProjectRepository, kept, "undone", "Agent: undone");
        harness.Directory.Branches[conversation] = harness.Directory.Branches[conversation] with { TipCommit = undone };
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.Equal(undone, FixtureGit.Ref(harness.Upstream, remote));

        Assert.Equal(UpstreamQueueStatus.Queued,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, kept, true, token));
        await harness.Service.RunDueWorkAsync(16, token);

        Assert.Equal(kept, FixtureGit.Ref(harness.Upstream, remote));
        var record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal((kept, (string?)null, (object?)null), (record.PushedCommit, record.PendingCommit, record.PushError));
        Assert.NotNull(record.ForcedAt);
    }

    // /pr pushes the branch as it is once it holds the project's network lane, and supersedes what was queued before:
    // neither an earlier read of the tip nor a queued rewrite is pushed over it.
    [PostgreSqlFact]
    public async Task AnInteractivePushSendsTheCurrentTipAndSupersedesAQueuedRewrite()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, tip) = await StartBranchAsync(harness, "current");
        const string remote = "refs/heads/harness/demo-project/current";
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var rewrite = FixtureGit.Commit(harness.ProjectRepository, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"),
            "rewrite", "Agent: rewrite");
        Assert.Equal(UpstreamQueueStatus.Queued,
            await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, rewrite, true, token));
        var newer = FixtureGit.Commit(harness.ProjectRepository, rewrite, "newer", "Agent: newer");
        harness.Directory.Branches[conversation] = harness.Directory.Branches[conversation] with { TipCommit = rewrite };
        harness.Directory.AfterBranchRead = () =>
            harness.Directory.Branches[conversation] = harness.Directory.Branches[conversation] with { TipCommit = newer };

        using (var pushed = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
        {
            Assert.Equal(HttpStatusCode.OK, pushed.StatusCode);
            Assert.Equal(newer, (await Json(pushed)).GetProperty("pullRequest").GetProperty("pushedCommit").GetString());
        }
        await harness.Service.RunDueWorkAsync(16, token);

        Assert.NotEqual(tip, newer);
        Assert.Equal(newer, FixtureGit.Ref(harness.Upstream, remote));
        Assert.Null((await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.PendingCommit);
    }

    // A turn commit queued while the previous one's push was failing for good is the "next turn commit" that push waits
    // for: it stays due.
    [PostgreSqlFact]
    public async Task AFailedPushLeavesACommitQueuedMeanwhileDue()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, tip) = await StartBranchAsync(harness, "overtaken");
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var failing = FixtureGit.Commit(harness.ProjectRepository, tip, "failing", "Agent: failing");
        var next = FixtureGit.Commit(harness.ProjectRepository, failing, "next", "Agent: next");
        foreach (var commit in new[] { failing, next })
            Assert.Equal(UpstreamQueueStatus.Queued,
                await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, commit, false, token));
        var store = harness.Factory.Services.GetRequiredService<UpstreamStore>();

        await store.RecordPushFailureAsync(harness.Owner.Id, conversation, failing, "push_rejected", "rejected", null, token);
        Assert.NotNull((await store.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.NextPushAt);
        await store.RecordPushFailureAsync(harness.Owner.Id, conversation, next, "push_rejected", "rejected", null, token);
        Assert.Null((await store.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.NextPushAt);
    }

    // A configured key path whose file is absent (the optional Kubernetes Secret) is reported as
    // unavailable storage, and a new token is refused before it is sent to GitHub; a key file
    // provided later is used without a restart.
    [PostgreSqlFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AConfiguredButMissingCredentialKeyRefusesTokensBeforeGitHubSeesThem()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "The key file's permission check is Unix-specific.");
        var keyPath = Path.Combine(Path.GetTempPath(), "harness-upstream-key-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [CredentialProtector.KeyPathSetting] = keyPath }).Build();
        await using var harness = await StartAsync(services =>
        {
            services.RemoveAll<UpstreamCredentialProtector>();
            services.AddSingleton(new UpstreamCredentialProtector(configuration));
        });
        var token = TestContext.Current.CancellationToken;
        try
        {
            using (var view = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream", token))
                Assert.False((await Json(view)).GetProperty("credentialStorageAvailable").GetBoolean());
            var refused = await Configure(harness, new
            {
                url = "https://github.com/octo/widgets",
                autoUpdatePullRequests = true,
                fetchIntervalSeconds = 900,
                credentialAction = "replace",
                token = Token
            }, HttpStatusCode.ServiceUnavailable);
            Assert.Equal("credential_storage_unavailable", refused.GetProperty("code").GetString());
            Assert.Empty(harness.Api.Requests);

            await File.WriteAllTextAsync(keyPath, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), token);
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using (var view = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream", token))
                Assert.True((await Json(view)).GetProperty("credentialStorageAvailable").GetBoolean());
            Assert.True((await ConfigureWithToken(harness)).GetProperty("credentialUsable").GetBoolean());
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [PostgreSqlFact]
    public async Task AQueuedPushIsNotSentToAPullRequestMergedOrClosedSinceTheLastPoll()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        foreach (var merge in new[] { true, false })
        {
            var slug = merge ? "merged-work" : "closed-work";
            var remote = "harness/demo-project/" + slug;
            var (conversation, tip) = await StartBranchAsync(harness, slug);
            using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
                Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
            var number = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.Number!.Value;
            if (merge) harness.Api.SquashMerge(number);
            else harness.Api.Close(number);
            // A turn commit queued before the worker noticed: read first, never pushed.
            var late = FixtureGit.Commit(harness.ProjectRepository, tip, "late", "Agent: late");
            Assert.Equal(UpstreamQueueStatus.Queued,
                await harness.Service.UpdateAfterTurnCommitAsync(harness.Owner.Id, harness.ProjectId, conversation, late, false, token));
            await harness.Service.RunDueWorkAsync(16, token);
            Assert.Equal(tip, FixtureGit.Ref(harness.Upstream, "refs/heads/" + remote));
            var record = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
            Assert.Equal(merge ? "merged" : "closed", record.State);
            Assert.Null(record.PushError);
        }
    }

    [PostgreSqlFact]
    public async Task HeadCommitChecksAreReadConditionallyAtPollTimeAndRefusedSourcesAreReportedNotFailed()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        var (conversation, _) = await StartBranchAsync(harness, "checked");
        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(JsonValueKind.Null, (await Json(opened)).GetProperty("pullRequest").GetProperty("checks").ValueKind);
        int Reads(string source) => harness.Api.Requests.Count(line => line.Contains("/commits/", StringComparison.Ordinal)
            && line.Contains(source, StringComparison.Ordinal));
        async Task<JsonElement> ChecksAsync()
        {
            using var read = await harness.Client.GetAsync($"/api/conversations/{conversation}/pull-request", token);
            return (await Json(read)).GetProperty("pullRequest").GetProperty("checks");
        }

        harness.Api.Statuses.Add("success");
        harness.Api.CheckRuns.AddRange([("completed", "failure"), ("queued", null)]);
        await MakePollDue(conversation);
        await harness.Service.RunDueWorkAsync(16, token);
        var checks = await ChecksAsync();
        Assert.Equal(("failure", 3, 1, false), (checks.GetProperty("state").GetString(), checks.GetProperty("total").GetInt32(),
            checks.GetProperty("failed").GetInt32(), checks.GetProperty("partial").GetBoolean()));
        Assert.Equal((1, 1), (Reads("/status"), Reads("/check-runs")));

        // Unchanged checks answer 304 to the stored tags; the summary stays.
        await MakePollDue(conversation);
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal((2, 2), (Reads("/status"), Reads("/check-runs")));
        Assert.Equal("failure", (await ChecksAsync()).GetProperty("state").GetString());

        // A source the token may not read (check runs for a fine-grained token) is reported as partial,
        // is not a poll failure, and is not asked again on every poll.
        harness.Api.ChecksVersion++;
        harness.Api.CheckRunsReadable = false;
        await MakePollDue(conversation);
        await harness.Service.RunDueWorkAsync(16, token);
        checks = await ChecksAsync();
        Assert.Equal(("success", 1, 0, true), (checks.GetProperty("state").GetString(), checks.GetProperty("total").GetInt32(),
            checks.GetProperty("failed").GetInt32(), checks.GetProperty("partial").GetBoolean()));
        Assert.Null((await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!.PollError);
        await MakePollDue(conversation);
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal((4, 3), (Reads("/status"), Reads("/check-runs")));

        // The Coding rail lists each conversation's pull request without reading GitHub.
        var summary = (await harness.Service.ListPullRequestSummariesAsync(harness.Owner.Id, harness.ProjectId, token))[conversation];
        Assert.Equal((1, "open"), (summary.Number, summary.State));
        Assert.EndsWith("/pull/1", summary.Url, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task ClosedPullRequestsKeepTheConversationUsableAndExistingOnesAreAdopted()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        using (var none = await harness.Client.PostAsync($"/api/conversations/{Guid.NewGuid()}/pull-request", null, token))
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        // Refusals happen before anything is pushed, so the branch record needs no objects yet.
        var conversation = Guid.NewGuid();
        harness.Directory.Branches[conversation] = new(harness.ProjectId, conversation, "closing", harness.Seed, "Closing", []);
        await BranchRowAsync(harness.Owner.Id, harness.ProjectId, conversation, "closing", harness.Seed);
        using (var noUpstream = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal("no_upstream", (await Json(noUpstream)).GetProperty("code").GetString());
        // A new upstream is fetched before it is saved (the fixture needs the token), so a fetch-only
        // upstream is the token's removal from a verified one.
        await ConfigureWithToken(harness);
        await Configure(harness, new
        {
            expectedRevision = 1,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = (int?)null,
            credentialAction = "remove"
        });
        using (var noToken = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal("credential_missing", (await Json(noToken)).GetProperty("code").GetString());
        await Configure(harness, new
        {
            expectedRevision = 2,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = (int?)null,
            credentialAction = "replace",
            token = Token
        });
        await StartBranchAsync(harness, "closing", conversation);

        using (var opened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
            Assert.Equal(1, (await Json(opened)).GetProperty("pullRequest").GetProperty("number").GetInt32());
        harness.Api.Close(1);
        await MakePollDue(conversation);
        await harness.Service.RunDueWorkAsync(16, token);
        var closed = (await harness.Service.GetPullRequestAsync(harness.Owner.Id, conversation, token))!;
        Assert.Equal("closed", closed.State);
        Assert.Empty(harness.Directory.Merged);
        // A closed pull request stops polling; opening again is a new pull request for the same branch.
        await harness.Service.RunDueWorkAsync(16, token);
        using (var reopened = await harness.Client.PostAsync($"/api/conversations/{conversation}/pull-request", null, token))
        {
            var body = await Json(reopened);
            Assert.True(body.GetProperty("created").GetBoolean());
            Assert.Equal(2, body.GetProperty("pullRequest").GetProperty("number").GetInt32());
        }

        // A pull request someone opened on GitHub for the conversation's branch is adopted.
        var (adopted, tip) = await StartBranchAsync(harness, "adopted");
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/harness/demo-project/adopted", harness.Seed);
        var external = harness.Api.AddExternal("harness/demo-project/adopted", "Opened on GitHub");
        using (var adoption = await harness.Client.PostAsync($"/api/conversations/{adopted}/pull-request", null, token))
        {
            var body = await Json(adoption);
            Assert.False(body.GetProperty("created").GetBoolean());
            Assert.Equal("fast_forwarded", body.GetProperty("push").GetString());
            Assert.Equal(external, body.GetProperty("pullRequest").GetProperty("number").GetInt32());
        }
        Assert.Equal(tip, FixtureGit.Ref(harness.Upstream, "refs/heads/harness/demo-project/adopted"));
        Assert.Equal(2, harness.Api.Creates);
        using (var read = await harness.Client.GetAsync($"/api/conversations/{adopted}/pull-request", token))
            Assert.Equal(external, (await Json(read)).GetProperty("pullRequest").GetProperty("number").GetInt32());
        using (var absent = await harness.Client.GetAsync($"/api/conversations/{Guid.NewGuid()}/pull-request", token))
            Assert.Equal(JsonValueKind.Null, (await Json(absent)).GetProperty("pullRequest").ValueKind);

        // The repository cannot change under open pull requests.
        var revision = (await harness.Service.GetAsync(harness.Owner.Id, harness.ProjectId, token))!.Revision;
        harness.Api.Name = "renamed";
        FixtureGit.InitBare(harness.Git.Repository("octo", "renamed"));
        Assert.Equal("repository_change_blocked", (await Configure(harness, new
        {
            expectedRevision = revision,
            url = "https://github.com/octo/renamed",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = (int?)null
        }, HttpStatusCode.Conflict)).GetProperty("code").GetString());
    }

    [PostgreSqlFact]
    public async Task SyncOnlyFastForwardsAndReportsADivergedMainAsAnInvariantViolation()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        // Anonymous fetch of a public repository: the fixture git server requires the token, and a
        // new upstream is fetched before it is saved.
        Assert.Equal("credentials_rejected", (await Configure(harness,
            new { url = "https://github.com/octo/widgets", autoUpdatePullRequests = true, fetchIntervalSeconds = 900 },
            HttpStatusCode.UnprocessableEntity)).GetProperty("code").GetString());
        await ConfigureWithToken(harness);
        await Configure(harness, new
        {
            expectedRevision = 1,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "remove"
        });

        async Task<JsonElement> Sync()
        {
            using var response = await harness.Client.PostAsync($"/api/projects/{harness.ProjectId}/upstream/sync", null, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await Json(response);
        }

        using (var anonymous = await harness.Client.PostAsync($"/api/projects/{harness.ProjectId}/upstream/sync", null, token))
            Assert.Equal("credentials_rejected", (await Json(anonymous)).GetProperty("code").GetString());
        await Configure(harness, new
        {
            expectedRevision = 2,
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        });
        Assert.Equal("fast_forwarded", (await Sync()).GetProperty("status").GetString());
        Assert.Equal(harness.Seed, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));
        Assert.Equal("up_to_date", (await Sync()).GetProperty("status").GetString());

        var upstreamNext = FixtureGit.Commit(harness.Upstream, harness.Seed, "next", "next");
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/main", upstreamNext);
        // The scheduled fetch (worker) fast-forwards too.
        await using (var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString))
        {
            await connection.OpenAsync(token);
            await using var due = new NpgsqlCommand("UPDATE project_upstreams SET next_fetch_at=clock_timestamp() WHERE project_id=@p", connection);
            due.Parameters.AddWithValue("p", harness.ProjectId);
            await due.ExecuteNonQueryAsync(token);
        }
        await harness.Service.RunDueWorkAsync(16, token);
        Assert.Equal(upstreamNext, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));

        var local = FixtureGit.Commit(harness.ProjectRepository, upstreamNext, "local", "outside Harness");
        FixtureGit.Run(harness.ProjectRepository, "update-ref", "refs/heads/main", local);
        var later = FixtureGit.Commit(harness.Upstream, upstreamNext, "later", "later");
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/main", later);
        var diverged = await Sync();
        Assert.Equal("diverged", diverged.GetProperty("status").GetString());
        Assert.Contains("Invariant violation", diverged.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(local, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));
        Assert.Equal(later, FixtureGit.Ref(harness.ProjectRepository, "refs/remotes/upstream/main"));
        using var view = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream", token);
        var lastFetch = (await Json(view)).GetProperty("lastFetch");
        Assert.Equal("diverged", lastFetch.GetProperty("status").GetString());
        Assert.Equal(later, lastFetch.GetProperty("upstreamCommit").GetString());
        Assert.Equal([harness.Seed, upstreamNext], harness.Directory.DefaultBranchUpdates.Select(update => update.Commit));
    }

    // A save that changes the default branch (or the repository) holds the project's gate while it checks the new history.
    // A scheduled fetch that waited for it must follow the saved settings, not move local main along the old branch.
    [PostgreSqlFact]
    public async Task AScheduledFetchThatWaitedForASaveFollowsTheSavedBranch()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        var settings = await ConfigureWithToken(harness);
        using (var sync = await harness.Client.PostAsync($"/api/projects/{harness.ProjectId}/upstream/sync", null, token))
            Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/main", FixtureGit.Commit(harness.Upstream, harness.Seed, "main", "main"));
        var release = FixtureGit.Commit(harness.Upstream, harness.Seed, "release", "release");
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/release", release);
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Git.Intercept = async _ => { checking.TrySetResult(); await proceed.Task; return false; };
        var save = Configure(harness, new
        {
            expectedRevision = settings.GetProperty("revision").GetInt64(),
            url = "https://github.com/octo/widgets",
            defaultBranch = "release",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "keep"
        });
        await checking.Task.WaitAsync(TimeSpan.FromSeconds(30), token);

        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync(token);
        await using (var due = new NpgsqlCommand("UPDATE project_upstreams SET next_fetch_at=clock_timestamp() WHERE project_id=@p", connection))
        {
            due.Parameters.AddWithValue("p", harness.ProjectId);
            await due.ExecuteNonQueryAsync(token);
        }
        var work = harness.Service.RunDueWorkAsync(16, token);
        await using (var claimed = new NpgsqlCommand("SELECT lease_id IS NOT NULL FROM project_upstreams WHERE project_id=@p", connection))
        {
            claimed.Parameters.AddWithValue("p", harness.ProjectId);
            await TestWait.UntilAsync(async () => await claimed.ExecuteScalarAsync(token) is true);
        }
        // The claimed fetch has read what it reads before it waits for the gate.
        await Task.Delay(500, token);
        proceed.SetResult();
        await save;
        await work;

        Assert.Equal(release, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));
    }

    [PostgreSqlFact]
    public async Task AnUpstreamIsSavedOnlyWhenItsDefaultBranchContainsLocalMain()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        async Task<bool> ConfiguredAsync() => (await harness.Service.GetAsync(harness.Owner.Id, harness.ProjectId, token))!.Configured;

        // A project created empty in Harness: its own root commit is not in the repository.
        var root = FixtureGit.Commit(harness.ProjectRepository, null, "", "Harness root");
        FixtureGit.Run(harness.ProjectRepository, "update-ref", "refs/heads/main", root);
        var mismatch = await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        }, HttpStatusCode.Conflict);
        Assert.Equal("upstream_history_mismatch", mismatch.GetProperty("code").GetString());
        Assert.Contains("cloning", mismatch.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(await ConfiguredAsync());
        // The check is a dry run: no ref moved or appeared.
        Assert.Equal(root, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));
        Assert.Null(FixtureGit.Ref(harness.ProjectRepository, "refs/remotes/upstream/main"));

        // A default branch that does not exist, and an empty repository, are refused too.
        Assert.Equal("remote_ref_missing", (await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            defaultBranch = "release",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        }, HttpStatusCode.UnprocessableEntity)).GetProperty("code").GetString());
        harness.Api.Name = "empty";
        FixtureGit.InitBare(harness.Git.Repository("octo", "empty"));
        Assert.Equal("repository_empty", (await Configure(harness, new
        {
            url = "https://github.com/octo/empty",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        }, HttpStatusCode.UnprocessableEntity)).GetProperty("code").GetString());
        harness.Api.Name = "widgets";
        Assert.False(await ConfiguredAsync());

        // Local main behind the repository's default branch: saved, and only sync moves main.
        FixtureGit.Run(harness.ProjectRepository, "fetch", "--quiet", harness.Upstream, "+refs/heads/main:refs/heads/main");
        var next = FixtureGit.Commit(harness.Upstream, harness.Seed, "next", "next");
        FixtureGit.Run(harness.Upstream, "update-ref", "refs/heads/main", next);
        Assert.Equal(1, (await ConfigureWithToken(harness)).GetProperty("revision").GetInt64());
        Assert.Equal(harness.Seed, FixtureGit.Ref(harness.ProjectRepository, "refs/heads/main"));
        Assert.Empty(harness.Directory.DefaultBranchUpdates);
    }

    [PostgreSqlFact]
    public async Task CloneStartsAProjectWithItsUpstreamConfigured()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        var project = Guid.NewGuid();
        harness.Directory.Projects[project] = new(project, harness.Owner.Id, "Cloned", "main");
        await ProjectRowAsync(harness.Owner.Id, project, "Cloned", null);
        FixtureGit.InitBare(harness.ProjectRepositoryOf(project));
        var cloned = await harness.Service.CloneProjectAsync(harness.Owner.Id, project, "https://github.com/octo/widgets.git", Token, token);
        Assert.Equal(("main", harness.Seed), (cloned.DefaultBranch, cloned.HeadCommit));
        Assert.Equal(harness.Seed, FixtureGit.Ref(harness.ProjectRepositoryOf(project), "refs/heads/main"));
        var view = (await harness.Service.GetAsync(harness.Owner.Id, project, token))!;
        Assert.True(view.Configured && view.CredentialConfigured && view.AutoUpdatePullRequests);
        Assert.Equal(("harness/cloned/", 900), (view.BranchPrefix, view.FetchIntervalSeconds));
        Assert.Equal("settings_conflict", (await Assert.ThrowsAsync<UpstreamException>(() =>
            harness.Service.CloneProjectAsync(harness.Owner.Id, project, "https://github.com/octo/widgets", Token, token))).Code);

        var empty = Guid.NewGuid();
        harness.Directory.Projects[empty] = new(empty, harness.Owner.Id, "Empty", "main");
        await ProjectRowAsync(harness.Owner.Id, empty, "Empty", null);
        FixtureGit.InitBare(harness.ProjectRepositoryOf(empty));
        harness.Api.Name = "empty";
        FixtureGit.InitBare(harness.Git.Repository("octo", "empty"));
        Assert.Equal("repository_empty", (await Assert.ThrowsAsync<UpstreamException>(() =>
            harness.Service.CloneProjectAsync(harness.Owner.Id, empty, "https://github.com/octo/empty", Token, token))).Code);
        Assert.False((await harness.Service.GetAsync(harness.Owner.Id, empty, token))!.Configured);

        // A default branch that cannot be a project's default branch is refused before anything is fetched.
        var unsupported = Guid.NewGuid();
        harness.Directory.Projects[unsupported] = new(unsupported, harness.Owner.Id, "Unsupported", "main");
        await ProjectRowAsync(harness.Owner.Id, unsupported, "Unsupported", null);
        FixtureGit.InitBare(harness.ProjectRepositoryOf(unsupported));
        harness.Api.Name = "widgets";
        harness.Api.DefaultBranch = "release/2026";
        var refused = await Assert.ThrowsAsync<UpstreamException>(() =>
            harness.Service.CloneProjectAsync(harness.Owner.Id, unsupported, "https://github.com/octo/widgets", Token, token));
        Assert.Equal("invalid_settings", refused.Code);
        Assert.Contains("'release/2026'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was cloned", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(harness.ProjectRepositoryOf(unsupported), "objects"), "*", SearchOption.AllDirectories));
        Assert.False((await harness.Service.GetAsync(harness.Owner.Id, unsupported, token))!.Configured);
    }

    [PostgreSqlFact]
    public async Task ThePrCommandOpensThePullRequestOfACodingConversation()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        var conversation = await PostgresTestSupport.CreateConversation(harness.Client);

        async Task<(HttpStatusCode Status, JsonElement Body)> Pr()
        {
            using var response = await harness.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/commands",
                new { name = "pr" }, token);
            return (response.StatusCode, await Json(response));
        }

        // Not a coding conversation (and no upstream): /pr is not offered.
        Assert.Equal(HttpStatusCode.Conflict, (await Pr()).Status);
        using (var listed = await harness.Client.GetAsync($"/api/commands?conversation_id={conversation.Id}", token))
            Assert.DoesNotContain((await Json(listed)).GetProperty("commands").EnumerateArray(),
                command => command.GetProperty("name").GetString() == "pr");

        await ConfigureWithToken(harness);
        await StartBranchAsync(harness, "from-command", conversation.Id);
        using (var listed = await harness.Client.GetAsync($"/api/commands?conversation_id={conversation.Id}", token))
            Assert.Contains((await Json(listed)).GetProperty("commands").EnumerateArray(),
                command => command.GetProperty("name").GetString() == "pr");
        var (status, body) = await Pr();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("command_pull_request_opened", body.GetProperty("disposition").GetString());
        Assert.Equal("success", body.GetProperty("tone").GetString());
        Assert.StartsWith("Opened pull request #1: https://github.com/octo/widgets/pull/1", body.GetProperty("message").GetString(),
            StringComparison.Ordinal);
        Assert.Equal("command_pull_request_updated", (await Pr()).Body.GetProperty("disposition").GetString());
        harness.Git.Token = "rotated-on-github";
        var failed = (await Pr()).Body;
        Assert.Equal("command_pull_request_failed", failed.GetProperty("disposition").GetString());
        Assert.Equal("error", failed.GetProperty("tone").GetString());
    }

    // Settings verification fetches into the project's repository, so it passes the storage gate
    // like every other network git: an offline share refuses the save before any fetch.
    [PostgreSqlFact]
    public async Task SettingsVerificationIsRefusedWhileTheProjectStorageIsOffline()
    {
        var storage = new SwitchableTreeGate { Offline = true };
        await using var harness = await StartAsync(services =>
        {
            services.RemoveAll<IProjectTreeGate>();
            services.AddSingleton<IProjectTreeGate>(storage);
        });
        var offline = await Configure(harness, new
        {
            url = "https://github.com/octo/widgets",
            autoUpdatePullRequests = true,
            fetchIntervalSeconds = 900,
            credentialAction = "replace",
            token = Token
        }, HttpStatusCode.ServiceUnavailable);
        Assert.Equal("storage_offline", offline.GetProperty("code").GetString());
        Assert.Contains((harness.Owner.Id, harness.ProjectId), storage.Checked);
        using (var view = await harness.Client.GetAsync($"/api/projects/{harness.ProjectId}/upstream",
                   TestContext.Current.CancellationToken))
            Assert.False((await Json(view)).GetProperty("configured").GetBoolean());

        storage.Offline = false;
        Assert.True((await ConfigureWithToken(harness)).GetProperty("configured").GetBoolean());
    }

    private sealed class SwitchableTreeGate : IProjectTreeGate
    {
        internal volatile bool Offline;
        internal System.Collections.Concurrent.ConcurrentBag<(Guid Owner, Guid Project)> Checked { get; } = [];

        public Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
        {
            Checked.Add((ownerUserId, projectId));
            return Offline ? throw new ProjectStorageOfflineException(projectId, "The share is not mounted.") : Task.CompletedTask;
        }
    }

    // A failed scheduled fetch is retried after the failure backoff (five minutes), not after the
    // project's fetch interval (here 15 minutes).
    [PostgreSqlFact]
    public async Task AFailedScheduledFetchIsRetriedAfterTheFailureBackoff()
    {
        await using var harness = await StartAsync();
        var token = TestContext.Current.CancellationToken;
        await ConfigureWithToken(harness);
        harness.Git.Token = "rotated-on-github";
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync(token);
        await using (var due = new NpgsqlCommand("UPDATE project_upstreams SET next_fetch_at=clock_timestamp() WHERE project_id=@p", connection))
        {
            due.Parameters.AddWithValue("p", harness.ProjectId);
            await due.ExecuteNonQueryAsync(token);
        }
        await harness.Service.RunDueWorkAsync(16, token);
        await using var read = new NpgsqlCommand("""
            SELECT last_fetch_status, EXTRACT(EPOCH FROM next_fetch_at - last_fetch_at)::float8, lease_id IS NULL
            FROM project_upstreams WHERE project_id=@p
            """, connection);
        read.Parameters.AddWithValue("p", harness.ProjectId);
        await using var reader = await read.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("failed", reader.GetString(0));
        var delay = reader.GetDouble(1);
        Assert.InRange(delay, UpstreamService.FailureBackoff.TotalSeconds - 30, UpstreamService.FailureBackoff.TotalSeconds + 30);
        Assert.True(reader.GetBoolean(2));
    }
}
