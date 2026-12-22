using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    // A send that ignores its cancellation once begun, as one whose confirmation has already arrived does.
    private sealed class CommittedSendPlugin : IChannelPlugin,
        IChannelOutboundTextCapability, IChannelOutboundGroupMessagesCapability, IChannelRuntimeTransport
    {
        internal const string Type = "committed-send";
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ChannelType => Type;
        public ChannelPluginDescriptor Descriptor { get; } = new(Type, "Committed send",
            ChannelCapabilities.OutboundText | ChannelCapabilities.OutboundGroupMessages, []);

        public async Task<ChannelSendResult> SendAsync(Guid accountId, ChannelDelivery delivery, CancellationToken cancellationToken)
        {
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() => stopping.TrySetResult());
            Started.TrySetResult();
            await stopping.Task;
            return new(ChannelSendOutcome.Sent, ExternalMessageId: delivery.Id.ToString("N"));
        }
    }

    private sealed class FailingTurnChanges : IChannelTurnChangeSource
    {
        public string AwaitingSql(string run) => "FALSE";
        public Task<ChannelTurnChanges?> ReadAsync(Guid ownerUserId, Guid runId, bool includeFile, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The changes cannot be read, for testing.");
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelWorkerRecoveryPostgreSqlCases
    {
        private static async Task UntilAsync(Func<Task<bool>> condition, BackgroundService worker, CancellationToken cancellationToken)
        {
            while (!await condition())
            {
                // A worker that ended while hosted would have stopped the server: report its failure, not a timeout.
                if (worker.ExecuteTask is { IsCompleted: true } ended) await ended;
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
            }
        }

        // The row stays claimed while its outcome cannot be written, and the trigger's sequence counts the refused writes: a
        // sequence is not rolled back with them.
        private static async Task RefuseOutcomesAsync(string connectionString, string table, string name, string outcomes) =>
            await ExecuteAsync(connectionString, $"""
                CREATE SEQUENCE {name}_refusals;
                CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
                BEGIN
                    PERFORM nextval('{name}_refusals');
                    RAISE EXCEPTION 'storage is unavailable for testing';
                END $$;
                CREATE TRIGGER {name} BEFORE UPDATE ON {table} FOR EACH ROW
                WHEN (NEW.status IN ({outcomes})) EXECUTE FUNCTION {name}();
                """, Guid.Empty);

        private static async Task<bool> RefusedAsync(string connectionString, string name, int writes) =>
            await ScalarAsync<bool>(connectionString,
                $"SELECT is_called AND last_value >= {writes} FROM {name}_refusals WHERE @id IS NOT NULL", Guid.Empty);

        private static async Task AcceptOutcomesAsync(string connectionString, string table, string name) =>
            await ExecuteAsync(connectionString, $"""
                DROP TRIGGER IF EXISTS {name} ON {table};
                DROP FUNCTION IF EXISTS {name}();
                DROP SEQUENCE IF EXISTS {name}_refusals;
                """, Guid.Empty);

        [PostgreSqlFact]
        public async Task ATopologyEventWhoseFailureCannotBeRecordedLeavesItsWorkerRunning()
        {
            const string trigger = "test_refuse_topology_outcome";
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-topology-outage-{Guid.NewGuid():N}", "Topology outage"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var store = factory.Services.GetRequiredService<ChannelTopologyStore>();
                await store.ReceiveAsync(new(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { })),
                    new("topology:outage", "conversation_unavailable", "server", "channel", null, null, DateTime.UtcNow),
                    CancellationToken.None);
                await RefuseOutcomesAsync(connectionString, "channel_topology_events", trigger, "'applied', 'received', 'failed'");
                var readiness = factory.Services.GetRequiredService<DatabaseInitializationReadiness>();
                readiness.MarkReady();
                using var worker = new ChannelTopologyWorker(store, factory.Services.GetRequiredService<ChannelTopologyWakeSignal>(),
                    readiness, NullLogger<ChannelTopologyWorker>.Instance);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await worker.StartAsync(deadline.Token);
                try
                {
                    // The event's completion, then its return to the queue.
                    await UntilAsync(() => RefusedAsync(connectionString, trigger, 2), worker, deadline.Token);
                    await AcceptOutcomesAsync(connectionString, "channel_topology_events", trigger);
                    // The lease is what recovers the event; the same worker applies it.
                    await ExecuteAsync(connectionString, """
                        UPDATE channel_topology_events SET lease_until=clock_timestamp()-interval '1 second' WHERE account_id=@id
                        """, accountId);
                    await UntilAsync(async () => await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_topology_events WHERE account_id=@id", accountId) == "applied", worker, deadline.Token);
                }
                finally { await worker.StopAsync(CancellationToken.None); }
            }
            finally
            {
                await AcceptOutcomesAsync(connectionString, "channel_topology_events", trigger);
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task AnInboundEventWhoseFailureCannotBeRecordedLeavesItsWorkerRunning()
        {
            const string trigger = "test_refuse_inbound_outcome";
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-inbox-outage-{Guid.NewGuid():N}", "Inbox outage"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await inbox.ReceiveAsync(new(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { })),
                    Envelope("inbox-outage", "allowed", "hello"), CancellationToken.None);
                await RefuseOutcomesAsync(connectionString, "channel_inbound_events", trigger, "'failed'");
                var readiness = factory.Services.GetRequiredService<DatabaseInitializationReadiness>();
                readiness.MarkReady();
                // Without a route resolver, processing fails with an error that is not storage's, which the worker then records.
                using var worker = new ChannelInboxWorker(inbox, null!,
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                    readiness, NullLogger<ChannelInboxWorker>.Instance);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await worker.StartAsync(deadline.Token);
                try
                {
                    await UntilAsync(() => RefusedAsync(connectionString, trigger, 1), worker, deadline.Token);
                    await AcceptOutcomesAsync(connectionString, "channel_inbound_events", trigger);
                    await ExecuteAsync(connectionString, """
                        UPDATE channel_inbound_events SET lease_until=clock_timestamp()-interval '1 second' WHERE account_id=@id
                        """, accountId);
                    await UntilAsync(async () => await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_inbound_events WHERE account_id=@id", accountId) == "failed", worker, deadline.Token);
                }
                finally { await worker.StopAsync(CancellationToken.None); }
            }
            finally
            {
                await AcceptOutcomesAsync(connectionString, "channel_inbound_events", trigger);
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // The bridge can confirm a send as the server stops. The reply is then known to be sent, and stays so.
        [PostgreSqlFact]
        public async Task ASendConfirmedWhileTheServerStopsIsRecordedAsSent()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-stop-{Guid.NewGuid():N}", "Stopping outbox"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id,
                    CommittedSendPlugin.Type);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await inbox.ReceiveAsync(new(accountId, owner.Id, CommittedSendPlugin.Type, JsonSerializer.SerializeToElement(new { })),
                    Envelope("stopping", "allowed", "stopping"), CancellationToken.None);
                await inbox.FinishWithResponseAsync(Require(await inbox.ClaimAsync(CancellationToken.None)), "ignored", "test_response",
                    "stopping", CancellationToken.None);
                var plugin = new CommittedSendPlugin();
                var adapters = new ChannelAdapterCatalog([plugin]);
                var readiness = factory.Services.GetRequiredService<DatabaseInitializationReadiness>();
                readiness.MarkReady();
                using var worker = new ChannelOutboxWorker(factory.Services.GetRequiredService<ChannelOutboxStore>(), adapters,
                    new ChannelRuntimeTransportCatalog([plugin], adapters),
                    factory.Services.GetRequiredService<ChannelTransportWakeSignal>(), readiness, NullLogger<ChannelOutboxWorker>.Instance);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await worker.StartAsync(deadline.Token);
                try { await plugin.Started.Task.WaitAsync(deadline.Token); }
                finally { await worker.StopAsync(CancellationToken.None); }
                Assert.Equal("sent", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE account_id=@id", accountId));
                Assert.Equal("sent", await ScalarAsync<string>(connectionString, """
                    SELECT d.outcome FROM channel_delivery_attempts d INNER JOIN channel_outbox o ON o.id=d.outbox_id WHERE o.account_id=@id
                    """, accountId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // Presenting runs in the outbox worker's own pass, so a reply it cannot present must neither end the worker nor
        // stay pending: it goes out as its plain text.
        [PostgreSqlFact]
        public async Task AReplyThatCannotBePresentedIsSentAsPlainText()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-plain-{Guid.NewGuid():N}", "Plain reply"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                async Task<ChannelOutboxItem> ReplyAsync(string message, string reasoning, ChannelOutboxStore outbox)
                {
                    await inbox.ReceiveAsync(new(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { })),
                        Envelope(message, "allowed", message), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    var run = await ScalarAsync<Guid>(connectionString,
                        "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                    await InsertReasoningAsync(connectionString, owner.Id, conversation.Id, run, reasoning);
                    await CompleteRunAsync(connectionString, run, owner.Id, conversation.Id, "the answer to " + message);
                    var item = Require(await outbox.ClaimAsync(CancellationToken.None));
                    await outbox.CompleteAsync(item, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-" + message), CancellationToken.None);
                    return item;
                }

                // Its reasoning's last 4,000 characters, which the card quotes, are blank: the card leaves them out.
                var blank = await ReplyAsync("blank", "Thought." + new string('\n', 5_000), factory.Services.GetRequiredService<ChannelOutboxStore>());
                Assert.Equal("the answer to blank", blank.Delivery.Content);
                Assert.Equal(ChannelPresentationSectionKind.Answer, Assert.Single(blank.Delivery.Presentation!.Sections).Kind);

                var failing = new ChannelOutboxStore(factory.Services.GetRequiredService<IConfiguration>(),
                    factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                    factory.Services.GetRequiredService<ConversationContextService>(),
                    NullLogger<ChannelOutboxStore>.Instance, new FailingTurnChanges());
                var plain = await ReplyAsync("plain", "Thought.", failing);
                Assert.Equal("the answer to plain", plain.Delivery.Content);
                Assert.Null(plain.Delivery.Presentation);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
