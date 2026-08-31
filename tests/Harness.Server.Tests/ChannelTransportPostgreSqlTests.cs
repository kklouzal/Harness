using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelTransportPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task TypingTracksOnlyAuthorizedActiveChannelTurns()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-typing-{Guid.NewGuid():N}", "Channel Typing"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                conversation.AgentId, conversation.Id, RecordingTypingPlugin.Type);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var inboxWorker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var recorder = new RecordingTypingPlugin();
            var typingWorker = new ChannelTypingWorker(
                factory.Services.GetRequiredService<IConfiguration>(),
                new ChannelAdapterCatalog([recorder]),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelTypingWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, RecordingTypingPlugin.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));

            await inbox.ReceiveAsync(account, Envelope("denied", "stranger", "private"),
                CancellationToken.None);
            await inboxWorker.ProcessAsync(
                Require(await inbox.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            await typingWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Empty(recorder.Updates);

            await inbox.ReceiveAsync(account, Envelope("allowed", "allowed", "work"),
                CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await inboxWorker.ProcessAsync(receipt, CancellationToken.None);
            var runId = await ScalarAsync<Guid>(connectionString,
                "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);

            await typingWorker.ReconcileOnceAsync(CancellationToken.None);
            await typingWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal([true, true], recorder.Updates.Select(update => update.IsTyping));
            Assert.All(recorder.Updates, update =>
            {
                Assert.Equal(receipt.Id, update.Indicator.Id);
                Assert.Equal("server", update.Indicator.Address.ScopeId);
                Assert.Equal("channel", update.Indicator.Address.ConversationId);
                Assert.Equal("group", update.Indicator.NativeGroupId);
            });

            await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id,
                "done");
            await typingWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal([true, true, false],
                recorder.Updates.Select(update => update.IsTyping));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task IngressAdmissionSerializationProjectionAndDeliveryAreDurable()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-transport-{Guid.NewGuid():N}", "Channel Transport"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            var bindingId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                conversation.AgentId, conversation.Id);

            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
            var wake = factory.Services.GetRequiredService<ChannelTransportWakeSignal>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                wake,
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            var first = Envelope("m1", "allowed", "first message");

            await inbox.ReceiveAsync(account, first, CancellationToken.None);
            await inbox.ReceiveAsync(account, first, CancellationToken.None);
            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM channel_inbound_events WHERE account_id=@id",
                accountId));
            var firstReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(firstReceipt, CancellationToken.None);
            var firstRun = await ScalarAsync<Guid>(connectionString,
                "SELECT run_id FROM channel_inbound_events WHERE id=@id", firstReceipt.Id);
            Assert.Equal("first message", await ScalarAsync<string>(connectionString,
                "SELECT content FROM messages WHERE run_id=@id AND role='user'", firstRun));

            var second = Envelope("m2", "allowed", "second message");
            await inbox.ReceiveAsync(account, second, CancellationToken.None);
            var secondReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(secondReceipt, CancellationToken.None);
            Assert.Equal("received", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", secondReceipt.Id));
            Assert.Equal("waiting_for_active_run", await ScalarAsync<string>(connectionString,
                "SELECT disposition FROM channel_inbound_events WHERE id=@id", secondReceipt.Id));

            await CompleteRunAsync(connectionString, firstRun, owner.Id, conversation.Id,
                "first response");
            await outbox.ProjectTerminalRunsAsync(CancellationToken.None);
            var delivery = Require(await outbox.ClaimAsync(CancellationToken.None));
            Assert.Equal(CloakChannelAdapter.Type, delivery.ChannelType);
            Assert.Equal("first response", delivery.Delivery.Content);
            Assert.Equal("server", delivery.Delivery.Address.ScopeId);
            Assert.Equal("channel", delivery.Delivery.Address.ConversationId);
            Assert.Null(delivery.Delivery.TargetUserId);
            await outbox.CompleteAsync(delivery,
                new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
            Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_outbox WHERE id=@id", delivery.Id));
            Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                delivery.Id));
            await outbox.ApplyRejectionAsync(account, delivery.Id, -9,
                "Cloak rejected the send.", "best_effort", CancellationToken.None);
            Assert.Equal("rejected", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_outbox WHERE id=@id", delivery.Id));
            Assert.Equal("rejected", await ScalarAsync<string>(connectionString,
                "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                delivery.Id));

            await ExecuteAsync(connectionString,
                "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id",
                secondReceipt.Id);
            var reclaimed = Require(await inbox.ClaimAsync(CancellationToken.None));
            Assert.Equal(secondReceipt.Id, reclaimed.Id);
            await worker.ProcessAsync(reclaimed, CancellationToken.None);
            Assert.Equal("admitted", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", secondReceipt.Id));

            var denied = Envelope("m3", "stranger", "not allowed");
            await inbox.ReceiveAsync(account, denied, CancellationToken.None);
            var deniedReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(deniedReceipt, CancellationToken.None);
            Assert.Equal("ignored", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", deniedReceipt.Id));
            Assert.True(await IsNullAsync(connectionString,
                "SELECT content FROM channel_inbound_events WHERE id=@id", deniedReceipt.Id));
            Assert.Equal(2, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));

            await outbox.EnqueueResponseAsync(deniedReceipt.Id,
                "early rejection race probe", CancellationToken.None);
            var racedDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
            await outbox.ApplyRejectionAsync(account, racedDelivery.Id, -9,
                "Cloak rejected the send.", "best_effort", CancellationToken.None);
            await outbox.CompleteAsync(racedDelivery,
                new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
            Assert.Equal("rejected", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_outbox WHERE id=@id", racedDelivery.Id));
            Assert.Equal("rejected", await ScalarAsync<string>(connectionString,
                "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                racedDelivery.Id));

            await outbox.EnqueueResponseAsync(secondReceipt.Id,
                "lease recovery probe", CancellationToken.None);
            var interruptedDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
            await ExecuteAsync(connectionString,
                "UPDATE channel_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE id=@id",
                interruptedDelivery.Id);
            Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
            Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_outbox WHERE id=@id", interruptedDelivery.Id));
            Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                interruptedDelivery.Id));

            var noAuthAccountId = Guid.NewGuid();
            await ExecuteAsync(connectionString, """
                INSERT INTO channel_accounts (
                    id, owner_user_id, name, type, configuration,
                    authentication_state, enabled)
                VALUES (@id, @owner, 'No-auth adapter', 'no-auth-test', '{}'::jsonb,
                        'not_required', TRUE);
                """, noAuthAccountId, owner.Id);
            var noAuthAccount = new ChannelAccountContext(
                noAuthAccountId, owner.Id, "no-auth-test",
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            await inbox.ReceiveAsync(noAuthAccount, new(
                "message:unscoped", "message", "group", new(null, "room", null),
                "user", null, "unscoped", null, "hello", DateTime.UtcNow),
                CancellationToken.None);
            var noAuthEventId = await ScalarAsync<Guid>(connectionString,
                "SELECT id FROM channel_inbound_events WHERE account_id=@id", noAuthAccountId);
            await outbox.EnqueueResponseAsync(noAuthEventId,
                "provider-neutral response", CancellationToken.None);
            var noAuthDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
            Assert.Equal(noAuthAccountId, noAuthDelivery.AccountId);
            Assert.Null(noAuthDelivery.Delivery.Address.ScopeId);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ChannelNewCommandRotatesWithoutDeletingAndQueuesAConfirmation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-new-{Guid.NewGuid():N}", "Channel New"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            var bindingId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                conversation.AgentId, conversation.Id);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            var command = Envelope("new-1", "allowed", null) with
            {
                Kind = "start_fresh"
            };
            await inbox.ReceiveAsync(account, command, CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(receipt, CancellationToken.None);

            var nextConversation = await ScalarAsync<Guid>(connectionString,
                "SELECT conversation_id FROM channel_bindings WHERE id=@id", bindingId);
            Assert.NotEqual(conversation.Id, nextConversation);
            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM conversations WHERE id=@id", conversation.Id));
            Assert.Equal("admitted", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", receipt.Id));
            var confirmation = Require(await outbox.ClaimAsync(CancellationToken.None));
            Assert.Equal("Started a fresh Harness conversation.",
                confirmation.Delivery.Content);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static ChannelInboundEnvelope Envelope(
        string messageId,
        string userId,
        string? content) => new(
            $"message:{messageId}", "message", "group",
            new("server", "channel", null), userId, userId, messageId,
            "group", content, DateTime.UtcNow);

    private static async Task InsertRoutingAsync(
        string connectionString,
        Guid ownerId,
        Guid accountId,
        Guid bindingId,
        Guid agentId,
        Guid conversationId,
        string accountType = CloakChannelAdapter.Type)
    {
        const string sql = """
            INSERT INTO channel_accounts (
                id, owner_user_id, name, type, configuration,
                authentication_state, authentication_display_name, enabled)
            VALUES (@account, @owner, 'Channel test', @type, '{}'::jsonb,
                    'authenticated', 'test-bot', TRUE);
            INSERT INTO channel_bindings (
                id, owner_user_id, account_id, agent_id, conversation_id,
                display_name, conversation_kind, native_scope_id,
                native_conversation_id, enabled)
            VALUES (@binding, @owner, @account, @agent, @conversation,
                    'Cloak channel', 'group', 'server', 'channel', TRUE);
            INSERT INTO channel_allowed_users (
                id, owner_user_id, binding_id, native_user_id, display_name, enabled)
            VALUES (gen_random_uuid(), @owner, @binding, 'allowed', 'Allowed', TRUE);
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("type", accountType);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CompleteRunAsync(
        string connectionString,
        Guid runId,
        Guid ownerId,
        Guid conversationId,
        string content)
    {
        const string sql = """
            UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run;
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 1, 'assistant', @content);
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("content", content);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(
        string connectionString,
        string sql,
        Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(
        string connectionString,
        string sql,
        Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(
        string connectionString,
        string sql,
        Guid id,
        Guid ownerId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> IsNullAsync(
        string connectionString,
        string sql,
        Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync() is DBNull;
    }

    private static T Require<T>(T? value) where T : class
    {
        Assert.NotNull(value);
        return value!;
    }

    private sealed class RecordingTypingPlugin :
        IChannelPlugin,
        IChannelOutboundTextCapability,
        IChannelOutboundGroupMessagesCapability,
        IChannelOutboundTypingIndicatorsCapability
    {
        internal const string Type = "typing-test";
        internal List<(ChannelTypingIndicator Indicator, bool IsTyping)> Updates { get; } = [];

        public ChannelPluginDescriptor Descriptor { get; } = new(
            Type, "Typing test",
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.OutboundGroupMessages |
            ChannelCapabilities.OutboundTypingIndicators,
            []);

        public Task SetTypingAsync(
            ChannelAccountContext account,
            ChannelTypingIndicator indicator,
            bool isTyping,
            CancellationToken cancellationToken)
        {
            Updates.Add((indicator, isTyping));
            return Task.CompletedTask;
        }
    }
}
