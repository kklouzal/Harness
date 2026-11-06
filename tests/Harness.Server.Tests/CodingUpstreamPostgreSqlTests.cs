using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The projects module as the upstream directory, end to end against loopback GitHub fixtures:
// clone-from-GitHub creation, turn commits handed to the pull-request push queue (with rewrite
// detection after a rewind), and a merged pull request archiving the branch.
public sealed class CodingUpstreamPostgreSqlTests
{
    private const string GitHubToken = "github_pat_coding_fixture_0123456789abcdef";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    private static async Task<string?> PendingCommitAsync(Guid conversation)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT pending_commit FROM project_pull_requests WHERE conversation_id = @c", connection);
        command.Parameters.AddWithValue("c", conversation);
        return await command.ExecuteScalarAsync(Token) as string;
    }

    [PostgreSqlFact]
    public async Task ClonedProjectsQueuePullRequestUpdatesAfterTurnsAndArchiveMergedBranches()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"coding-upstream-{Guid.NewGuid():N}", "Upstream coding"));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-coding-upstream-" + Guid.NewGuid().ToString("N"));
        await using var git = await GitHttpFixture.StartAsync(Path.Combine(root, "github"), GitHubToken);
        await using var api = await FakeGitHubApi.StartAsync(git);
        var upstream = git.Repository("octo", "widgets");
        FixtureGit.InitBare(upstream);
        var seed = FixtureGit.Commit(upstream, null, "seed", "seed");
        FixtureGit.Run(upstream, "update-ref", "refs/heads/main", seed);
        var runtimes = new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(root)));
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(runtimes);
            services.RemoveAll<UpstreamEndpoints>();
            services.AddSingleton(UpstreamEndpoints.Loopback(git.BaseAddress, api.BaseAddress));
            services.RemoveAll<UpstreamCredentialProtector>();
            services.AddSingleton(new UpstreamCredentialProtector(RandomNumberGenerator.GetBytes(32)));
        });
        using var client = factory.CreateClient();
        try
        {
            Assert.IsType<CodingUpstreamDirectory>(factory.Services.GetRequiredService<IUpstreamProjectDirectory>());
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Ada", systemPrompt = "Code." }, Token);
            var agent = (await Json(agentResponse)).GetProperty("id").GetGuid();
            using (var both = await client.PostAsJsonAsync("/api/projects",
                       new { name = "Both", clone = new { url = "https://github.com/octo/widgets" }, import = new { agentId = agent } }, Token))
                Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
            using var created = await client.PostAsJsonAsync("/api/projects", new
            {
                name = "Widgets",
                defaultAgentId = agent,
                clone = new { url = "https://github.com/octo/widgets.git", token = GitHubToken }
            }, Token);
            var createdBody = await Json(created);
            Assert.True(created.StatusCode == HttpStatusCode.Created, createdBody.ToString());
            var project = createdBody.GetProperty("project");
            var projectId = project.GetProperty("id").GetGuid();
            Assert.Equal(("main", seed), (project.GetProperty("defaultBranch").GetString(), project.GetProperty("mainCommit").GetString()));
            var service = factory.Services.GetRequiredService<CodingService>();
            var projectRoot = ExecRootDescriptor.Project(owner.Id, agent, projectId);
            var head = await service.Engine.RunAsync(projectRoot, ["symbolic-ref", "HEAD"], token: Token);
            Assert.Equal("refs/heads/main", System.Text.Encoding.UTF8.GetString(head.Stdout).Trim());

            using var conversationResponse = await client.PostAsJsonAsync($"/api/projects/{projectId}/conversations", new { title = "Fix login" }, Token);
            var conversation = (await Json(conversationResponse)).GetProperty("conversation").GetProperty("conversationId").GetGuid();
            var branch = (await service.Store.GetBranchAsync(owner.Id, conversation, Token))!;
            var worktree = service.Worktree(branch);
            var hooks = factory.Services.GetRequiredService<CodingRunHooks>();
            RunWorker.RunClaim Claim(Guid run) => new(run, owner.Id, conversation, Guid.NewGuid(), "p", ProviderTypes.LlamaCpp, null, "m",
                null, TimeSpan.FromSeconds(30), AgentId: agent);

            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "login.c"), "int login(void);\n", Token);
            await hooks.CommitTurnAsync(Claim(Guid.NewGuid()), Token);
            var directory = factory.Services.GetRequiredService<IUpstreamProjectDirectory>();
            var record = (await directory.FindConversationBranchAsync(owner.Id, conversation, Token))!;
            Assert.Equal(branch.BranchName["harness/".Length..], record.BranchSlug);
            Assert.Equal(["Turn changes"], record.TurnSummaries);
            Assert.Null(await directory.FindConversationBranchAsync(Guid.NewGuid(), conversation, Token));

            using (var opened = await client.PostAsync($"/api/conversations/{conversation}/pull-request", null, Token))
            {
                var body = await Json(opened);
                Assert.True(opened.StatusCode == HttpStatusCode.OK, body.ToString());
                Assert.Equal(record.TipCommit, body.GetProperty("pullRequest").GetProperty("pushedCommit").GetString());
            }

            // Listing commands (each time the composer's menu opens) offers /pr from database rows alone: it
            // neither reads the repository nor starts the owner's Pod.
            var attempts = runtimes.AcquireAttempts;
            using (var listed = await client.GetAsync($"/api/commands?conversation_id={conversation}", Token))
            {
                var body = await Json(listed);
                Assert.True(listed.StatusCode == HttpStatusCode.OK, body.ToString());
                Assert.Contains(body.GetProperty("commands").EnumerateArray(), command => command.GetProperty("name").GetString() == "pr");
            }
            Assert.Equal(attempts, runtimes.AcquireAttempts);

            // The next turn's commit is queued for the open pull request, as a fast-forward.
            await File.WriteAllTextAsync(Path.Combine(worktree.ServerPath, "login.c"), "int login(int user);\n", Token);
            await hooks.CommitTurnAsync(Claim(Guid.NewGuid()), Token);
            var second = await service.Engine.HeadAsync(worktree.Root, Token);
            Assert.Equal(second, await PendingCommitAsync(conversation));

            // A rewind moved the branch back: handed over as a rewrite at the next settlement.
            var turns = (await service.Store.ListCheckpointsAsync(owner.Id, conversation, 10, null, Token))
                .Where(checkpoint => checkpoint.Kind == CodingCheckpointKind.Turn).ToArray();
            await service.RewindAsync(owner.Id, conversation, turns[^1].Id, "files", Token);
            await hooks.CommitTurnAsync(Claim(Guid.NewGuid()), Token);
            Assert.Equal(turns[^1].CommitSha, await PendingCommitAsync(conversation));
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var command = new NpgsqlCommand(
                    "SELECT pending_rewritten FROM project_pull_requests WHERE conversation_id = @c", connection);
                command.Parameters.AddWithValue("c", conversation);
                Assert.Equal(true, await command.ExecuteScalarAsync(Token));
            }

            // A merged pull request marks the branch merged (idempotently); reconciliation archives it.
            await directory.MarkBranchMergedAsync(owner.Id, projectId, conversation, seed, Token);
            await directory.MarkBranchMergedAsync(owner.Id, projectId, conversation, seed, Token);
            Assert.Equal("merged", (await service.Store.GetBranchAsync(owner.Id, conversation, Token))!.Status);
            var maintenance = factory.Services.GetRequiredService<CodingMaintenance>();
            Assert.Equal(1, await maintenance.ReconcileAsync(owner.Id, projectId, projectRoot, DateTime.UtcNow, Token));
            Assert.False(Directory.Exists(worktree.ServerPath));
            Assert.NotNull(await service.Engine.ResolveAsync(projectRoot, GitEngine.ArchiveRef(conversation), Token));
            Assert.Null(await directory.FindConversationBranchAsync(owner.Id, conversation, Token));

            var later = FixtureGit.Commit(upstream, seed, "later", "later");
            await directory.DefaultBranchUpdatedAsync(owner.Id, projectId, later, Token);
            Assert.Equal(later, (await service.Store.GetProjectAsync(owner.Id, projectId, Token))!.MainCommit);
            Assert.Equal("Widgets", (await directory.FindProjectAsync(owner.Id, projectId, Token))!.Name);
        }
        finally
        {
            await factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
