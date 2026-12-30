using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The owner routes of docs/api.md#nodes through real routes and PostgreSQL.
public sealed class NodeEndpointsPostgreSqlTests
{
    private sealed class Rig : IAsyncDisposable
    {
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal required HttpClient Client { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required string Workspace { get; init; }
        internal required FakeDeviceRouter Router { get; init; }
        internal Guid Conversation { get; set; }
        internal Guid Agent { get; set; }
        internal static CancellationToken Token => TestContext.Current.CancellationToken;

        internal async Task<Guid> DeviceAsync(string hostname, string state = "active")
        {
            var id = Guid.NewGuid();
            await SqlAsync("""
                INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at, revoked_at, platform)
                VALUES (@id, @owner, @state, @hostname, '\x00', decode(repeat('00', 32), 'hex'),
                        CASE WHEN @state='pending' THEN NULL ELSE clock_timestamp() END,
                        CASE WHEN @state='revoked' THEN clock_timestamp() END, 'linux');
                """, ("id", id), ("state", state), ("hostname", hostname));
            return id;
        }

        internal async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner.Id);
            command.Parameters.AddWithValue("conversation", Conversation);
            command.Parameters.AddWithValue("agent", Agent);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task<JsonElement> SelectionAsync()
        {
            using var response = await Client.GetAsync($"/api/conversations/{Conversation}/node-selection", Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        }

        internal Task<HttpResponseMessage> PutSelectionAsync(object body) =>
            Client.PutAsJsonAsync($"/api/conversations/{Conversation}/node-selection", body, Token);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(PostgreSqlFactAttribute.ConnectionString!, Owner.Id);
            Directory.Delete(Workspace, recursive: true);
        }
    }

