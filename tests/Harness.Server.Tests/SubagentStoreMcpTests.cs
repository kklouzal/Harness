using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    // A child created through the real delegation path gets no selection rows of its own, even with
    // defaults on; it resolves to its parent's selection, read-only, and its runs snapshot that.
    [PostgreSqlFact]
    public async Task SubagentChildrenUseTheParentsMcpSelectionReadOnly()
    {
        await WithStore(async f =>
        {
            var owner = f.Parent.OwnerUserId;
            var store = new McpStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"),
                new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
            await McpTestServices.RemoveServerAsync(f.ConnectionString, "subagent-ref");
            try
            {
                var server = await store.CreateServerAsync(owner, new("subagent-ref", "https://mcp.example/mcp", null, null, null, null, true,
                    null, null, null, null), f.Token);
                var id = server.Config.Id;
                await store.ReconcileToolsAsync(id, server.Config.Revision, [new McpAdvertisedTool("echo", null, "Echo.",
                JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } }), null, null)], f.Token);
                await store.UpdateToolAsync(id, "echo", true, null, f.Token);
                // The parent predates the server; give it a selection directly (its run is active).
                await f.Execute("""
                INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled) VALUES(@conversation, @owner, @server, TRUE);
                INSERT INTO mcp_conversation_tools(conversation_id, owner_user_id, server_id, tool_name, enabled)
                    VALUES(@conversation, @owner, @server, 'echo', TRUE);
                """, ("server", id));

                var child = await f.Create();
                Assert.Equal(0L, await f.Scalar("""
                SELECT (SELECT count(*) FROM mcp_conversation_servers WHERE conversation_id=@child)
                     + (SELECT count(*) FROM mcp_conversation_tools WHERE conversation_id=@child)
                """, ("child", child.Conversation)));
                var selections = new McpSelectionStore(store);
                var view = (await selections.GetAsync(owner, child.Conversation, (_, _) => (McpStatus.Unknown, null), f.Token))!;
                Assert.True(view.ReadOnly);
                Assert.Equal(f.Parent.ConversationId, view.InheritedFrom);
                // The registry is the instance's: other tests' servers may appear beside this one.
                var entry = view.Servers.Single(candidate => candidate.ServerId == id);
                Assert.True(entry.Enabled);
                Assert.True(Assert.Single(entry.Tools).Enabled);
                Assert.Equal("inherited_selection", (await Assert.ThrowsAsync<McpException>(() => selections.UpdateAsync(owner,
                    child.Conversation, [new(id, false, null)], (_, _) => (McpStatus.Unknown, null), f.Token))).Code);
                var snapshot = (string)(await f.Scalar("SELECT harness_mcp_run_tools(@owner, @child)::text", ("child", child.Conversation)))!;
                Assert.Equal("subagent-ref__echo", JsonDocument.Parse(snapshot).RootElement[0].GetProperty("harness_name").GetString());
                // The parent's selection can change while it and its child have work: the child's next call of the tool is refused.
                Assert.True((await store.GetCallTargetAsync(owner, child.Conversation, id, "echo", f.Token))!.ServerOn);
                var revision = (long)(await f.Scalar("SELECT harness_mcp_selection_revision(@child)", ("child", child.Conversation)))!;
                Assert.NotNull(await selections.UpdateAsync(owner, f.Parent.ConversationId, [new(id, false, null)],
                    (_, _) => (McpStatus.Unknown, null), f.Token));
                var target = (await store.GetCallTargetAsync(owner, child.Conversation, id, "echo", f.Token))!;
                Assert.Equal((false, true), (target.ServerOn, target.ToolOn));
                Assert.Equal(revision + 1, await f.Scalar("SELECT harness_mcp_selection_revision(@child)", ("child", child.Conversation)));
            }
            finally
            {
                // The registry is instance-wide and this server is on by default: left behind, it joins the tool list of every
                // later conversation in the schema, which a test expecting the exact child catalogue then sees.
                await McpTestServices.RemoveServerAsync(f.ConnectionString, "subagent-ref");
            }
        });
    }

    // A per-account server (docs/mcp.md#per-account-credentials): a child's run is its owner's, so the server's tools
    // reach it exactly when that owner has entered its own credential.
    [PostgreSqlFact]
    public async Task SubagentChildrenGetAPerAccountServersToolsOnlyWithTheirOwnersOwnCredential()
    {
        await WithStore(async f =>
        {
            var owner = f.Parent.OwnerUserId;
            var store = new McpStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"),
                new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
            await McpTestServices.RemoveServerAsync(f.ConnectionString, "subagent-own");
            try
            {
                var server = await store.CreateServerAsync(owner, new("subagent-own", "https://mcp.example/mcp", null, McpAuthKinds.Bearer, null, null, true,
                    null, null, null, null, CredentialMode: McpCredentialModes.PerAccount), f.Token);
                var id = server.Config.Id;
                await store.ReconcileToolsAsync(id, server.Config.Revision, [new McpAdvertisedTool("echo", null, "Echo.",
                    JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } }), null, null)], f.Token);
                await store.UpdateToolAsync(id, "echo", true, null, f.Token);
                await f.Execute("""
                INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled) VALUES(@conversation, @owner, @server, TRUE);
                INSERT INTO mcp_conversation_tools(conversation_id, owner_user_id, server_id, tool_name, enabled)
                    VALUES(@conversation, @owner, @server, 'echo', TRUE);
                """, ("server", id));
                var child = await f.Create();
                var selections = new McpSelectionStore(store);
                async Task<(bool Own, int Offered, string Snapshot)> ChildAsync()
                {
                    var entry = (await selections.GetAsync(owner, child.Conversation, (_, _) => (McpStatus.Unknown, null), f.Token))!
                        .Servers.Single(candidate => candidate.ServerId == id);
                    Assert.True(entry.PerAccount && entry.Enabled);
                    return (entry.OwnCredential, entry.EnabledToolCount,
                        (string)(await f.Scalar("SELECT harness_mcp_run_tools(@owner, @child)::text", ("child", child.Conversation)))!);
                }

                var without = await ChildAsync();
                Assert.Equal((false, 0), (without.Own, without.Offered));
                Assert.DoesNotContain("subagent-own__echo", without.Snapshot, StringComparison.Ordinal);
                await store.SaveAccountCredentialAsync(owner, id, (await store.GetConfigAsync(id, f.Token))!.Revision, null, "owner-token-0001", f.Token);
                // Its own session lists the tool exactly as the registry has it (recorded here as a connection would).
                var definition = McpCanonicalJson.Sha256(new McpAdvertisedTool("echo", null, "Echo.",
                    JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } }), null, null).Definition());
                await store.RecordAccountListingAsync(id, owner, await store.AccountGenerationAsync(id, owner, f.Token),
                    new(new Dictionary<string, string> { ["echo"] = definition }, new Dictionary<string, string>(), null), f.Token);
                var with = await ChildAsync();
                Assert.Equal((true, 1), (with.Own, with.Offered));
                Assert.Contains("subagent-own__echo", with.Snapshot, StringComparison.Ordinal);
                Assert.True(await store.RemoveAccountCredentialAsync(owner, id, f.Token));
                Assert.DoesNotContain("subagent-own__echo", (await ChildAsync()).Snapshot, StringComparison.Ordinal);
            }
            finally { await McpTestServices.RemoveServerAsync(f.ConnectionString, "subagent-own"); }
        });
    }
}
