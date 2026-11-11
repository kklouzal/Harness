using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DenyRuleApiPostgreSqlTests
{
    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private async Task<(CurrentUser Owner, DatabaseApplicationFactory Factory, HttpClient Client, string Workspace)> StartAsync(string prefix)
    {
        var cs = InstanceScope.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{prefix}-{Guid.NewGuid():N}", "Rules fixture"));
        var workspace = Path.Combine(Path.GetTempPath(), "harness-tests", $"rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var factory = new DatabaseApplicationFactory(cs, owner, workspace);
        return (owner, factory, factory.CreateClient(), workspace);
    }

    [PostgreSqlFact]
    public async Task DefaultsAreSeededOnceAndStayDeletedOnLaterStartups()
    {
        var cs = InstanceScope.ConnectionString!;
        var (owner, factory, client, _) = await StartAsync("rules-defaults");
        try
        {
            using var list = await client.GetAsync("/api/rules", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var body = await Json(list);
            var rules = body.GetProperty("rules").EnumerateArray().ToArray();
            Assert.Equal(DenyRuleDefaults.Global.Select(rule => rule.Key), rules.Select(rule => rule.GetProperty("defaultKey").GetString()));
            Assert.All(rules, rule => Assert.Equal("global", rule.GetProperty("scope").GetString()));
            Assert.True(body.GetProperty("parser").GetProperty("available").GetBoolean());
            Assert.Contains(ExecTool.Name, body.GetProperty("knownTools").EnumerateArray().Select(tool => tool.GetString()));

            var rmRoot = rules.Single(rule => rule.GetProperty("defaultKey").GetString() == "rm-root");
            using (var delete = await client.DeleteAsync($"/api/rules/{rmRoot.GetProperty("id").GetGuid()}?expectedRevision=1",
                       TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            // A later startup seeds nothing already given, including the deleted default.
            await DatabaseInitializer.MigrateAsync(PostgresTestSupport.Configuration(cs, $"rules-later-{Guid.NewGuid():N}", "Later"));
            using var again = await client.GetAsync("/api/rules", TestContext.Current.CancellationToken);
            Assert.Equal(DenyRuleDefaults.Global.Count - 1, (await Json(again)).GetProperty("rules").GetArrayLength());

            // The projects module seeds coding defaults per project in its own transaction
            // (project rules reference a real project through deny_rules_project_fk).
            var project = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using (var insert = new NpgsqlCommand(
                    "INSERT INTO projects(id, owner_user_id, name, default_branch, state, main_commit) " +
                    "VALUES (@id, @owner, 'Rules project', 'main', 'ready', repeat('a', 40));", connection))
                {
                    insert.Parameters.AddWithValue("id", project);
                    insert.Parameters.AddWithValue("owner", owner.Id);
                    await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                    await DenyRuleStore.SeedProjectDefaultsAsync(connection, transaction, owner.Id, project, TestContext.Current.CancellationToken);
                    await transaction.CommitAsync(TestContext.Current.CancellationToken);
                }
            }
            using var withProject = await client.GetAsync("/api/rules", TestContext.Current.CancellationToken);
            var projectRules = (await Json(withProject)).GetProperty("rules").EnumerateArray()
                .Where(rule => rule.GetProperty("scope").GetString() == "project").ToArray();
            Assert.Equal(DenyRuleDefaults.Project.Select(rule => rule.Key), projectRules.Select(rule => rule.GetProperty("defaultKey").GetString()));
            Assert.All(projectRules, rule => Assert.Equal(project, rule.GetProperty("projectId").GetGuid()));
            Assert.Equal(new[] { 1, 2, 3 }, projectRules.Select(rule => rule.GetProperty("position").GetInt32()));
        }
        finally
        {
            client.Dispose();
            await factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RulesAreValidatedRevisionedAndOwnerScoped()
    {
        var cs = InstanceScope.ConnectionString!;
        var (owner, factory, client, _) = await StartAsync("rules-crud");
        var (other, otherFactory, otherClient, _) = await StartAsync("rules-crud-other");
        try
        {
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Coder", systemPrompt = "Code." },
                TestContext.Current.CancellationToken);
            var agentId = (await Json(agentResponse)).GetProperty("id").GetGuid();

            foreach (var (request, expected) in new (object Request, string Error)[]
                     {
                         (new { scope = "global", kind = "shell", effect = "ask", pattern = "git push *" }, "reserved"),
                         (new { scope = "global", kind = "network", effect = "deny", pattern = "example.com" }, "reserved"),
                         (new { scope = "global", kind = "shell", effect = "deny", pattern = "git [push" }, "unterminated"),
                         (new { scope = "global", kind = "path", effect = "deny", pattern = ".env" }, "access"),
                         (new { scope = "global", kind = "tool", effect = "deny", pattern = "rm" }, "is neither"),
                         (new { scope = "agent", kind = "tool", effect = "deny", pattern = "exec" }, "agentId"),
                         (new { scope = "project", kind = "tool", effect = "deny", pattern = "exec" }, "projectId"),
                         (new { scope = "global", agentId, kind = "tool", effect = "deny", pattern = "exec" }, "neither"),
                         (new { scope = "team", kind = "tool", effect = "deny", pattern = "exec" }, "scope"),
                     })
            {
                using var invalid = await client.PostAsJsonAsync("/api/rules", request, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.Contains(expected, (await Json(invalid)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }

            using var created = await client.PostAsJsonAsync("/api/rules", new
            {
                scope = "agent",
                agentId,
                kind = "path",
                effect = "deny",
                access = "read",
                pattern = "secrets/**",
                note = "Keep keys out."
            }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var rule = await Json(created);
            var id = rule.GetProperty("id").GetGuid();
            Assert.Equal(1, rule.GetProperty("revision").GetInt64());
            Assert.Equal(1, rule.GetProperty("position").GetInt32());
            Assert.Equal("read", rule.GetProperty("access").GetString());

            // Another owner can neither see nor change it, nor target this owner's agent.
            Assert.Equal(DenyRuleDefaults.Global.Count, (await Json(await otherClient.GetAsync("/api/rules", TestContext.Current.CancellationToken)))
                .GetProperty("rules").GetArrayLength());
            using (var foreign = await otherClient.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "global", kind = "tool", effect = "deny", pattern = "exec", expectedRevision = 1 }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            using (var foreignAgent = await otherClient.PostAsJsonAsync("/api/rules", new
            { scope = "agent", agentId, kind = "tool", effect = "deny", pattern = "exec" }, TestContext.Current.CancellationToken))
            {
                // A missing target says which one and what to do; another owner's agent reads exactly as an absent one.
                Assert.Equal(HttpStatusCode.NotFound, foreignAgent.StatusCode);
                Assert.Contains("agent", (await Json(foreignAgent)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var missingProject = await client.PostAsJsonAsync("/api/rules", new
            { scope = "project", projectId = Guid.NewGuid(), kind = "tool", effect = "deny", pattern = "exec" }, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.NotFound, missingProject.StatusCode);
                Assert.Contains("No project of yours has this ID", (await Json(missingProject)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var movedToMissingProject = await client.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "project", projectId = Guid.NewGuid(), kind = "tool", effect = "deny", pattern = "exec", expectedRevision = 1 }, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.NotFound, movedToMissingProject.StatusCode);
                Assert.Contains("No project of yours has this ID", (await Json(movedToMissingProject)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var foreignDelete = await otherClient.DeleteAsync($"/api/rules/{id}", TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NotFound, foreignDelete.StatusCode);

            using (var missingRevision = await client.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "agent", agentId, kind = "path", effect = "deny", access = "read_write", pattern = "secrets/**" }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.BadRequest, missingRevision.StatusCode);
            using var updated = await client.PutAsJsonAsync($"/api/rules/{id}", new
            {
                scope = "agent",
                agentId,
                kind = "path",
                effect = "deny",
                access = "read_write",
                pattern = "secrets/**",
                enabled = false,
                expectedRevision = 1
            }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var after = await Json(updated);
            Assert.Equal(2, after.GetProperty("revision").GetInt64());
            Assert.False(after.GetProperty("enabled").GetBoolean());
            Assert.Equal("", after.GetProperty("note").GetString());
            using (var stale = await client.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "agent", agentId, kind = "tool", effect = "deny", pattern = "exec", expectedRevision = 1 }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using (var staleDelete = await client.DeleteAsync($"/api/rules/{id}?expectedRevision=1", TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);
            using (var quoted = await client.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "agent", agentId, kind = "tool", effect = "deny", pattern = "exec", expectedRevision = "2" }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.BadRequest, quoted.StatusCode);

            // Moving a rule to another scope appends it there.
            using var moved = await client.PutAsJsonAsync($"/api/rules/{id}", new
            {
                scope = "global",
                kind = "tool",
                effect = "deny",
                pattern = "exec_interactive",
                expectedRevision = 2
            }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
            Assert.Equal(DenyRuleDefaults.Global.Count + 1, (await Json(moved)).GetProperty("position").GetInt32());
            // A global rule belongs to the instance, so the other Administrator now sees and governs it too.
            Assert.Equal(DenyRuleDefaults.Global.Count + 1, (await Json(await otherClient.GetAsync("/api/rules", TestContext.Current.CancellationToken)))
                .GetProperty("rules").GetArrayLength());
            // And back to this owner's agent, keeping its identity and history; the other Administrator no longer sees it.
            using (var back = await client.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "agent", agentId, kind = "tool", effect = "deny", pattern = "exec_interactive", expectedRevision = 3 }, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.OK, back.StatusCode);
                var returned = await Json(back);
                Assert.Equal(id, returned.GetProperty("id").GetGuid());
                Assert.Equal(4, returned.GetProperty("revision").GetInt64());
                Assert.Equal(rule.GetProperty("createdAt").GetDateTime(), returned.GetProperty("createdAt").GetDateTime());
            }
            Assert.Equal(DenyRuleDefaults.Global.Count, (await Json(await otherClient.GetAsync("/api/rules", TestContext.Current.CancellationToken)))
                .GetProperty("rules").GetArrayLength());
            // A global rule is deleted in the instance context.
            using (var global = await client.PutAsJsonAsync($"/api/rules/{id}", new
            { scope = "global", kind = "tool", effect = "deny", pattern = "exec_interactive", expectedRevision = 4 }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.OK, global.StatusCode);

            using (var deleted = await client.DeleteAsync($"/api/rules/{id}", TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            using (var gone = await client.DeleteAsync($"/api/rules/{id}", TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
                Assert.Contains("no longer exists", (await Json(gone)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }

            // Deleting the agent removes its rules with it.
            using var agentRule = await client.PostAsJsonAsync("/api/rules", new
            { scope = "agent", agentId, kind = "tool", effect = "deny", pattern = "web_search" }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, agentRule.StatusCode);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var deleteAgent = new NpgsqlCommand("DELETE FROM agents WHERE id=@agent", connection);
                deleteAgent.Parameters.AddWithValue("agent", agentId);
                await deleteAgent.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            Assert.DoesNotContain((await Json(await client.GetAsync("/api/rules", TestContext.Current.CancellationToken)))
                .GetProperty("rules").EnumerateArray(), item => item.GetProperty("scope").GetString() == "agent");
        }
        finally
        {
            client.Dispose();
            otherClient.Dispose();
            await factory.DisposeAsync();
            await otherFactory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(cs, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task EvaluationExplainsDecisionsWithoutRunningAnything()
    {
        var cs = InstanceScope.ConnectionString!;
        var (owner, factory, client, workspace) = await StartAsync("rules-evaluate");
        try
        {
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Coder", systemPrompt = "Code." },
                TestContext.Current.CancellationToken);
            var agentId = (await Json(agentResponse)).GetProperty("id").GetGuid();
            var agentRoot = Path.Combine(workspace, "users", owner.Id.ToString("D"), agentId.ToString("D"));
            Directory.CreateDirectory(agentRoot);
            await File.WriteAllTextAsync(Path.Combine(agentRoot, "release.sh"), "#!/bin/sh\nmake\ngit push -f\n", TestContext.Current.CancellationToken);
            using (var allow = await client.PostAsJsonAsync("/api/rules", new
            { scope = "agent", agentId, kind = "path", effect = "deny", access = "read", pattern = ".env*" }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.Created, allow.StatusCode);

            using var script = await client.PostAsJsonAsync("/api/rules/evaluate", new { agentId, command = "./release.sh && touch done" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, script.StatusCode);
            var result = await Json(script);
            Assert.False(result.GetProperty("allowed").GetBoolean());
            Assert.True(result.GetProperty("analysed").GetBoolean());
            var commands = result.GetProperty("commands").EnumerateArray()
                .Select(command => string.Join(' ', command.GetProperty("argv").EnumerateArray().Select(word => word.GetString()))).ToArray();
            Assert.Equal(new[] { "./release.sh", "make", "git push -f", "touch done" }, commands);
            var denial = Assert.Single(result.GetProperty("denials").EnumerateArray());
            Assert.Equal("force-push", denial.GetProperty("rule").GetProperty("defaultKey").GetString());
            Assert.Equal("write", result.GetProperty("paths")[0].GetProperty("access").GetString());
            Assert.False(File.Exists(Path.Combine(agentRoot, "done")));

            using var path = await client.PostAsJsonAsync("/api/rules/evaluate", new { agentId, path = "app/.env.local", access = "read" },
                TestContext.Current.CancellationToken);
            var pathResult = await Json(path);
            Assert.False(pathResult.GetProperty("allowed").GetBoolean());
            Assert.Equal("agent", pathResult.GetProperty("denials")[0].GetProperty("scope").GetString());
            // Without an agent, only global and project rules apply.
            using var globalOnly = await client.PostAsJsonAsync("/api/rules/evaluate", new { path = "app/.env.local", access = "read" },
                TestContext.Current.CancellationToken);
            Assert.True((await Json(globalOnly)).GetProperty("allowed").GetBoolean());

            using var allowed = await client.PostAsJsonAsync("/api/rules/evaluate", new { agentId, command = "git status" },
                TestContext.Current.CancellationToken);
            Assert.True((await Json(allowed)).GetProperty("allowed").GetBoolean());

            using var both = await client.PostAsJsonAsync("/api/rules/evaluate", new { command = "ls", tool = "exec" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
            using var foreignAgent = await client.PostAsJsonAsync("/api/rules/evaluate", new { agentId = Guid.NewGuid(), command = "ls" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, foreignAgent.StatusCode);
        }
        finally
        {
            client.Dispose();
            await factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }
}