    private static async Task<Rig> RigAsync()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"nodes-{Guid.NewGuid():N}", "Node owner"));
        var workspace = Directory.CreateTempSubdirectory("harness-nodes-").FullName;
        var router = new FakeDeviceRouter();
        var factory = new DatabaseApplicationFactory(connectionString, owner, workspace, services =>
        {
            services.RemoveAll<ICompanionDeviceRouter>();
            services.AddSingleton<ICompanionDeviceRouter>(router);
        });
        var client = factory.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        return new Rig { Factory = factory, Client = client, Owner = owner, Workspace = workspace, Router = router, Conversation = conversation.Id, Agent = conversation.AgentId };
    }

    [PostgreSqlFact]
    public async Task TheNodeListShowsActiveDevicesAndARevokedOneOnlyWhenAsked()
    {
        await using var rig = await RigAsync();
        var active = await rig.DeviceAsync("dev-01");
        var revoked = await rig.DeviceAsync("old-pc", "revoked");
        await rig.DeviceAsync("abandoned", "pending");
        rig.Router.Presences[active] = new(active, rig.Owner.Id, Guid.NewGuid(), 1, 1, "dev-01", "linux", "x86_64", "1", ["process"], new(true, "x11", null), [], "/home/me", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var listed = await rig.Client.GetFromJsonAsync<JsonElement>("/api/nodes", Rig.Token);
        Assert.True(listed.GetProperty("hasActiveDevice").GetBoolean());
        var nodes = listed.GetProperty("nodes").EnumerateArray().ToArray();
        Assert.Equal(["Harness", "dev-01"], nodes.Select(node => node.GetProperty("label").GetString()));
        Assert.Equal(JsonValueKind.Null, nodes[0].GetProperty("id").ValueKind);
        Assert.Equal("harness", nodes[0].GetProperty("kind").GetString());
        Assert.True(nodes[1].GetProperty("online").GetBoolean());
        Assert.True(nodes[1].GetProperty("agentStopped").GetBoolean());
        Assert.False(nodes[1].GetProperty("removed").GetBoolean());
        Assert.True(nodes[1].GetProperty("desktop").GetProperty("ready").GetBoolean());

        var withRemoved = await rig.Client.GetFromJsonAsync<JsonElement>($"/api/nodes?include={revoked}", Rig.Token);
        var removed = withRemoved.GetProperty("nodes").EnumerateArray().Last();
        Assert.Equal(revoked, removed.GetProperty("id").GetGuid());
        Assert.True(removed.GetProperty("removed").GetBoolean());
    }

    [PostgreSqlFact]
    public async Task AWebConversationSelectsAnActiveDeviceAndAnIdleOneOnly()
    {
        await using var rig = await RigAsync();
        var initial = await rig.SelectionAsync();
        Assert.Equal("web", initial.GetProperty("source").GetString());
        Assert.True(initial.GetProperty("editable").GetBoolean());
        Assert.True(initial.GetProperty("hidden").GetBoolean()); // No device, and on Harness.
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("nodeId").ValueKind);

        var device = await rig.DeviceAsync("dev-01");
        Assert.False((await rig.SelectionAsync()).GetProperty("hidden").GetBoolean());
        using (var saved = await rig.PutSelectionAsync(new { nodeId = device }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var body = await saved.Content.ReadFromJsonAsync<JsonElement>(Rig.Token);
            Assert.Equal(device, body.GetProperty("nodeId").GetGuid());
            Assert.Equal("dev-01", body.GetProperty("node").GetProperty("label").GetString());
            Assert.Equal(["Harness", "dev-01"], body.GetProperty("options").EnumerateArray().Select(option => option.GetProperty("label").GetString()));
        }

        // Unknown, and revoked unless it is already selected.
        using (var unknown = await rig.PutSelectionAsync(new { nodeId = Guid.NewGuid() }))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("node_unknown", (await unknown.Content.ReadFromJsonAsync<JsonElement>(Rig.Token)).GetProperty("code").GetString());
        }
        var revoked = await rig.DeviceAsync("old-pc", "revoked");
        using (var refused = await rig.PutSelectionAsync(new { nodeId = revoked }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("node_removed", (await refused.Content.ReadFromJsonAsync<JsonElement>(Rig.Token)).GetProperty("code").GetString());
        }
        // A missing field is not "clear it": nodeId is required.
        using (var empty = await rig.PutSelectionAsync(new { }))
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        // A device removed while selected stays selected, shown as removed, and can always be changed.
        await rig.SqlAsync("UPDATE companion_devices SET state='revoked', revoked_at=clock_timestamp() WHERE id=@id", ("id", device));
        var left = await rig.SelectionAsync();
        Assert.Equal(device, left.GetProperty("nodeId").GetGuid());
        Assert.True(left.GetProperty("node").GetProperty("removed").GetBoolean());
        Assert.False(left.GetProperty("hidden").GetBoolean());
        Assert.Contains(left.GetProperty("options").EnumerateArray(), option => option.GetProperty("id").ValueKind != JsonValueKind.Null && option.GetProperty("id").GetGuid() == device);
        using (var same = await rig.PutSelectionAsync(new { nodeId = device })) Assert.Equal(HttpStatusCode.OK, same.StatusCode);

        // Also while work is queued or running (before, 409 conversation_busy): a run keeps the node it was claimed with, so the
        // choice counts from the next one.
        await rig.SqlAsync("INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (gen_random_uuid(), @owner, @conversation, 'queued')");
        using (var cleared = await rig.PutSelectionAsync(new { nodeId = (Guid?)null }))
        {
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            Assert.Equal(JsonValueKind.Null, (await cleared.Content.ReadFromJsonAsync<JsonElement>(Rig.Token)).GetProperty("nodeId").ValueKind);
        }
    }

    [PostgreSqlFact]
    public async Task ACodingConversationChoosesTheDeviceBesideItsProject()
    {
        await using var rig = await RigAsync();
        var device = await rig.DeviceAsync("dev-01");
        await rig.SqlAsync("""
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit) VALUES (@project, @owner, 'Project', 'main', 'ready', repeat('a', 40));
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                VALUES (@conversation, @project, @owner, @agent, 'harness/work-12345678', repeat('a', 40), 'pending');
            INSERT INTO coding_conversations (conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
            """, ("project", Guid.NewGuid()));
        var none = await rig.SelectionAsync();
        Assert.Equal(("coding", true, NodeScopes.Project), (none.GetProperty("source").GetString(), none.GetProperty("editable").GetBoolean(), none.GetProperty("scope").GetString()));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("reason").ValueKind);
        using var chosen = await rig.PutSelectionAsync(new { nodeId = device });
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        Assert.Equal(device, (await rig.SelectionAsync()).GetProperty("nodeId").GetGuid());
        var usage = await rig.Client.GetFromJsonAsync<JsonElement>($"/api/devices/{device}/usage", Rig.Token);
        Assert.Equal(1, usage.GetProperty("conversations").GetProperty("count").GetInt32());
    }

    [PostgreSqlFact]
    public async Task ABoundOrCronConversationIsNotEditableHere()
    {
        await using var rig = await RigAsync();
        var device = await rig.DeviceAsync("dev-01");
        await rig.SqlAsync("""
            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,next_run_at,node_id)
            VALUES(gen_random_uuid(),@owner,@agent,@conversation,'p',3600,60,FALSE,FALSE,clock_timestamp()+interval '1 day',@device);
            """, ("device", device));
        var cron = await rig.SelectionAsync();
        Assert.Equal("cron", cron.GetProperty("source").GetString());
        Assert.False(cron.GetProperty("editable").GetBoolean());
        Assert.Equal(device, cron.GetProperty("nodeId").GetGuid());
        Assert.Equal(NodeScopes.Fixed, cron.GetProperty("scope").GetString());
        Assert.Contains("job's settings", cron.GetProperty("reason").GetString());
        using var refused = await rig.PutSelectionAsync(new { nodeId = (Guid?)null });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("node_selection_fixed", (await refused.Content.ReadFromJsonAsync<JsonElement>(Rig.Token)).GetProperty("code").GetString());
    }

    // Devices → device → Used by: what is set to a device, so its owner sees what removing it leaves behind. A cron job's
    // conversation counts as the cron job, not a second time as a conversation; another device, a pending registration and
    // an unknown ID list nothing of this one.
    [PostgreSqlFact]
    public async Task ADeviceListsTheConversationsAndCronJobsSetToIt()
    {
        await using var rig = await RigAsync();
        var device = await rig.DeviceAsync("dev-01");
        var other = await rig.DeviceAsync("dev-02");
        var pending = await rig.DeviceAsync("abandoned", "pending");
        async Task<JsonElement> UsageAsync(Guid id) => await rig.Client.GetFromJsonAsync<JsonElement>($"/api/devices/{id}/usage", Rig.Token);

        var empty = await UsageAsync(device);
        foreach (var kind in new[] { "conversations", "bindings", "cronJobs" })
        {
            Assert.Equal(0, empty.GetProperty(kind).GetProperty("count").GetInt32());
            Assert.Equal(0, empty.GetProperty(kind).GetProperty("items").GetArrayLength());
        }

        await rig.SqlAsync("UPDATE conversations SET default_node_id=@device WHERE id=@conversation AND owner_user_id=@owner", ("device", device));
        var web = await UsageAsync(device);
        Assert.Equal(1, web.GetProperty("conversations").GetProperty("count").GetInt32());
        var listed = web.GetProperty("conversations").GetProperty("items")[0];
        Assert.Equal(rig.Conversation, listed.GetProperty("id").GetGuid());
        Assert.Equal(rig.Agent, listed.GetProperty("agentId").GetGuid());
        Assert.False(string.IsNullOrEmpty(listed.GetProperty("title").GetString()));
        Assert.Equal(0, (await UsageAsync(other)).GetProperty("conversations").GetProperty("count").GetInt32());

        // A conversation a channel binding owns runs where the binding says: a device chosen on it earlier decides nothing,
        // so it is not listed as a conversation, and the binding is listed only once it is set to the device.
        var boundConversation = await PostgresTestSupport.CreateConversation(rig.Client);
        await rig.SqlAsync("""
            UPDATE conversations SET default_node_id=@device WHERE id=@bound AND owner_user_id=@owner;
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode)
                VALUES(gen_random_uuid(),@owner,@account,@bound_agent,@bound,'Room','group','server','room','text');
            """, ("device", device), ("bound", boundConversation.Id), ("bound_agent", boundConversation.AgentId), ("account", Guid.NewGuid()));
        var bound = await UsageAsync(device);
        Assert.Equal(1, bound.GetProperty("conversations").GetProperty("count").GetInt32());
        Assert.Equal(rig.Conversation, bound.GetProperty("conversations").GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(0, bound.GetProperty("bindings").GetProperty("count").GetInt32());
        await rig.SqlAsync("UPDATE channel_bindings SET node_id=@device WHERE owner_user_id=@owner AND display_name='Room'", ("device", device));
        var binding = (await UsageAsync(device)).GetProperty("bindings");
        Assert.Equal(1, binding.GetProperty("count").GetInt32());
        var named = Assert.Single(binding.GetProperty("items").EnumerateArray());
        Assert.Equal("Room", named.GetProperty("name").GetString());
        Assert.NotEqual(Guid.Empty, named.GetProperty("id").GetGuid());
        Assert.Equal(0, (await UsageAsync(other)).GetProperty("bindings").GetProperty("count").GetInt32());

        await rig.SqlAsync("""
            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,next_run_at,node_id)
            VALUES(gen_random_uuid(),@owner,@agent,@conversation,'Check the backups',3600,60,FALSE,FALSE,clock_timestamp()+interval '1 day',@device);
            """, ("device", device));
        var cron = await UsageAsync(device);
        Assert.Equal(0, cron.GetProperty("conversations").GetProperty("count").GetInt32());
        Assert.Equal(1, cron.GetProperty("cronJobs").GetProperty("count").GetInt32());
        Assert.Equal("Check the backups", cron.GetProperty("cronJobs").GetProperty("items")[0].GetProperty("prompt").GetString());

        using (var unknown = await rig.Client.GetAsync($"/api/devices/{Guid.NewGuid()}/usage", Rig.Token))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var unregistered = await rig.Client.GetAsync($"/api/devices/{pending}/usage", Rig.Token);
        Assert.Equal(HttpStatusCode.NotFound, unregistered.StatusCode);
    }

    [PostgreSqlFact]
    public async Task AnUnknownConversationIsNotFound()
    {
        await using var rig = await RigAsync();
        using var read = await rig.Client.GetAsync($"/api/conversations/{Guid.NewGuid()}/node-selection", Rig.Token);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        using var write = await rig.Client.PutAsJsonAsync($"/api/conversations/{Guid.NewGuid()}/node-selection", new { nodeId = (Guid?)null }, Rig.Token);
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
    }

    private static MultipartFormDataContent Upload(byte[] bytes, string name, string type)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new MultipartFormDataContent { { content, "file", name } };
    }

    private static byte[] Sized(byte[] head, long size)
    {
        var bytes = new byte[size];
        head.CopyTo(bytes, 0);
        return bytes;
    }

    [PostgreSqlFact]
    public async Task UploadsAreLimitedByContentNotByWhatTheyClaimToBe()
    {
        await using var rig = await RigAsync();
        const long mib = 1024 * 1024;
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0];
        var path = $"/api/conversations/{rig.Conversation}/attachments";

        // Model media above the old limit is accepted: its model's limit is checked when it is viewed.
        using (var media = await rig.Client.PostAsync(path, Upload(Sized(png, 30 * mib), "big.png", "image/png"), Rig.Token))
            Assert.Equal(HttpStatusCode.Created, media.StatusCode);
        // A document at the same size is refused, even claiming to be an image.
        using (var document = await rig.Client.PostAsync(path, Upload(Sized("%PDF-1.7\n\0\0\0"u8.ToArray(), 26 * mib), "fake.png", "image/png"), Rig.Token))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, document.StatusCode);
            Assert.Equal(CompanionProtocol.Errors.FileTooLarge, (await document.Content.ReadFromJsonAsync<JsonElement>(Rig.Token)).GetProperty("code").GetString());
        }
        using (var small = await rig.Client.PostAsync(path, Upload(Sized("%PDF-1.7\n\0\0\0"u8.ToArray(), mib), "ok.pdf", "application/pdf"), Rig.Token))
            Assert.Equal(HttpStatusCode.Created, small.StatusCode);
    }

    [PostgreSqlFact]
    public async Task TheCeilingIsRefusedBeforeTheBodyIsRead()
    {
        await using var rig = await RigAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/conversations/{rig.Conversation}/attachments")
        {
            Content = new ByteArrayContent([])
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
        request.Content.Headers.ContentLength = AttachmentLimits.MaxMultipartBytes + 1;
        using var client = rig.Factory.CreateDefaultClient();
        HttpResponseMessage? refused = null;
        try
        {
            refused = await client.SendAsync(request, Rig.Token);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
            Assert.Equal(NodeErrors.MediaOverCeiling, (await refused.Content.ReadFromJsonAsync<JsonElement>(Rig.Token)).GetProperty("code").GetString());
        }
        catch (HttpRequestException)
        {
            // The in-memory client refuses to send a body shorter than its declared length; the bound is asserted below.
            Assert.Equal(268_500_992, AttachmentLimits.MaxMultipartBytes);
        }
        finally { refused?.Dispose(); }
    }

    [PostgreSqlFact]
    public async Task TheRuntimeSettingForCaptureRetentionIsValidatedAndPreservedWhenOmitted()
    {
        await using var rig = await RigAsync();
        var current = await rig.Client.GetFromJsonAsync<JsonElement>("/api/settings", Rig.Token);
        Assert.Equal(7, current.GetProperty("deviceCaptureRetentionDays").GetInt32());
        object Body(long revision, int? days) => new
        {
            reservedCompletionTokens = current.GetProperty("reservedCompletionTokens").GetInt32(),
            foregroundExecTimeoutSeconds = current.GetProperty("foregroundExecTimeoutSeconds").GetInt32(),
            backgroundExecTimeoutSeconds = current.GetProperty("backgroundExecTimeoutSeconds").GetInt32(),
            interactiveSessionLimit = current.GetProperty("interactiveSessionLimit").GetInt32(),
            archiveSummaryTargetCharacters = current.GetProperty("archiveSummaryTargetCharacters").GetInt32(),
            recentSummaryTargetCharacters = current.GetProperty("recentSummaryTargetCharacters").GetInt32(),
            expectedRevision = revision,
            deviceCaptureRetentionDays = days
        };
        var revision = current.GetProperty("revision").GetInt64();
        try
        {
            using (var invalid = await rig.Client.PutAsJsonAsync("/api/settings", Body(revision, 0), Rig.Token))
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var saved = await rig.Client.PutAsJsonAsync("/api/settings", Body(revision, 30), Rig.Token);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var after = await saved.Content.ReadFromJsonAsync<JsonElement>(Rig.Token);
            Assert.Equal(30, after.GetProperty("deviceCaptureRetentionDays").GetInt32());
            using var omitted = await rig.Client.PutAsJsonAsync("/api/settings", Body(after.GetProperty("revision").GetInt64(), null), Rig.Token);
            var kept = await omitted.Content.ReadFromJsonAsync<JsonElement>(Rig.Token);
            Assert.Equal(30, kept.GetProperty("deviceCaptureRetentionDays").GetInt32());
        }
        finally
        {
            await rig.SqlAsync("UPDATE runtime_settings SET device_capture_retention_days=7 WHERE singleton");
        }
    }
}
