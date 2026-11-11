using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Deny rules at tool dispatch through the real run loop: refused calls never reach the
// execution runtime or the file system, keep their call identity and receive a structured
// failed receipt; allowed calls in the same group still run.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static ToolCallPolicyChain DenyRulePolicy(Fixture fixture, BashParserLibrary? parser = null) =>
        new([new DenyRuleToolPolicy(new DenyRuleStore(PostgresTestSupport.Configuration(
            fixture.ConnectionString, "unused", "unused")), parser ?? BashParserTests.Library)]);

    private static object FunctionCall(int index, string id, string name, object arguments) => new
    {
        index,
        id,
        type = "function",
        function = new { name, arguments = JsonSerializer.Serialize(arguments) }
    };

    private static async Task<(string Status, string Result, string? Error)[]> ReadReceiptsAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status, provider_result_content, error FROM tool_executions WHERE run_id=@run ORDER BY sequence", connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<(string, string, string?)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return rows.ToArray();
    }

    private static Task<List<JsonElement>> RunToolGroupAsync(Fixture fixture, WorkspaceSettings workspace,
        RecordingExecRuntime runtime, ToolCallPolicyChain policy, params object[] calls) =>
        RunToolGroupAsync(fixture, workspace, runtime, policy, false, calls);

    // member: the run is a subagent member's (its claim names a parent conversation).
    private static async Task<List<JsonElement>> RunToolGroupAsync(Fixture fixture, WorkspaceSettings workspace,
        RecordingExecRuntime runtime, ToolCallPolicyChain policy, bool member, params object[] calls)
    {
        var requests = new List<JsonElement>();
        using var client = new HttpClient(new StubHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            requests.Add(body.RootElement.Clone());
            return requests.Count == 1
                ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                : Sse(HttpStatusCode.OK, TextStream("Done."));
        }));
        var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
        if (member) claim = claim with { ParentConversationId = Guid.NewGuid() };
        await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
            providerContextService: CreateProviderContextService(), execRuntime: runtime, toolPolicy: policy);
        return requests;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerDenyRuleCases
    {
        [PostgreSqlFact]
        public async Task DenyRulesRefuseMatchingCallsBeforeTheyRunAndAllowTheRest()
        {
            var fixture = await CreateFixture();
            try
            {
                var store = new DenyRuleStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"));
                var secrets = await store.CreateAsync(fixture.UserId, administrator: false, new(DenyRuleScope.Agent, null, fixture.AgentId,
                    new(DenyRuleKind.Path, DenyRuleEffect.Deny, PathAccess.Read, "secrets/**", "Vault copies only."), true, null),
                    TestContext.Current.CancellationToken);
                Assert.Equal(DenyRuleMutationStatus.Succeeded, secrets.Status);
                var workspace = Workspace(fixture);
                var root = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Directory.CreateDirectory(Path.Combine(root, "secrets"));
                Directory.CreateDirectory(Path.Combine(root, ".git"));
                await File.WriteAllTextAsync(Path.Combine(root, "secrets", "key"), "s3cret\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "readme.md"), "hello\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "secrets", "AGENTS.md"), "classified guidance\n", TestContext.Current.CancellationToken);
                var runtime = new RecordingExecRuntime(workspace);

                var requests = await RunToolGroupAsync(fixture, workspace, runtime, DenyRulePolicy(fixture),
                    ExecCall(0, "force", "git status && git push --force origin main"),
                    ExecCall(1, "plain", "printf allowed"),
                    FunctionCall(2, "internals", FileTools.CreateName, new { path = ".git/config", content = "[core]\n" }),
                    FunctionCall(3, "secret", FileTools.ReadName, new { path = "/workspaces/" + fixture.AgentId + "/secrets/key" }),
                    FunctionCall(4, "listing", FileTools.ListName, new { path = ".", recursive = true }),
                    FunctionCall(5, "opaque", ExecInteractiveTool.Name, new { action = "start", command = "eval \"$GENERATED\"" }),
                    // A near-miss read never suggests a read-denied file, and replacing one (whose result
                    // diff would show its old content) is a read as well as a write.
                    FunctionCall(6, "near_miss", FileTools.ReadName, new { path = "secret/key" }),
                    FunctionCall(7, "replace_secret", FileTools.CreateName, new
                    {
                        path = "secrets/key",
                        content = "x\n",
                        expected_sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("s3cret\n"u8))
                    }),
                    // Writing below a read-denied directory never delivers its instruction file.
                    FunctionCall(8, "write_secret_dir", FileTools.CreateName, new { path = "secrets/new.txt", content = "x\n" }));

                Assert.Equal(1, runtime.CallCount); // Only 'printf allowed' reached the runtime.
                Assert.Empty(runtime.InteractiveCalls);
                Assert.False(File.Exists(Path.Combine(root, ".git", "config")));
                var receipts = await ReadReceiptsAsync(fixture);
                Assert.Equal(new[] { "execution_failed", "succeeded", "execution_failed", "execution_failed", "succeeded", "execution_failed",
                        "execution_failed", "execution_failed", "succeeded" },
                    receipts.Select(receipt => receipt.Status));
                using (var nearMiss = JsonDocument.Parse(receipts[6].Result))
                {
                    Assert.Equal("not_found", nearMiss.RootElement.GetProperty("code").GetString());
                    Assert.DoesNotContain("secrets/key", receipts[6].Result, StringComparison.Ordinal);
                }
                Assert.Contains("Vault copies only.", receipts[7].Result, StringComparison.Ordinal);
                Assert.DoesNotContain("classified guidance", receipts[8].Result, StringComparison.Ordinal);
                Assert.Equal("s3cret\n", await File.ReadAllTextAsync(Path.Combine(root, "secrets", "key"), TestContext.Current.CancellationToken));

                using (var force = JsonDocument.Parse(receipts[0].Result))
                {
                    Assert.Equal("refused", force.RootElement.GetProperty("status").GetString());
                    var denial = Assert.Single(force.RootElement.GetProperty("denials").EnumerateArray());
                    Assert.Equal("git push --force origin main", denial.GetProperty("subject").GetString());
                    Assert.Equal("global", denial.GetProperty("rule").GetProperty("scope").GetString());
                    Assert.Equal(DenyRuleDefaults.Global[0].Pattern, denial.GetProperty("rule").GetProperty("pattern").GetString());
                    Assert.Contains("nothing was run", receipts[0].Error, StringComparison.Ordinal);
                }
                Assert.Contains("matches the global path deny rule '.git'", receipts[2].Result, StringComparison.Ordinal);
                Assert.Contains("Vault copies only.", receipts[3].Result, StringComparison.Ordinal);
                using (var listing = JsonDocument.Parse(receipts[4].Result))
                {
                    var listed = listing.RootElement.GetProperty("entries").EnumerateArray()
                        .Select(entry => entry.GetProperty("path").GetString()).ToArray();
                    Assert.Contains("readme.md", listed);
                    Assert.Contains("secrets", listed);
                    Assert.DoesNotContain("secrets/key", listed);
                    Assert.Contains("hidden by read deny rules", listing.RootElement.GetProperty("note").GetString(), StringComparison.Ordinal);
                }
                using (var opaque = JsonDocument.Parse(receipts[5].Result))
                    Assert.Equal("eval of text computed at run time",
                        opaque.RootElement.GetProperty("denials")[0].GetProperty("construct").GetString());

                // The provider receives each refusal as that call's tool result.
                Assert.Equal(2, requests.Count);
                Assert.Equal(receipts[0].Result, ToolMessageContent(requests[1], "force"));
                Assert.Equal(receipts[5].Result, ToolMessageContent(requests[1], "opaque"));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A member's nested SUBAGENTS.md hidden by a read deny rule is not delivered, and does not fall back to that directory's
        // AGENTS.md (as a hidden AGENTS.md never falls back to CLAUDE.md).
        [PostgreSqlFact]
        public async Task AReadDeniedSubagentsMdIsNotDeliveredToAMemberAndDoesNotFallBack()
        {
            var fixture = await CreateFixture();
            try
            {
                var store = new DenyRuleStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"));
                Assert.Equal(DenyRuleMutationStatus.Succeeded, (await store.CreateAsync(fixture.UserId, administrator: false, new(DenyRuleScope.Agent, null,
                    fixture.AgentId, new(DenyRuleKind.Path, DenyRuleEffect.Deny, PathAccess.Read, "docs/SUBAGENTS.md", "Not for members."),
                    true, null), TestContext.Current.CancellationToken)).Status);
                var workspace = Workspace(fixture);
                var root = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Directory.CreateDirectory(Path.Combine(root, "docs"));
                await File.WriteAllTextAsync(Path.Combine(root, "docs", "SUBAGENTS.md"), "member guidance\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "docs", "AGENTS.md"), "agents guidance\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "docs", "notes.md"), "notes\n", TestContext.Current.CancellationToken);
                await RunToolGroupAsync(fixture, workspace, new RecordingExecRuntime(workspace), DenyRulePolicy(fixture), member: true,
                    FunctionCall(0, "read", FileTools.ReadName, new { path = "docs/notes.md" }));
                var receipt = Assert.Single(await ReadReceiptsAsync(fixture));
                Assert.Equal("succeeded", receipt.Status);
                Assert.DoesNotContain("member guidance", receipt.Result, StringComparison.Ordinal);
                Assert.DoesNotContain("agents guidance", receipt.Result, StringComparison.Ordinal);
                Assert.DoesNotContain(ProjectInstructions.ResultProperty, receipt.Result, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A member's nested result names SUBAGENTS.md in its note only when it delivers one; otherwise the note is the root's, byte for
        // byte (a member without SUBAGENTS.md reads exactly what its parent does).
        [PostgreSqlFact]
        public async Task AMembersNestedResultUsesTheRootsNoteUnlessItDeliversSubagentsMd()
        {
            var fixture = await CreateFixture();
            try
            {
                var workspace = Workspace(fixture);
                var root = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Directory.CreateDirectory(Path.Combine(root, "docs"));
                Directory.CreateDirectory(Path.Combine(root, "lib"));
                await File.WriteAllTextAsync(Path.Combine(root, "docs", "AGENTS.md"), "docs rules\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "docs", "notes.md"), "notes\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "lib", "AGENTS.md"), "lib rules\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "lib", "SUBAGENTS.md"), "lib member rules\n", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(root, "lib", "code.txt"), "code\n", TestContext.Current.CancellationToken);
                await RunToolGroupAsync(fixture, workspace, new RecordingExecRuntime(workspace), new ToolCallPolicyChain([]), member: true,
                    FunctionCall(0, "docs", FileTools.ReadName, new { path = "docs/notes.md" }),
                    FunctionCall(1, "lib", FileTools.ReadName, new { path = "lib/code.txt" }));
                var receipts = await ReadReceiptsAsync(fixture);
                JsonElement Instructions(int index) =>
                    JsonDocument.Parse(receipts[index].Result).RootElement.GetProperty(ProjectInstructions.ResultProperty).Clone();
                var docs = Instructions(0);
                Assert.Equal(ProjectInstructions.NestedNote, docs.GetProperty("note").GetString());
                Assert.Equal("docs/AGENTS.md", Assert.Single(docs.GetProperty("files").EnumerateArray()).GetProperty("path").GetString());
                var lib = Instructions(1);
                Assert.Equal(ProjectInstructions.MemberNestedNote, lib.GetProperty("note").GetString());
                var file = Assert.Single(lib.GetProperty("files").EnumerateArray());
                Assert.Equal(("lib/SUBAGENTS.md", "lib member rules\n"), (file.GetProperty("path").GetString(), file.GetProperty("content").GetString()));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AMissingParserRefusesShellCallsOnlyWhileShellOrPathRulesApply()
        {
            var fixture = await CreateFixture();
            try
            {
                using var missing = new BashParserLibrary(Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}", BashParserLibrary.FileName));
                var workspace = Workspace(fixture);
                await File.WriteAllTextAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "a.txt"), "a\n",
                    TestContext.Current.CancellationToken);
                var runtime = new RecordingExecRuntime(workspace);
                await RunToolGroupAsync(fixture, workspace, runtime, DenyRulePolicy(fixture, missing),
                    ExecCall(0, "ls", "ls"),
                    FunctionCall(1, "read", FileTools.ReadName, new { path = "a.txt" }));
                Assert.Equal(0, runtime.CallCount);
                var receipts = await ReadReceiptsAsync(fixture);
                Assert.Equal(new[] { "execution_failed", "succeeded" }, receipts.Select(receipt => receipt.Status));
                Assert.Contains("parser unavailable", receipts[0].Result, StringComparison.Ordinal);
                Assert.Contains("could not be loaded", receipts[0].Result, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task WithoutShellOrPathRulesNothingIsParsed()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreatePrivateInstanceFixture(schema);
            try
            {
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var clear = new NpgsqlCommand("DELETE FROM deny_rules", connection);
                    await clear.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                using var missing = new BashParserLibrary(Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}", BashParserLibrary.FileName));
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                await RunToolGroupAsync(fixture, workspace, runtime, DenyRulePolicy(fixture, missing),
                    ExecCall(0, "dynamic", "cmd=printf; $cmd ok"));
                Assert.Equal(1, runtime.CallCount);
                // The missing parser was never needed: the dynamic command ran.
                Assert.Equal("succeeded", Assert.Single(await ReadReceiptsAsync(fixture)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
