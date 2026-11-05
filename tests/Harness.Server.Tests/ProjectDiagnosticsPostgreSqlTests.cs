using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The Problems API (ledger §B5) through the application: unsupported and empty states, a re-run
/// that only queues work and is answered by the scheduler, the grouped page with freshness and
/// pagination, and request validation.
/// </summary>
public sealed class ProjectDiagnosticsPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Checks : IProjectCheckRunner
    {
        internal int Calls;

        public Task<ProjectCheckReply> RunAsync(ExecRootDescriptor root, IReadOnlyList<string>? packIds, IReadOnlyList<string>? changedPaths,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProjectCheckReply([new("rust", "clippy", "ok", 12, 2, false, new(1, 1, 0, 0),
                [new("src/lib.rs", 4, 2, "warning", "needless borrow", "clippy", "needless_borrow"),
                 new("src/main.rs", 1, 1, "error", "expected `;`", "rustc", null)])]));
        }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    [PostgreSqlFact]
    public async Task TheProblemsApiListsTheCacheAndReRunsOnlyQueueAnalyses()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"problems-{Guid.NewGuid():N}", "Problems fixture"));
        var root = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-problems-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = new Checks();
        var factory = new DatabaseApplicationFactory(cs, owner, root, services =>
        {
            services.RemoveAll<IOwnerRuntimes>();
            services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(root))));
            services.RemoveAll<LanguageToolService>();
            services.AddSingleton(sp => new LanguageToolService(new TestPackSource(ProjectDiagnosticsTests.Pack("rust", "1")),
                sp.GetRequiredService<IOwnerRuntimes>(), sp.GetRequiredService<CodingStore>().GetLanguageSettingsAsync));
            services.RemoveAll<IProjectCheckRunner>();
            services.AddSingleton<IProjectCheckRunner>(checks);
        });
        var client = factory.CreateClient();
        var scheduler = factory.Services.GetRequiredService<ProjectDiagnosticsScheduler>();
        try
        {
            using var agent = await client.PostAsJsonAsync("/api/agents", new { name = "Coder", systemPrompt = "Write careful code." }, Token);
            var agentId = (await Json(agent)).GetProperty("id").GetGuid();
            using var created = await client.PostAsJsonAsync("/api/projects", new { name = "Problems " + Guid.NewGuid().ToString("N")[..6], defaultAgentId = agentId }, Token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var project = (await Json(created)).GetProperty("project").GetProperty("id").GetGuid();
            using var conversationResponse = await client.PostAsJsonAsync($"/api/projects/{project}/conversations", new { title = "Fix the build" }, Token);
            Assert.Equal(HttpStatusCode.Created, conversationResponse.StatusCode);
            var conversation = (await Json(conversationResponse)).GetProperty("conversation").GetProperty("conversationId").GetGuid();
            var url = $"/api/conversations/{conversation}/project-diagnostics";

            // Not analysed yet: an empty, applicable state; nothing ran on its own.
            var empty = await Json(await client.GetAsync(url, Token));
            Assert.True(empty.GetProperty("applies").GetBoolean());
            Assert.Equal("idle", empty.GetProperty("activity").GetString());
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("analysis").ValueKind);
            Assert.Equal(0, empty.GetProperty("files").GetArrayLength());
            Assert.Equal(0, checks.Calls);

            // Re-run answers at once (queued); the scheduler then analyses in the background.
            using (var queued = await client.PostAsync(url + "/analyze", null, Token))
            {
                Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
                Assert.Equal("queued", (await Json(queued)).GetProperty("activity").GetString());
            }
            await scheduler.StartAsync(Token);
            JsonElement page = default;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                page = await Json(await client.GetAsync(url + "?limit=1", Token));
                if (page.GetProperty("analysis").ValueKind != JsonValueKind.Null && page.GetProperty("activity").GetString() == "idle") break;
                await Task.Delay(100, Token);
            }
            var analysis = page.GetProperty("analysis");
            Assert.Equal("stale", analysis.GetProperty("state").GetString()); // the language-server listing was unavailable
            Assert.False(analysis.GetProperty("filesChangedSince").GetBoolean());
            Assert.False(analysis.GetProperty("uncommittedChanges").GetBoolean());
            Assert.Matches("^[0-9a-f]{40}$", analysis.GetProperty("commit").GetString()!);
            Assert.Equal(1, analysis.GetProperty("totals").GetProperty("error").GetInt32());
            Assert.Equal(2, analysis.GetProperty("files").GetInt32());
            var clippy = page.GetProperty("checks").EnumerateArray().Single(check => check.GetProperty("check").GetString() == "clippy");
            Assert.Equal(("ok", true, "root"), (clippy.GetProperty("status").GetString(), clippy.GetProperty("current").GetBoolean(),
                clippy.GetProperty("coverage").GetString()));
            var server = page.GetProperty("checks").EnumerateArray().Single(check => check.GetProperty("check").GetString() == "language-server");
            Assert.Equal("unavailable", server.GetProperty("status").GetString());
            var file = Assert.Single(page.GetProperty("files").EnumerateArray());
            Assert.Equal("src/lib.rs", file.GetProperty("path").GetString());
            var problem = Assert.Single(file.GetProperty("problems").EnumerateArray());
            Assert.Equal(("warning", 4, 2, "needless_borrow", "clippy"), (problem.GetProperty("severity").GetString(), problem.GetProperty("line").GetInt32(),
                problem.GetProperty("column").GetInt32(), problem.GetProperty("code").GetString(), problem.GetProperty("check").GetString()));
            var next = page.GetProperty("nextCursor").GetString()!;
            var rest = await Json(await client.GetAsync($"{url}?limit=5&cursor={Uri.EscapeDataString(next)}", Token));
            Assert.Equal("src/main.rs", Assert.Single(rest.GetProperty("files").EnumerateArray()).GetProperty("path").GetString());
            Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextCursor").ValueKind);
            var errors = await Json(await client.GetAsync(url + "?severity=error", Token));
            Assert.Equal(["src/main.rs"], errors.GetProperty("files").EnumerateArray().Select(entry => entry.GetProperty("path").GetString()));
            Assert.Equal(1, checks.Calls);

            foreach (var bad in new[] { "?limit=0", "?limit=501", "?severity=fatal", "?path=../x", "?cursor=bogus" })
                using (var refused = await client.GetAsync(url + bad, Token))
                    Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using (var missing = await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/project-diagnostics", Token))
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using (var missing = await client.PostAsync($"/api/conversations/{Guid.NewGuid()}/project-diagnostics/analyze", null, Token))
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            // The project selects no pack: unsupported, and a re-run is refused.
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var none = new NpgsqlCommand("UPDATE projects SET language_packs = '{}' WHERE id = @p", connection);
                none.Parameters.AddWithValue("p", project);
                await none.ExecuteNonQueryAsync(Token);
            }
            var unsupported = await Json(await client.GetAsync(url, Token));
            Assert.False(unsupported.GetProperty("applies").GetBoolean());
            Assert.Equal(JsonValueKind.Null, unsupported.GetProperty("analysis").ValueKind);
            using (var refused = await client.PostAsync(url + "/analyze", null, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Equal("no_language_pack", (await Json(refused)).GetProperty("code").GetString());
            }
            // A removed (merged or abandoned) worktree is refused as such, not as "not ready yet".
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var removed = new NpgsqlCommand(
                    "UPDATE project_branches SET worktree_state = 'removed' WHERE conversation_id = @c", connection);
                removed.Parameters.AddWithValue("c", conversation);
                Assert.Equal(1, await removed.ExecuteNonQueryAsync(Token));
            }
            using (var archived = await client.PostAsync(url + "/analyze", null, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, archived.StatusCode);
                Assert.Equal(CodingWorktreeUnavailableException.RemovedCode, (await Json(archived)).GetProperty("code").GetString());
            }
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
            client.Dispose();
            await factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            if (Directory.Exists(root))
            {
                foreach (var entry in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(entry, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
