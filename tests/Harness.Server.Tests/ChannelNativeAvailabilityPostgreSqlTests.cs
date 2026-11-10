using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private static async Task ApplyFullVisibilityForFixtureAsync(string cs, Guid owner, Guid account,
        string? thread, bool available, string? reason, DateTime observedAt)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ChannelNativeAvailability.ApplyCompleteBindingObservationAsync(connection, transaction, owner, account,
            "server", "channel", thread, available, reason, observedAt, CancellationToken.None);
        await transaction.CommitAsync();
    }

    // Raw profile changes in geometry/dispatch fixtures must explicitly supply
    // the new resolved-target evidence, just as the management mutation does.
    private static async Task ResetResolvedTargetsForFixtureAsync(string cs, Guid owner, Guid account)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var bindings = new List<Guid>();
        await using (var select = new NpgsqlCommand("SELECT id FROM channel_bindings WHERE owner_user_id=@owner AND account_id=@account ORDER BY id FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue("owner", owner);
            select.Parameters.AddWithValue("account", account);
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync()) bindings.Add(reader.GetGuid(0));
        }
        foreach (var binding in bindings)
            await ChannelNativeAvailability.ResetForBindingMutationAsync(connection, transaction, owner, binding,
                nativeTargetChanged: true, requiresFixedThreadProof: false, CancellationToken.None);
        await transaction.CommitAsync();
    }

    private sealed class NativeFixture(string cs, IConfiguration configuration, CurrentUser owner,
        DatabaseApplicationFactory factory, Guid agent, Guid conversation, Guid account, Guid binding, string channelType,
        string workspaceRoot) : IAsyncDisposable
    {
        internal string ConnectionString { get; } = cs;
        internal IConfiguration Configuration { get; } = configuration;
        internal CurrentUser Owner { get; } = owner;
        internal DatabaseApplicationFactory Factory { get; } = factory;
        internal Guid Binding { get; } = binding;
        internal Guid Account { get; } = account;
        internal Guid Agent { get; } = agent;
        internal Guid Conversation { get; } = conversation;
        internal ChannelAccountContext AccountContext => new(Account, Owner.Id, channelType, JsonSerializer.SerializeToElement(new { }));
        internal object BindingInput(Guid nextAgent, long revision) => new
        {
            accountId = Account,
            agentId = nextAgent,
            displayName = "Display only",
            conversationKind = "group",
            nativeScopeId = "server",
            nativeConversationId = "channel",
            nativeThreadId = (string?)null,
            routingMode = "single",
            channelMode = "text",
            enabled = true,
            expectedRevision = revision,
            allowedUsers = new[] { new { nativeUserId = "allowed", displayName = "Allowed", enabled = true } }
        };

        internal static async Task<NativeFixture> CreateAsync(string routing = "single", IChannelPlugin? plugin = null, string? ownConnectionString = null)
        {
            var cs = ownConnectionString ?? PostgreSqlFactAttribute.ConnectionString!;
            var config = PostgresTestSupport.Configuration(cs, "native-facts-" + Guid.NewGuid().ToString("N"), "Native facts");
            var owner = await TestDatabase.InitializeAsync(config);
            var workspaceRoot = Path.Combine(Path.GetTempPath(), "harness-owned-native-facts-" + Guid.NewGuid().ToString("N"));
            var factory = new DatabaseApplicationFactory(cs, owner, workspaceRoot, configureServices: services =>
            { if (plugin is not null) services.AddSingleton<IChannelPlugin>(plugin); });
            try
            {
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                var binding = Guid.NewGuid();
                var channelType = plugin?.Descriptor.Type ?? CloakChannelAdapter.Type;
                await InsertRoutingAsync(cs, owner.Id, account, binding, conversation.AgentId, conversation.Id, channelType, routingMode: routing);
                return new(cs, config, owner, factory, conversation.AgentId, conversation.Id, account, binding, channelType, workspaceRoot);
            }
            catch { await factory.DisposeAsync(); await PostgresTestSupport.DeleteUsers(cs, owner.Id); throw; }
        }

        internal Task<bool> AvailableAsync() => ScalarAsync<bool>("SELECT native_available FROM channel_bindings WHERE id=@binding");
        internal Task<string> ReasonAsync() => ScalarAsync<string>("SELECT native_availability_reason FROM channel_bindings WHERE id=@binding");
        internal async Task PermissionAsync(bool granted, DateTime at) =>
            await ChannelNativeAvailability.ApplyScopePermissionObservationAsync(ConnectionString, Account, "server", granted, at, CancellationToken.None);
        internal Task FullAsync(bool available, string? reason, DateTime at, string? thread = null) =>
            ApplyFullVisibilityForFixtureAsync(ConnectionString, Owner.Id, Account, thread, available, reason, at);
        internal async Task TopologyAsync(string kind, DateTime at, string? thread = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await ChannelNativeAvailability.ApplyTopologyAsync(connection, transaction, Owner.Id, Account,
                new(Guid.NewGuid().ToString("N"), kind, "server", kind.StartsWith("scope_", StringComparison.Ordinal) ? null : "channel", thread, null, at), CancellationToken.None);
            await transaction.CommitAsync();
        }
        internal async Task ExecAsync(string sql, params (string Name, object Value)[] extra)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            Add(command, extra);
            await command.ExecuteNonQueryAsync();
        }
        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] extra)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            Add(command, extra);
            return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Missing owned native fixture row."));
        }
        private void Add(NpgsqlCommand command, (string Name, object Value)[] extra)
        {
            command.Parameters.AddWithValue("owner", Owner.Id);
            command.Parameters.AddWithValue("account", Account);
            command.Parameters.AddWithValue("binding", Binding);
            command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("conversation", Conversation);
            foreach (var parameter in extra) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id);
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelNativeAvailabilityPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task IndependentScopeAndParentOutagesRequireBothRecoveries(bool parentFirst)
        {
            await using var fixture = await NativeFixture.CreateAsync();
            var at = DateTime.UtcNow.AddHours(1);
            await fixture.TopologyAsync(parentFirst ? "conversation_unavailable" : "scope_unavailable", at);
            await fixture.TopologyAsync(parentFirst ? "scope_unavailable" : "conversation_unavailable", at.AddSeconds(1));
            await fixture.TopologyAsync("conversation_available", at.AddSeconds(2));
            Assert.False(await fixture.AvailableAsync());
            Assert.Equal("scope_unavailable", await fixture.ReasonAsync());
            Assert.True(await fixture.ScalarAsync<bool>("SELECT native_conversation_available IS TRUE AND native_scope_available IS FALSE FROM channel_bindings WHERE id=@binding"));
            await fixture.TopologyAsync("scope_available", at.AddSeconds(3));
            Assert.True(await fixture.AvailableAsync());
            await fixture.TopologyAsync("scope_unavailable", at.AddSeconds(3));
            await fixture.TopologyAsync("conversation_unavailable", at.AddSeconds(1));
            Assert.True(await fixture.AvailableAsync());
        }

        [PostgreSqlFact]
        public async Task ScopePermissionProjectionSeesFirstAndUpdatedFactsWithoutMetadataGrantInference()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            await using var fixture = await NativeFixture.CreateAsync(ownConnectionString: schema.ConnectionString);
            var at = DateTime.UtcNow.AddHours(1);
            await fixture.PermissionAsync(false, at);
            Assert.False(await fixture.AvailableAsync()); // AFTER INSERT sees the newly written scope fact.
            Assert.Equal("view_permission_missing", await fixture.ReasonAsync());
            await fixture.FullAsync(false, "conversation_type_mismatch", at.AddSeconds(1));
            await fixture.FullAsync(true, null, at.AddSeconds(2));
            Assert.False(await fixture.AvailableAsync());
            Assert.True(await fixture.ScalarAsync<bool>("SELECT native_type_matches IS TRUE FROM channel_bindings WHERE id=@binding"));
            await fixture.PermissionAsync(true, at.AddSeconds(3));
            Assert.True(await fixture.AvailableAsync());
            await fixture.PermissionAsync(false, at.AddSeconds(4));
            Assert.False(await fixture.AvailableAsync()); // AFTER UPDATE sees the new denial, not old grant.
            await fixture.PermissionAsync(true, at.AddSeconds(3));
            Assert.False(await fixture.AvailableAsync());
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.False(await fixture.AvailableAsync());
            Assert.True(await fixture.ScalarAsync<bool>("SELECT NOT view_text AND observed_at=@at FROM channel_native_scope_permissions WHERE account_id=@account AND native_scope_id='server'", ("at", at.AddSeconds(4))));
        }

        [PostgreSqlFact]
        public async Task ScopeDenialBeforeNewBindingAndSameScopeResetRemainsAuthoritative()
        {
            await using var fixture = await NativeFixture.CreateAsync();
            var at = DateTime.UtcNow.AddHours(1);
            await fixture.PermissionAsync(false, at);
            await fixture.ExecAsync("DELETE FROM channel_bindings WHERE id=@binding");
            Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_native_scope_permissions WHERE account_id=@account"));
            await fixture.ExecAsync("""
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                    conversation_kind,native_scope_id,native_conversation_id)
                VALUES(@binding,@owner,@account,@agent,@conversation,'New target','group','server','new-parent');
                """);
            Assert.False(await fixture.AvailableAsync());
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await ChannelNativeAvailability.ResetForBindingMutationAsync(connection, transaction,
                    fixture.Owner.Id, fixture.Binding, true, true, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.False(await fixture.AvailableAsync());
            await fixture.PermissionAsync(true, at.AddSeconds(1));
            Assert.True(await fixture.AvailableAsync());
        }

        [PostgreSqlFact]
        public async Task ChildNegativeBeforeMappingSurvivesParentSnapshotsAndStaleOrMissingTimeReceipts()
        {
            await using var fixture = await NativeFixture.CreateAsync(routing: "subconversation");
            var at = DateTime.UtcNow.AddHours(1);
            await fixture.TopologyAsync("subconversation_unavailable", at, "post");
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_binding_subconversations WHERE binding_id=@binding"));
            await fixture.FullAsync(true, null, at.AddSeconds(1)); // Forum parent does not certify every child.
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            var router = fixture.Factory.Services.GetRequiredService<ChannelSubconversationRouter>();
            await AgeRoutesAsync(fixture.ConnectionString, fixture.Account);
            foreach (var timestamp in new DateTime?[] { null, at.AddSeconds(-1), at })
            {
                await inbox.ReceiveAsync(fixture.AccountContext, Envelope(Guid.NewGuid().ToString("N"), "allowed", "message") with
                { Address = new("server", "channel", "post"), OccurredAt = timestamp }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(ChannelRoutePreparationStatus.NativeUnavailable, (await router.EnsureAsync(receipt, CancellationToken.None)).Status);
                await inbox.FinishAsync(receipt, "ignored", "test_observed_negative", null, CancellationToken.None);
            }
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_binding_subconversations WHERE binding_id=@binding"));
            await inbox.ReceiveAsync(fixture.AccountContext, Envelope("fresh-child", "allowed", "message") with
            { Address = new("server", "channel", "post"), OccurredAt = at.AddSeconds(2) }, CancellationToken.None);
            var fresh = Require(await inbox.ClaimAsync(CancellationToken.None));
            Assert.Equal(ChannelRoutePreparationStatus.Ready, (await router.EnsureAsync(fresh, CancellationToken.None)).Status);
            Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_binding_subconversations WHERE binding_id=@binding AND native_available"));
            await fixture.TopologyAsync("subconversation_unavailable", at.AddSeconds(3), "post");
            Assert.False(await fixture.ScalarAsync<bool>("SELECT native_available FROM channel_binding_subconversations WHERE binding_id=@binding"));
            await fixture.FullAsync(true, null, at.AddSeconds(4));
            Assert.False(await fixture.ScalarAsync<bool>("SELECT native_available FROM channel_binding_subconversations WHERE binding_id=@binding"));
        }

        [PostgreSqlFact]
        public async Task UnknownFixedThreadProofRequeuesAuthorizedMessageAndCompleteProofReleasesIt()
        {
            await using var fixture = await NativeFixture.CreateAsync();
            await fixture.ExecAsync("UPDATE channel_bindings SET native_thread_id='thread' WHERE id=@binding");
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await ChannelNativeAvailability.ResetForBindingMutationAsync(connection, transaction,
                    fixture.Owner.Id, fixture.Binding, true, true, CancellationToken.None);
                await transaction.CommitAsync();
            }
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            await inbox.ReceiveAsync(fixture.AccountContext, Envelope("pending-proof", "allowed", "keep this exact text") with
            { Address = new("server", "channel", "thread") }, CancellationToken.None);
            var pending = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(fixture.Factory, inbox).ProcessAsync(pending, CancellationToken.None);
            Assert.Equal("received", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", pending.Id)));
            Assert.Equal("native_visibility_pending", await fixture.ScalarAsync<string>("SELECT disposition FROM channel_inbound_events WHERE id=@source", ("source", pending.Id)));
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM runs WHERE channel_origin_event_id=@source", ("source", pending.Id)));
            await fixture.FullAsync(true, null, DateTime.UtcNow.AddHours(1), "thread");
            await fixture.ExecAsync("UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@source", ("source", pending.Id));
            var ready = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(fixture.Factory, inbox).ProcessAsync(ready, CancellationToken.None);
            Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", pending.Id)));
            Assert.Equal("keep this exact text", await fixture.ScalarAsync<string>("SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.channel_origin_event_id=@source AND m.role='user'", ("source", pending.Id)));
        }

        [PostgreSqlFact]
        public async Task ProjectionIsReadOnlyAndExactChildFactsRetireOnlyWithChangedNativeTarget()
        {
            await using var fixture = await NativeFixture.CreateAsync(routing: "subconversation");
            var at = DateTime.UtcNow.AddHours(1);
            await fixture.TopologyAsync("subconversation_unavailable", at, "post");
            var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecAsync(
                "UPDATE channel_bindings SET native_available=FALSE,native_availability_reason='fake' WHERE id=@binding"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            await fixture.ExecAsync("UPDATE channel_bindings SET display_name='Display only' WHERE id=@binding");
            Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_native_child_facts WHERE binding_id=@binding"));
            await fixture.ExecAsync("UPDATE channel_bindings SET native_conversation_id='different-parent' WHERE id=@binding");
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_native_child_facts WHERE binding_id=@binding"));
            Assert.False(await fixture.AvailableAsync());
            await fixture.ExecAsync("DELETE FROM channel_bindings WHERE id=@binding");
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM channel_native_child_facts WHERE owner_user_id=@owner"));
        }

        [PostgreSqlFact]
        public async Task HeldNativeDownloadBlocksReassignmentWithoutBlockingDisplayOnlyEdit()
        {
            var plugin = new AttachmentPlugin("owned staged copy"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            using var client = fixture.Factory.CreateClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var secondAgentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "New route agent", systemPrompt = "" }, deadline.Token);
            Assert.Equal(HttpStatusCode.Created, secondAgentResponse.StatusCode);
            var secondAgent = (await secondAgentResponse.Content.ReadFromJsonAsync<AgentResponse>(deadline.Token))!.Id;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.BeforeDownload = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); };
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            await inbox.ReceiveAsync(fixture.AccountContext, Envelope("guard-preparation", "allowed", "inspect owned file") with
            { Attachments = [new("file", "file.txt", "file", "text/plain", null, new("server", "channel", null))] }, deadline.Token);
            var receipt = Require(await inbox.ClaimAsync(deadline.Token));
            var ingress = new ChannelAttachmentIngressService(fixture.Factory.Services.GetRequiredService<IConfiguration>(),
                fixture.Factory.Services, new ChannelAdapterCatalog([plugin]));
            var operation = CreateInboxWorker(fixture.Factory, inbox, ingress).ProcessAsync(receipt, deadline.Token);
            try
            {
                await entered.Task.WaitAsync(deadline.Token);
                using var reassign = await client.PutAsJsonAsync($"/api/channel-bindings/{fixture.Binding}", fixture.BindingInput(secondAgent, 0), deadline.Token);
                Assert.Equal(HttpStatusCode.Conflict, reassign.StatusCode);
                Assert.Equal(fixture.Agent, await fixture.ScalarAsync<Guid>("SELECT agent_id FROM channel_bindings WHERE id=@binding"));
                using var display = await client.PutAsJsonAsync($"/api/channel-bindings/{fixture.Binding}", fixture.BindingInput(fixture.Agent, 0), deadline.Token);
                Assert.Equal(HttpStatusCode.OK, display.StatusCode);
                release.TrySetResult();
                await operation;
                Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", receipt.Id)));
                Assert.True(await fixture.ScalarAsync<bool>("SELECT bool_and(agent_id=@agent AND conversation_id=@conversation AND message_id IS NOT NULL) FROM message_attachments WHERE source_channel_event_id=@source", ("source", receipt.Id)));
            }
            finally { release.TrySetResult(); await operation; }
        }

        [PostgreSqlFact]
        public async Task UnpreparedPendingTextDoesNotPreventIdleRouteRepairOrFreshReresolution()
        {
            await using var fixture = await NativeFixture.CreateAsync(plugin: new AttachmentPlugin([]));
            using var client = fixture.Factory.CreateClient();
            using var secondAgentResponse = await client.PostAsJsonAsync("/api/agents", new { name = "Fresh pending agent", systemPrompt = "" });
            Assert.Equal(HttpStatusCode.Created, secondAgentResponse.StatusCode);
            var secondAgent = (await secondAgentResponse.Content.ReadFromJsonAsync<AgentResponse>())!.Id;
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            await inbox.ReceiveAsync(fixture.AccountContext, Envelope("unprepared", "allowed", "resolve this exact text freshly"), CancellationToken.None);
            // An unavailable/unknown route can be repaired without waiting forever
            // for unprepared queued text to establish a proof it cannot retrieve.
            await fixture.ExecAsync("UPDATE channel_bindings SET native_scope_available=NULL,native_conversation_available=NULL WHERE id=@binding");
            using var reassign = await client.PutAsJsonAsync($"/api/channel-bindings/{fixture.Binding}", fixture.BindingInput(secondAgent, 0));
            Assert.Equal(HttpStatusCode.OK, reassign.StatusCode);
            Assert.False(await fixture.AvailableAsync()); // Agent reassignment is not a visibility certificate.
            await fixture.FullAsync(true, null, DateTime.UtcNow.AddHours(1));
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(fixture.Factory, inbox).ProcessAsync(receipt, CancellationToken.None);
            Assert.Equal(secondAgent, await fixture.ScalarAsync<Guid>("SELECT c.agent_id FROM runs r JOIN conversations c ON c.id=r.conversation_id AND c.owner_user_id=r.owner_user_id WHERE r.channel_origin_event_id=@source", ("source", receipt.Id)));
            Assert.Equal("resolve this exact text freshly", await fixture.ScalarAsync<string>("SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.channel_origin_event_id=@source AND m.role='user'", ("source", receipt.Id)));
        }

        [PostgreSqlFact]
        public async Task ReceivedSourceWithCurrentStagedCopyRetainsItsRouteUntilCanonicalAdmission()
        {
            var plugin = new AttachmentPlugin("queued owned copy"u8.ToArray());
            await using var fixture = await NativeFixture.CreateAsync(plugin: plugin);
            using var client = fixture.Factory.CreateClient();
            using var response = await client.PostAsJsonAsync("/api/agents", new { name = "Not the staged owner", systemPrompt = "" });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var otherAgent = (await response.Content.ReadFromJsonAsync<AgentResponse>())!.Id;
            var inbox = fixture.Factory.Services.GetRequiredService<ChannelInboxStore>();
            await inbox.ReceiveAsync(fixture.AccountContext, Envelope("queued-copy", "allowed", "preserve this attachment") with
            { Attachments = [new("file", "file.txt", "file", "text/plain", null, new("server", "channel", null))] }, CancellationToken.None);
            var original = Require(await inbox.ClaimAsync(CancellationToken.None));
            var ingress = new ChannelAttachmentIngressService(fixture.Factory.Services.GetRequiredService<IConfiguration>(),
                fixture.Factory.Services, new ChannelAdapterCatalog([plugin]));
            var staged = await ingress.StageAsync(original, fixture.Conversation, fixture.Agent, CancellationToken.None);
            var attachment = Assert.Single(staged.Ids);
            await inbox.RequeueAsync(original, TimeSpan.Zero, "test_owned_preparation", CancellationToken.None);
            Assert.Equal("received", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", original.Id)));
            using var reassign = await client.PutAsJsonAsync($"/api/channel-bindings/{fixture.Binding}", fixture.BindingInput(otherAgent, 0));
            Assert.Equal(HttpStatusCode.Conflict, reassign.StatusCode);
            Assert.True(await fixture.ScalarAsync<bool>("SELECT agent_id=@agent AND conversation_id=@conversation AND message_id IS NULL FROM message_attachments WHERE id=@copy", ("copy", attachment)));
            using var display = await client.PutAsJsonAsync($"/api/channel-bindings/{fixture.Binding}", fixture.BindingInput(fixture.Agent, 0));
            Assert.Equal(HttpStatusCode.OK, display.StatusCode);
            var current = Require(await inbox.ClaimAsync(CancellationToken.None));
            await CreateInboxWorker(fixture.Factory, inbox, ingress).ProcessAsync(current, CancellationToken.None);
            Assert.Equal("admitted", await fixture.ScalarAsync<string>("SELECT status FROM channel_inbound_events WHERE id=@source", ("source", original.Id)));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT agent_id=@agent AND conversation_id=@conversation AND message_id IS NOT NULL FROM message_attachments WHERE id=@copy", ("copy", attachment)));
            Assert.Equal(1, plugin.DownloadCount);
        }
    }
}
