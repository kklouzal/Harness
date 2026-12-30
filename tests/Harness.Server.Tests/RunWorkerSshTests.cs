using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// SSH hosts through the real run loop and PostgreSQL (docs/design/ssh-implementation.md): the catalog, the
// inventory frame, a fleet call against a real sshd through the relay, Plan-mode-free refusals, and the
// per-binding tool switches as claimed.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static CancellationToken SshToken => TestContext.Current.CancellationToken;

    private static (SshService Service, SshStore Store, SshProxyRelay Relay) SshServices(string connectionString)
    {
        var store = new SshStore(connectionString);
        var relay = new SshProxyRelay(NullLogger<SshProxyRelay>.Instance);
        return (new SshService(store, new CredentialProtector(RandomNumberGenerator.GetBytes(32)), new SshSessions(relay),
            NullLogger<SshService>.Instance), store, relay);
    }

    private static async Task<(SshKeyRecord Key, SshHostRecord Host)> RegisterHostAsync(SshService ssh, Guid owner, SshdServer server,
        string name, string[] tags, RelayRuntime runtime)
    {
        var (material, publicKey) = SshKeys.Generate(SshKeys.GenerateEd25519);
        await server.AuthorizeAsync(publicKey.Line);
        var keyId = Guid.NewGuid();
        var key = await ssh.Store.CreateKeyAsync(owner, keyId, "fleet-" + name, publicKey, ssh.ProtectKey(keyId, material), "generated", SshToken);
        var host = await ssh.Store.CreateHostAsync(owner, Guid.NewGuid(), new(name, "127.0.0.1", server.Port, server.User, keyId, "linux", tags, "test host", true), SshToken);
        var fingerprint = await server.FingerprintAsync();
        var unconfirmed = await ssh.TestAsync(runtime, owner, host, null, SshToken);
        Assert.Equal(SshStatuses.HostKeyUnconfirmed, unconfirmed.Status);
        Assert.Equal(fingerprint, unconfirmed.HostKeyFingerprint);
        Assert.False(unconfirmed.Pinned);
        var accepted = await ssh.TestAsync(runtime, owner, host, fingerprint, SshToken);
        Assert.Equal((SshStatuses.Ok, "ok", true), (accepted.Status, accepted.Auth, accepted.Pinned));
        return (key, (await ssh.Store.ReadHostAsync(owner, host.Id, SshToken))!);
    }

    private static async Task<IReadOnlyList<HarnessToolResult>> SshTurnAsync(Fixture fixture, RunWorker.RunClaim claim, SshService ssh, IExecRuntime runtime,
        IEnumerable<(string Tool, object Arguments)> calls, ToolCallPolicyChain? policy = null, Action<HarnessTurnRequest>? observe = null, ForegroundCommands? commands = null)
    {
        var results = new List<HarnessToolResult>();
        var executor = new DelegateTurnExecutor(async (_, request, token) =>
        {
            observe?.Invoke(request);
            var index = 0;
            foreach (var (tool, arguments) in calls)
                results.Add(await request.OrderedToolCallback!(new(new($"ssh-call-{index++}", tool, JsonSerializer.Serialize(arguments)), []), token));
            return new("ssh-thread", "ssh-turn", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
        });
        await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
            providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
            toolPolicy: policy, execRuntime: runtime, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), ssh: ssh,
            foregroundCommands: commands);
        return results;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerSshCases
    {
        [PostgreSqlFact]
        public async Task SshFleetCallRunsThroughTheRelayWithPerHostResultsAndTheFrame()
        {
            Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
            var fixture = await CreateFixture();
            await ConfigureCodexProvider(fixture);
            await using var server = await SshdServer.StartAsync();
            await using var runtime = await RelayRuntime.StartAsync();
            var (ssh, _, relay) = SshServices(fixture.ConnectionString);
            await using var _ = relay;
            try
            {
                await RegisterHostAsync(ssh, fixture.UserId, server, "router-a", ["mikrotik"], runtime);
                await RegisterHostAsync(ssh, fixture.UserId, server, "router-b", ["mikrotik"], runtime);
                // A disabled host is reported, not silently skipped.
                var (_, off) = await RegisterHostAsync(ssh, fixture.UserId, server, "router-old", ["mikrotik"], runtime);
                await ssh.Store.UpdateHostAsync(fixture.UserId, off.Id, off.Revision, new(off.Name, off.Address, off.Port, off.Username, off.KeyId, off.Platform, off.Tags, off.Notes, false), SshToken);

                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString, SshToken))!;
                IReadOnlyList<HarnessToolDefinition>? advertised = null;
                var results = await SshTurnAsync(fixture, claim, ssh, runtime,
                [
                    (SshTool.Name, new { action = "list", match = "tag:mikrotik" }),
                    (SshTool.Name, new { action = "run", targets = new[] { "tag:mikrotik" }, command = "echo hello-$USER; exit 3" }),
                    (SshTool.Name, new { action = "run", targets = new[] { "router" }, command = "true" })
                ], observe: request => advertised = request.Tools);

                Assert.Equal(SshTool.Name, advertised![^1].Name);
                var listed = JsonNode.Parse(results[0].Content)!;
                Assert.Equal(3, (int)listed["total"]!);
                Assert.DoesNotContain("BEGIN", results[0].Content);

                var run = JsonNode.Parse(results[1].Content)!;
                Assert.False(results[1].Success);
                Assert.Equal(3, (int)run["summary"]!["total"]!);
                Assert.Equal(2, (int)run["summary"]!["ok"]!);
                var byHost = run["results"]!.AsArray().ToDictionary(item => (string)item!["host"]!, item => item!);
                foreach (var name in new[] { "router-a", "router-b" })
                {
                    Assert.Equal(SshStatuses.Ok, (string)byHost[name]["status"]!);
                    Assert.Equal(3, (int)byHost[name]["exit_code"]!);
                    Assert.Equal($"hello-{server.User}\n", (string)byHost[name]["stdout"]!);
                }
                Assert.Equal(SshStatuses.Unavailable, (string)byHost["router-old"]["status"]!);
                Assert.False((bool)byHost["router-old"]["executed"]!);

                var refused = JsonNode.Parse(results[2].Content)!;
                Assert.Equal("refused", (string)refused["status"]!);
                Assert.Contains("Did you mean router-a, router-b, router-old?", (string)refused["error"]!);
                Assert.False((bool)refused["executed"]!);

                // The inventory frame was recorded at the run's input; the disabled host is not in it.
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(SshToken);
                await using var frame = new NpgsqlCommand("SELECT content FROM ssh_frames WHERE run_id=@run", connection);
                frame.Parameters.AddWithValue("run", claim.Id);
                var content = (string)(await frame.ExecuteScalarAsync(SshToken))!;
                Assert.Contains("- router-a: ", content);
                Assert.DoesNotContain("router-old", content);
                Assert.Equal(SshStatuses.Ok, (await ssh.Store.ListHostsAsync(fixture.UserId, SshToken)).Single(host => host.Name == "router-a").LastStatus);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AChangedHostKeyFailsTheCallAndIsRecordedForTheDevicesPage()
        {
            Assert.SkipUnless(SshdServer.Available, "OpenSSH server is not installed.");
            var fixture = await CreateFixture();
            await using var server = await SshdServer.StartAsync();
            await using var runtime = await RelayRuntime.StartAsync();
            var (ssh, store, relay) = SshServices(fixture.ConnectionString);
            await using var _ = relay;
            try
            {
                var (_, host) = await RegisterHostAsync(ssh, fixture.UserId, server, "box", [], runtime);
                // The host is reinstalled: the same address answers with another key.
                await using var replaced = await SshdServer.StartAsync();
                await replaced.AuthorizeAsync((await File.ReadAllTextAsync(server.AuthorizedKeys)).Trim());
                await store.UpdateHostAsync(fixture.UserId, host.Id, host.Revision, new(host.Name, host.Address, replaced.Port, host.Username, host.KeyId, host.Platform, host.Tags, host.Notes, true), SshToken);
                var moved = (await store.ReadHostAsync(fixture.UserId, host.Id, SshToken))!;
                // A port change clears the pin, so re-pin to the old key to simulate the reinstall.
                Assert.Null(moved.Pin);
                Assert.True(await store.PinAsync(fixture.UserId, host.Id, moved.Address, moved.Port, host.Pin!.Algorithm, host.Pin.Key, host.Pin.Fingerprint, SshToken));
                moved = (await store.ReadHostAsync(fixture.UserId, host.Id, SshToken))!;

                var outcome = await ssh.RunAsync(runtime, fixture.UserId, moved, "true", TimeSpan.FromSeconds(10), 1000, 1000, SshToken);
                Assert.Equal(SshStatuses.HostKeyChanged, outcome.Status);
                Assert.Equal(false, outcome.Executed);
                var recorded = (await store.ReadHostAsync(fixture.UserId, host.Id, SshToken))!;
                Assert.Equal(await replaced.FingerprintAsync(), recorded.MismatchFingerprint);
                Assert.Equal(SshStatuses.HostKeyChanged, recorded.LastStatus);

                // Only an explicit acceptance re-pins, and it clears the warning.
                var accepted = await ssh.TestAsync(runtime, fixture.UserId, recorded, await replaced.FingerprintAsync(), SshToken);
                Assert.Equal("ok", accepted.Auth);
                var repinned = (await store.ReadHostAsync(fixture.UserId, host.Id, SshToken))!;
                Assert.Equal(await replaced.FingerprintAsync(), repinned.Pin!.Fingerprint);
                Assert.Null(repinned.MismatchFingerprint);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task SwitchedOffToolsAreLeftOutOfTheCatalogAndRefusedAtDispatch()
        {
            var fixture = await CreateFixture();
            await ConfigureCodexProvider(fixture);
            try
            {
                // What a claim of a bound conversation's run takes from its binding (snapshot kept by COALESCE).
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(SshToken);
                    await using var set = new NpgsqlCommand("UPDATE runs SET disabled_tools=ARRAY['exec','web_fetch'] WHERE id=@run", connection);
                    set.Parameters.AddWithValue("run", fixture.RunId);
                    await set.ExecuteNonQueryAsync(SshToken);
                }
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString, SshToken))!;
                Assert.Equal(["exec", "web_fetch"], claim.DisabledTools.Order());
                IReadOnlyList<HarnessToolDefinition>? advertised = null;
                var runtime = new RecordingExecRuntime(Workspace(fixture));
                var results = await SshTurnAsync(fixture, claim, null!, runtime, [(ExecTool.Name, new { command = "echo hi" })],
                    new ToolCallPolicyChain([new ChannelToolsPolicy()]), request => advertised = request.Tools);
                Assert.DoesNotContain(advertised!, tool => tool.Name is "exec" or "web_fetch");
                Assert.Contains(advertised!, tool => tool.Name == FileTools.ReadName);
                var refusal = JsonNode.Parse(results[0].Content)!;
                Assert.Equal(ChannelToolsPolicy.PolicyName, (string)refusal["policy"]!);
                Assert.Equal(0, runtime.CallCount);

                // The static resolution (context counting) sees the same set from the run.
                var resolved = await ConversationToolCatalog.ResolveAsync(false, fixture.ConnectionString, fixture.UserId, fixture.ConversationId, SshToken, claim.Id);
                Assert.DoesNotContain(resolved, tool => tool.Name is "exec" or "web_fetch");
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ASubagentChildTakesItsParentRunsSwitchedOffTools()
        {
            var fixture = await CreateFixture();
            try
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(SshToken);
                var child = Guid.NewGuid();
                var parent = Guid.NewGuid();
                await using (var seed = new NpgsqlCommand("""
                    UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@queued;
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Delegated child');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,disabled_tools)
                    VALUES(@parent,@owner,@conversation,'running',clock_timestamp(),ARRAY['ssh','exec']);
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status)
                    VALUES(@tool,@owner,@agent,@conversation,@parent,1,1,'delegate',gen_random_uuid(),
                        'subagent_create','{}','subagent_create','pending');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@task,@owner,@child,'queued');
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@task,@owner,@conversation,@conversation,@child,'task-1','Child task',@tool);
                    INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,
                        parent_execution_scope_id,child_conversation_id,member_id)
                    SELECT @task,@owner,@conversation,@parent,execution_scope_id,@child,@task
                    FROM runs WHERE id=@parent;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("parent", parent);
                    seed.Parameters.AddWithValue("queued", fixture.RunId);
                    seed.Parameters.AddWithValue("task", Guid.NewGuid());
                    seed.Parameters.AddWithValue("owner", fixture.UserId);
                    seed.Parameters.AddWithValue("agent", fixture.AgentId);
                    seed.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    seed.Parameters.AddWithValue("child", child);
                    seed.Parameters.AddWithValue("tool", Guid.NewGuid());
                    await seed.ExecuteNonQueryAsync(SshToken);
                }
                await using var read = new NpgsqlCommand("SELECT harness_run_disabled_tools(@owner,@child), harness_run_disabled_tools(@owner,@conversation)", connection);
                read.Parameters.AddWithValue("owner", fixture.UserId);
                read.Parameters.AddWithValue("child", child);
                read.Parameters.AddWithValue("conversation", fixture.ConversationId);
                await using var reader = await read.ExecuteReaderAsync(SshToken);
                Assert.True(await reader.ReadAsync(SshToken));
                Assert.Equal(["ssh", "exec"], reader.GetFieldValue<string[]>(0));
                // An unbound conversation of its own has nothing switched off.
                Assert.Empty(reader.GetFieldValue<string[]>(1));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
