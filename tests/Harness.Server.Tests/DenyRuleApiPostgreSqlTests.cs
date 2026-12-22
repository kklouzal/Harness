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

    private static async Task<Guid> InsertProjectAsync(string cs, Guid owner, string name)
    {
        var project = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO projects(id, owner_user_id, name, default_branch, state, main_commit) " +
            "VALUES (@id, @owner, @name, 'main', 'ready', repeat('a', 40));", connection);
        insert.Parameters.AddWithValue("id", project);
        insert.Parameters.AddWithValue("owner", owner);
        insert.Parameters.AddWithValue("name", name);
        await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return project;
    }

    // Account → Rules: a User-role account reads the Global rules that bind it, manages rules for its own agents and
    // projects, and tests against them; Global rules stay an Administrator's, refused with 403 and the reason.
    [PostgreSqlFact]
    public async Task AUserReadsGlobalRulesAndManagesOnlyItsOwnAgentAndProjectRules()
    {
        var cs = InstanceScope.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var (admin, adminFactory, adminClient, adminWorkspace) = await StartAsync("rules-role-admin");
        var account = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"rules-role-user-{Guid.NewGuid():N}", "Rules user"));
        var user = new CurrentUser(account.Id, "rules-user", AccountRoles.User);
        var userWorkspace = Path.Combine(Path.GetTempPath(), "harness-tests", $"rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(userWorkspace);
        var userFactory = new DatabaseApplicationFactory(cs, user, userWorkspace);
        var userClient = userFactory.CreateClient();
        static async Task AssertAdministratorRequired(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var body = await Json(response);
            Assert.Equal("administrator_required", body.GetProperty("code").GetString());
            Assert.Contains("only an Administrator", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        try
        {
            using var userAgentResponse = await userClient.PostAsJsonAsync("/api/agents", new { name = "Mine", systemPrompt = "Help." }, token);
            var userAgent = (await Json(userAgentResponse)).GetProperty("id").GetGuid();
            using var adminAgentResponse = await adminClient.PostAsJsonAsync("/api/agents", new { name = "Theirs", systemPrompt = "Help." }, token);
            var adminAgent = (await Json(adminAgentResponse)).GetProperty("id").GetGuid();
            var userProject = await InsertProjectAsync(cs, user.Id, "User project");
            var adminProject = await InsertProjectAsync(cs, admin.Id, "Administrator project");
            using var adminRuleResponse = await adminClient.PostAsJsonAsync("/api/rules",
                new { scope = "agent", agentId = adminAgent, kind = "tool", effect = "deny", pattern = "web_search" }, token);
            var adminRule = (await Json(adminRuleResponse)).GetProperty("id").GetGuid();

            // The list: the Global rules (read-only for this caller) and nothing of another account.
            using (var list = await userClient.GetAsync("/api/rules", token))
            {
                Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                var body = await Json(list);
                Assert.False(body.GetProperty("canEditGlobal").GetBoolean());
                var rules = body.GetProperty("rules").EnumerateArray().ToArray();
                Assert.Equal(DenyRuleDefaults.Global.Select(rule => rule.Key), rules.Select(rule => rule.GetProperty("defaultKey").GetString()));
                Assert.All(rules, rule => Assert.Equal("global", rule.GetProperty("scope").GetString()));
            }
            using (var list = await adminClient.GetAsync("/api/rules", token))
                Assert.True((await Json(list)).GetProperty("canEditGlobal").GetBoolean());
            var forcePush = (await Json(await userClient.GetAsync("/api/rules", token))).GetProperty("rules").EnumerateArray()
                .Single(rule => rule.GetProperty("defaultKey").GetString() == "force-push").GetProperty("id").GetGuid();

            // Its own agent and project: create, update, move between them, delete.
            using var created = await userClient.PostAsJsonAsync("/api/rules",
                new { scope = "agent", agentId = userAgent, kind = "shell", effect = "deny", pattern = "npm publish *", note = "Ask first." }, token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var own = (await Json(created)).GetProperty("id").GetGuid();
            using (var updated = await userClient.PutAsJsonAsync($"/api/rules/{own}",
                new { scope = "project", projectId = userProject, kind = "shell", effect = "deny", pattern = "npm publish *", enabled = false, expectedRevision = 1 }, token))
            {
                Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
                var body = await Json(updated);
                Assert.Equal("project", body.GetProperty("scope").GetString());
                Assert.Equal(2, body.GetProperty("revision").GetInt64());
            }
            using (var projectRule = await userClient.PostAsJsonAsync("/api/rules",
                new { scope = "project", projectId = userProject, kind = "path", effect = "deny", access = "write", pattern = "deploy/**" }, token))
                Assert.Equal(HttpStatusCode.Created, projectRule.StatusCode);

            // Global rules: no create, no change, no move into or out of the scope, no delete; each says why.
            using (var global = await userClient.PostAsJsonAsync("/api/rules", new { scope = "global", kind = "tool", effect = "deny", pattern = "exec" }, token))
                await AssertAdministratorRequired(global);
            using (var edit = await userClient.PutAsJsonAsync($"/api/rules/{forcePush}",
                new { scope = "global", kind = "shell", effect = "deny", pattern = "git push *", enabled = false, expectedRevision = 1 }, token))
                await AssertAdministratorRequired(edit);
            using (var take = await userClient.PutAsJsonAsync($"/api/rules/{forcePush}",
                new { scope = "agent", agentId = userAgent, kind = "shell", effect = "allow", pattern = "git push *", expectedRevision = 1 }, token))
                await AssertAdministratorRequired(take);
            using (var promote = await userClient.PutAsJsonAsync($"/api/rules/{own}",
                new { scope = "global", kind = "shell", effect = "deny", pattern = "npm publish *", expectedRevision = 2 }, token))
                await AssertAdministratorRequired(promote);
            using (var delete = await userClient.DeleteAsync($"/api/rules/{forcePush}?expectedRevision=1", token))
                await AssertAdministratorRequired(delete);
            using (var afterRefusals = await adminClient.GetAsync("/api/rules", token))
            {
                var global = (await Json(afterRefusals)).GetProperty("rules").EnumerateArray()
                    .Where(rule => rule.GetProperty("scope").GetString() == "global").ToArray();
                Assert.Equal(DenyRuleDefaults.Global.Count, global.Length);
                Assert.All(global, rule => Assert.Equal(1, rule.GetProperty("revision").GetInt64()));
                Assert.All(global, rule => Assert.True(rule.GetProperty("enabled").GetBoolean()));
            }

            // Another account's agent, project and rule read as absent, with a body that says so.
            using (var foreignAgent = await userClient.PostAsJsonAsync("/api/rules",
                new { scope = "agent", agentId = adminAgent, kind = "tool", effect = "deny", pattern = "exec" }, token))
            {
                Assert.Equal(HttpStatusCode.NotFound, foreignAgent.StatusCode);
                Assert.Contains("agent", (await Json(foreignAgent)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var foreignProject = await userClient.PostAsJsonAsync("/api/rules",
                new { scope = "project", projectId = adminProject, kind = "tool", effect = "deny", pattern = "exec" }, token))
            {
                Assert.Equal(HttpStatusCode.NotFound, foreignProject.StatusCode);
                Assert.Contains("No project of yours", (await Json(foreignProject)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var foreignRule = await userClient.PutAsJsonAsync($"/api/rules/{adminRule}",
                new { scope = "agent", agentId = userAgent, kind = "tool", effect = "deny", pattern = "exec", expectedRevision = 1 }, token))
            {
                Assert.Equal(HttpStatusCode.NotFound, foreignRule.StatusCode);
                Assert.Contains("no longer exists", (await Json(foreignRule)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var foreignDelete = await userClient.DeleteAsync($"/api/rules/{adminRule}", token))
                Assert.Equal(HttpStatusCode.NotFound, foreignDelete.StatusCode);

            // Evaluation: the Global rules and the caller's own apply; another account's agent is absent.
            using (var forced = await userClient.PostAsJsonAsync("/api/rules/evaluate", new { agentId = userAgent, command = "git push --force origin main" }, token))
            {
                Assert.Equal(HttpStatusCode.OK, forced.StatusCode);
                var body = await Json(forced);
                Assert.False(body.GetProperty("allowed").GetBoolean());
                Assert.Equal("global", body.GetProperty("denials")[0].GetProperty("scope").GetString());
            }
            using (var ownPath = await userClient.PostAsJsonAsync("/api/rules/evaluate",
                new { agentId = userAgent, projectId = userProject, path = "deploy/site.yaml", access = "write" }, token))
            {
                var body = await Json(ownPath);
                Assert.False(body.GetProperty("allowed").GetBoolean());
                Assert.Equal("project", body.GetProperty("denials")[0].GetProperty("scope").GetString());
            }
            // The Administrator's agent rule denies web_search for that agent only: it never reaches this account.
            using (var tool = await userClient.PostAsJsonAsync("/api/rules/evaluate", new { agentId = userAgent, tool = "web_search" }, token))
                Assert.True((await Json(tool)).GetProperty("allowed").GetBoolean());
            using (var foreign = await userClient.PostAsJsonAsync("/api/rules/evaluate", new { agentId = adminAgent, tool = "web_search" }, token))
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

            // The limit counts each registry apart: an account at its limit leaves the Global allowance alone, and
            // a full Global registry leaves every account's own allowance alone.
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var fill = new NpgsqlCommand("""
                    INSERT INTO deny_rules (id, owner_user_id, scope, agent_id, kind, effect, pattern, note, position)
                    SELECT gen_random_uuid(), @owner, 'agent', @agent, 'tool', 'deny', 'exec', 'limit fixture', n
                    FROM generate_series(1, @count) n;
                    """, connection);
                fill.Parameters.AddWithValue("owner", user.Id);
                fill.Parameters.AddWithValue("agent", userAgent);
                fill.Parameters.AddWithValue("count", DenyRuleStore.MaxRulesPerOwner - 2);
                await fill.ExecuteNonQueryAsync(token);
            }
            using (var full = await userClient.PostAsJsonAsync("/api/rules",
                new { scope = "agent", agentId = userAgent, kind = "tool", effect = "deny", pattern = "exec" }, token))
            {
                Assert.Equal(HttpStatusCode.Conflict, full.StatusCode);
                Assert.Contains("At most", (await Json(full)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using var adminGlobal = await adminClient.PostAsJsonAsync("/api/rules", new { scope = "global", kind = "tool", effect = "deny", pattern = "exec_interactive" }, token);
            Assert.Equal(HttpStatusCode.Created, adminGlobal.StatusCode);
            var adminGlobalId = (await Json(adminGlobal)).GetProperty("id").GetGuid();
            using (var adminOwn = await adminClient.PostAsJsonAsync("/api/rules",
                new { scope = "agent", agentId = adminAgent, kind = "tool", effect = "deny", pattern = "exec" }, token))
                Assert.Equal(HttpStatusCode.Created, adminOwn.StatusCode);

            // Moving a rule into a full registry is refused like adding one, and leaves the rule where it was.
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var fill = new NpgsqlCommand("""
                    INSERT INTO deny_rules (id, owner_user_id, scope, agent_id, kind, effect, pattern, note, position)
                    SELECT gen_random_uuid(), @owner, 'agent', @agent, 'tool', 'deny', 'exec', 'limit fixture', n
                    FROM generate_series(1, @maximum - (SELECT count(*) FROM deny_rules WHERE owner_user_id=@owner)) n;
                    """, connection);
                fill.Parameters.AddWithValue("owner", admin.Id);
                fill.Parameters.AddWithValue("agent", adminAgent);
                fill.Parameters.AddWithValue("maximum", DenyRuleStore.MaxRulesPerOwner);
                await fill.ExecuteNonQueryAsync(token);
            }
            using (var fullMove = await adminClient.PutAsJsonAsync($"/api/rules/{adminGlobalId}",
                new { scope = "agent", agentId = adminAgent, kind = "tool", effect = "deny", pattern = "exec_interactive", expectedRevision = 1 }, token))
            {
                Assert.Equal(HttpStatusCode.Conflict, fullMove.StatusCode);
                Assert.Contains("At most", (await Json(fullMove)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }

            // The Administrator is unchanged: it edits and deletes Global rules, and the User sees the result.
            using (var adminEdit = await adminClient.PutAsJsonAsync($"/api/rules/{adminGlobalId}",
                new { scope = "global", kind = "tool", effect = "deny", pattern = "exec_interactive", note = "No terminals.", expectedRevision = 1 }, token))
                Assert.Equal(HttpStatusCode.OK, adminEdit.StatusCode);
            using (var seen = await userClient.GetAsync("/api/rules", token))
                Assert.Contains((await Json(seen)).GetProperty("rules").EnumerateArray(),
                    rule => rule.GetProperty("id").GetGuid() == adminGlobalId && rule.GetProperty("note").GetString() == "No terminals.");
            using (var adminDelete = await adminClient.DeleteAsync($"/api/rules/{adminGlobalId}?expectedRevision=2", token))
                Assert.Equal(HttpStatusCode.NoContent, adminDelete.StatusCode);
            using (var ownDelete = await userClient.DeleteAsync($"/api/rules/{own}?expectedRevision=2", token))
                Assert.Equal(HttpStatusCode.NoContent, ownDelete.StatusCode);
        }
        finally
        {
            userClient.Dispose();
            adminClient.Dispose();
            await userFactory.DisposeAsync();
            await adminFactory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(cs, admin.Id, user.Id);
            Directory.Delete(userWorkspace, recursive: true);
            Directory.Delete(adminWorkspace, recursive: true);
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
