using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelTransportPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task VoiceTurnsUseTheirOwnAdmissionAndPlaybackLedger()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-voice-{Guid.NewGuid():N}", "Channel Voice"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                conversation.AgentId, conversation.Id, channelMode: "voice");
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var textOutbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
            var voiceOutbox = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(accountId, owner.Id,
                CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            await inbox.ReceiveAsync(account,
                Envelope("utterance", "allowed", "hello from voice") with
                {
                    ChannelMode = "voice"
                }, CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(receipt, CancellationToken.None);
            var runId = await ScalarAsync<Guid>(connectionString,
                "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
            Assert.Equal("voice", await ScalarAsync<string>(connectionString,
                "SELECT channel_mode FROM channel_inbound_events WHERE id=@id", receipt.Id));

            await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id,
                "voice response");
            await textOutbox.ProjectTerminalRunsAsync(CancellationToken.None);
            Assert.Null(await textOutbox.ClaimAsync(CancellationToken.None));
            await voiceOutbox.ProjectTerminalRunsAsync(CancellationToken.None);
            var delivery = Require(await voiceOutbox.ClaimAsync(CancellationToken.None));
            Assert.Equal("voice response", delivery.Content);
            Assert.Equal(new ChannelVoiceTarget("server", "channel"), delivery.Target);
            await voiceOutbox.CompleteAsync(delivery, "played", null,
                CancellationToken.None);
            Assert.Equal("played", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_voice_outbox WHERE id=@id", delivery.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ActivityReactionsTrackAuthorizedTurnAndCleanAfterDelivery()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-activity-{Guid.NewGuid():N}", "Channel Activity"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                conversation.AgentId, conversation.Id, RecordingActivityPlugin.Type);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
            var activityTime = new ManualTimeProvider(
                new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
            var tracker = new RunActivityTracker(
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(), activityTime);
            var inboxWorker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var recorder = new RecordingActivityPlugin { FailuresRemaining = 1 };
            var activityWorker = new ChannelActivityWorker(
                factory.Services.GetRequiredService<IConfiguration>(),
                new ChannelAdapterCatalog([recorder]), tracker,
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                activityTime,
                NullLogger<ChannelActivityWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, RecordingActivityPlugin.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));

            await inbox.ReceiveAsync(account, Envelope("denied-activity", "stranger", "private"),
                CancellationToken.None);
            await inboxWorker.ProcessAsync(
                Require(await inbox.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Empty(recorder.Updates);

            await inbox.ReceiveAsync(account, Envelope("activity", "allowed", "work"),
                CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await inboxWorker.ProcessAsync(receipt, CancellationToken.None);
            var runId = await ScalarAsync<Guid>(connectionString,
                "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                receipt.Id));

            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Single(recorder.Attempts);
            Assert.Empty(recorder.Updates);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                receipt.Id));
            activityTime.Advance(TimeSpan.FromSeconds(1));
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal(2, recorder.Attempts.Count);
            Assert.Equal([new ChannelTurnActivity(ChannelTurnPhase.Seen)],
                recorder.Updates.Select(update => update.Activity));
            Assert.Equal("activity", recorder.Updates[0].Target.NativeMessageId);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                receipt.Id));

            await ExecuteAsync(connectionString, """
                UPDATE runs SET status='running', started_at=clock_timestamp()
                WHERE id=@id AND status='queued';
                """, runId);
            tracker.BeginProviderTurn(runId);
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            tracker.ApplySubagent(runId,
                new("agent-1", HarnessSubagentActivityKind.Started));
            tracker.ApplySubagent(runId,
                new("agent-2", HarnessSubagentActivityKind.Started));
            tracker.MarkResponding(runId);
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal(new(ChannelTurnPhase.Thinking), recorder.Updates[1].Activity);
            Assert.Equal(new(ChannelTurnPhase.Responding, false, 2),
                recorder.Updates[2].Activity);

            await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id, "done");
            tracker.Complete(runId);
            await outbox.ProjectTerminalRunsAsync(CancellationToken.None);
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal(new(ChannelTurnPhase.Responding), recorder.Updates[3].Activity);
            var delivery = Require(await outbox.ClaimAsync(CancellationToken.None));
            Assert.Equal("activity", delivery.Delivery.ReplyTo!.NativeMessageId);
            Assert.Equal("allowed", delivery.Delivery.ReplyTo.NativeUserId);
            Assert.Equal(new ChannelMentionTarget("user", "allowed"),
                Assert.Single(delivery.Delivery.Mentions!));
            await outbox.CompleteAsync(delivery,
                new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
            recorder.FailuresRemaining = 1;
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal(ChannelTurnActivity.None, recorder.Attempts[^1].Activity);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                receipt.Id));
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.NotEqual(ChannelTurnActivity.None, recorder.Updates[^1].Activity);
            activityTime.Advance(TimeSpan.FromSeconds(1));
            await activityWorker.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal(ChannelTurnActivity.None, recorder.Updates[4].Activity);
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                receipt.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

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
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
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
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                wake,
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            var first = Envelope("m1", "allowed", "first message") with
            {
                RepliedTo = new(
                    "prior", "reply-user", DateTime.UtcNow.AddMinutes(-1), null)
            };

            await inbox.ReceiveAsync(account, first, CancellationToken.None);
            await inbox.ReceiveAsync(account, first, CancellationToken.None);
            Assert.Equal(1, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM channel_inbound_events WHERE account_id=@id",
                accountId));
            var firstReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(firstReceipt, CancellationToken.None);
            var firstRun = await ScalarAsync<Guid>(connectionString,
                "SELECT run_id FROM channel_inbound_events WHERE id=@id", firstReceipt.Id);
            Assert.Equal(
                "[Native reply to message prior from user reply-user; quoted content unavailable]\n\nfirst message",
                await ScalarAsync<string>(connectionString,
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
            Assert.Equal("not allowed", await ScalarAsync<string>(connectionString,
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
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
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

    [PostgreSqlFact]
    public async Task ChannelStatusAndCancelCommandsAuthorizeAndControlTheBoundRun()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-commands-{Guid.NewGuid():N}", "Channel Commands"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner,
                configureServices: services =>
                    services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => new ModelCatalogHandler()));
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                conversation.AgentId, conversation.Id);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));

            await inbox.ReceiveAsync(account, Envelope("work", "allowed", "do work"),
                CancellationToken.None);
            var message = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(message, CancellationToken.None);
            var runId = await ScalarAsync<Guid>(connectionString,
                "SELECT run_id FROM channel_inbound_events WHERE id=@id", message.Id);

            await inbox.ReceiveAsync(account,
                Envelope("status", "allowed", null) with { Kind = "status" },
                CancellationToken.None);
            var status = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(status, CancellationToken.None);
            Assert.Equal("command_status", await ScalarAsync<string>(connectionString,
                "SELECT disposition FROM channel_inbound_events WHERE id=@id", status.Id));

            await inbox.ReceiveAsync(account,
                Envelope("denied-command", "stranger", null) with { Kind = "help" },
                CancellationToken.None);
            var denied = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(denied, CancellationToken.None);
            Assert.Equal("ignored", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", denied.Id));

            await inbox.ReceiveAsync(account,
                Envelope("cancel", "allowed", null) with { Kind = "cancel" },
                CancellationToken.None);
            var cancel = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(cancel, CancellationToken.None);
            Assert.Equal("cancelled", await ScalarAsync<string>(connectionString,
                "SELECT status FROM runs WHERE id=@id", runId));
            Assert.Equal("command_run_cancelled", await ScalarAsync<string>(connectionString,
                "SELECT disposition FROM channel_inbound_events WHERE id=@id", cancel.Id));

            await inbox.ReceiveAsync(account,
                Envelope("model", "allowed", "alternate-model") with { Kind = "model" },
                CancellationToken.None);
            var model = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(model, CancellationToken.None);
            Assert.Equal("command_model_selected", await ScalarAsync<string>(connectionString,
                "SELECT disposition FROM channel_inbound_events WHERE id=@id", model.Id));
            Assert.Equal("alternate-model", await ScalarAsync<string>(connectionString,
                "SELECT selected_model FROM conversations WHERE id=@id", conversation.Id));

            await inbox.ReceiveAsync(account,
                Envelope("think", "allowed", "default") with { Kind = "think" },
                CancellationToken.None);
            var think = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(think, CancellationToken.None);
            Assert.Equal("command_thinking_selected", await ScalarAsync<string>(connectionString,
                "SELECT disposition FROM channel_inbound_events WHERE id=@id", think.Id));

            await outbox.ProjectTerminalRunsAsync(CancellationToken.None);
            Assert.Equal(0, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM channel_outbox WHERE source_event_id=@id",
                message.Id));
            Assert.Equal(4, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM channel_outbox WHERE account_id=@id",
                accountId));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ForumPostsCreateAndRotateIndependentHarnessConversations()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-forum-{Guid.NewGuid():N}", "Channel Forum"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var template = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            var bindingId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                template.AgentId, template.Id, routingMode: "subconversation");
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));

            async Task<(Guid ConversationId, Guid RunId)> AdmitPostAsync(
                string messageId, string postId)
            {
                var envelope = Envelope(messageId, "allowed", $"message in {postId}") with
                {
                    Address = new("server", "channel", postId)
                };
                await inbox.ReceiveAsync(account, envelope, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(receipt, CancellationToken.None);
                return (
                    await ScalarAsync<Guid>(connectionString,
                        "SELECT conversation_id FROM channel_inbound_events WHERE id=@id", receipt.Id),
                    await ScalarAsync<Guid>(connectionString,
                        "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id));
            }

            var postA = await AdmitPostAsync("post-a-1", "post-a");
            var postB = await AdmitPostAsync("post-b-1", "post-b");
            Assert.NotEqual(template.Id, postA.ConversationId);
            Assert.NotEqual(postA.ConversationId, postB.ConversationId);
            await CompleteRunAsync(connectionString, postA.RunId, owner.Id,
                postA.ConversationId, "A complete");

            var command = Envelope("post-a-new", "allowed", null) with
            {
                Kind = "start_fresh",
                Address = new("server", "channel", "post-a")
            };
            await inbox.ReceiveAsync(account, command, CancellationToken.None);
            var commandReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(commandReceipt, CancellationToken.None);

            var rotatedA = await ScalarAsync<Guid>(connectionString, """
                SELECT conversation_id FROM channel_binding_subconversations
                WHERE binding_id=@id AND native_subconversation_id='post-a'
                """, bindingId);
            var unchangedB = await ScalarAsync<Guid>(connectionString, """
                SELECT conversation_id FROM channel_binding_subconversations
                WHERE binding_id=@id AND native_subconversation_id='post-b'
                """, bindingId);
            Assert.NotEqual(postA.ConversationId, rotatedA);
            Assert.Equal(postB.ConversationId, unchangedB);
            Assert.Equal(template.Id, await ScalarAsync<Guid>(connectionString,
                "SELECT conversation_id FROM channel_bindings WHERE id=@id", bindingId));

            using var mappedDelete = await client.DeleteAsync(
                $"/api/conversations/{rotatedA}");
            Assert.Equal(HttpStatusCode.Conflict, mappedDelete.StatusCode);
            using var preservedDelete = await client.DeleteAsync(
                $"/api/conversations/{postA.ConversationId}");
            Assert.Equal(HttpStatusCode.NoContent, preservedDelete.StatusCode);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AuthorizedNativeAttachmentsEnterCanonicalTurnStorageExactlyOnce()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-attachment-{Guid.NewGuid():N}",
            "Channel Attachment"));
        var workspaceRoot = Path.Combine(
            Path.GetTempPath(), $"harness-channel-attachments-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner, workspaceRoot);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                conversation.AgentId, conversation.Id, AttachmentPlugin.Type);
            var plugin = new AttachmentPlugin("native bytes"u8.ToArray());
            var attachmentIngress = new ChannelAttachmentIngressService(
                factory.Services.GetRequiredService<IConfiguration>(),
                factory.Services,
                new ChannelAdapterCatalog([plugin]));
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var worker = new ChannelInboxWorker(
                inbox,
                factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                factory.Services.GetRequiredService<IChannelConversationControl>(),
                factory.Services.GetRequiredService<ChannelCommandService>(),
                attachmentIngress,
                factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                NullLogger<ChannelInboxWorker>.Instance);
            var account = new ChannelAccountContext(
                accountId, owner.Id, AttachmentPlugin.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            var denied = Envelope("denied-attachment", "stranger", "inspect") with
            {
                Attachments =
                [
                    new("denied-file", "denied.txt", "file", "text/plain", null,
                        new("server", "channel", null))
                ]
            };
            await inbox.ReceiveAsync(account, denied, CancellationToken.None);
            var deniedReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(deniedReceipt, CancellationToken.None);
            Assert.Equal("ignored", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", deniedReceipt.Id));
            Assert.Equal(0, plugin.DownloadCount);

            var envelope = Envelope("attachment-message", "allowed", "inspect") with
            {
                Attachments =
                [
                    new("native-file", "note.txt", "file", "text/plain", null,
                        new("server", "channel", null))
                ]
            };
            await inbox.ReceiveAsync(account, envelope, CancellationToken.None);
            var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(receipt, CancellationToken.None);

            Guid attachmentId;
            string relative;
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT attachment.id, attachment.content, attachment.message_id,
                           attachment.native_source_attachment_id,
                           attachment.workspace_relative_path
                    FROM message_attachments attachment
                    WHERE attachment.source_channel_event_id=@event;
                    """, connection);
                command.Parameters.AddWithValue("event", receipt.Id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                attachmentId = reader.GetGuid(0);
                Assert.Equal(plugin.Bytes, reader.GetFieldValue<byte[]>(1));
                Assert.False(reader.IsDBNull(2));
                Assert.Equal("native-file", reader.GetString(3));
                relative = reader.GetString(4);
                Assert.False(await reader.ReadAsync());
            }
            Assert.Equal(1, plugin.DownloadCount);
            Assert.Equal(plugin.Bytes, await File.ReadAllBytesAsync(Path.Combine(
                factory.Services.GetRequiredService<WorkspaceSettings>()
                    .EnsureAgentWorkspace(conversation.AgentId),
                relative.Replace('/', Path.DirectorySeparatorChar))));

            plugin.Bytes = new byte[9 * 1024 * 1024];
            var excessive = Envelope("attachment-limit", "allowed", "inspect") with
            {
                Attachments = Enumerable.Range(1, 3)
                    .Select(index => new ChannelAttachmentReference(
                        $"large-{index}", $"large-{index}.bin", "file",
                        "application/octet-stream", null,
                        new("server", "channel", null)))
                    .ToArray()
            };
            await inbox.ReceiveAsync(account, excessive, CancellationToken.None);
            var excessiveReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
            await worker.ProcessAsync(excessiveReceipt, CancellationToken.None);
            Assert.Equal("failed", await ScalarAsync<string>(connectionString,
                "SELECT status FROM channel_inbound_events WHERE id=@id", excessiveReceipt.Id));
            Assert.Equal("attachment_limit", await ScalarAsync<string>(connectionString,
                "SELECT disposition FROM channel_inbound_events WHERE id=@id",
                excessiveReceipt.Id));
            Assert.Equal(0, await ScalarAsync<int>(connectionString,
                "SELECT count(*)::integer FROM message_attachments WHERE source_channel_event_id=@id",
                excessiveReceipt.Id));
            Assert.Equal(
                "Harness accepts at most 8 attached files, 10 MiB per file, and 25 MiB total.",
                await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_outbox WHERE source_event_id=@id",
                    excessiveReceipt.Id));
            Assert.Equal(4, plugin.DownloadCount);
            Assert.Single(Directory.GetDirectories(Path.Combine(
                factory.Services.GetRequiredService<WorkspaceSettings>()
                    .EnsureAgentWorkspace(conversation.AgentId),
                "inbox")));

            await ExecuteAsync(connectionString,
                "DELETE FROM channel_accounts WHERE id=@id", accountId);
            Assert.True(await IsNullAsync(connectionString,
                "SELECT source_channel_event_id FROM message_attachments WHERE id=@id",
                attachmentId));
            Assert.Equal("native-file", await ScalarAsync<string>(connectionString,
                "SELECT native_source_attachment_id FROM message_attachments WHERE id=@id",
                attachmentId));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(workspaceRoot))
                Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task TopologyMaintenanceRetainsConfigurationWhileGatingDeletedRoutes()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"channel-topology-{Guid.NewGuid():N}",
            "Channel Topology"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            var bindingId = Guid.NewGuid();
            await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                conversation.AgentId, conversation.Id);
            var account = new ChannelAccountContext(
                accountId, owner.Id, CloakChannelAdapter.Type,
                System.Text.Json.JsonSerializer.SerializeToElement(new { }));
            var store = factory.Services.GetRequiredService<ChannelTopologyStore>();
            var observed = DateTime.UtcNow;
            var unavailable = new ChannelTopologyEvent(
                "topology:delete", "conversation_unavailable", "server", "channel",
                null, null, observed);
            await store.ReceiveAsync(account, unavailable, CancellationToken.None);
            await store.ReceiveAsync(account, unavailable, CancellationToken.None);
            await store.ApplyAsync(
                Require(await store.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
            Assert.Equal("conversation_unavailable", await ScalarAsync<string>(
                connectionString,
                "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                bindingId));
            Assert.Equal(1L, await ScalarAsync<long>(connectionString,
                "SELECT count(*) FROM channel_topology_events WHERE account_id=@id",
                accountId));

            await store.ReceiveAsync(account, new(
                "topology:scope-return", "scope_available", "server", null,
                null, null, observed.AddSeconds(1)), CancellationToken.None);
            await store.ApplyAsync(
                Require(await store.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
            Assert.Equal("conversation_unavailable", await ScalarAsync<string>(
                connectionString,
                "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                bindingId));

            await store.ReceiveAsync(account, new(
                "topology:return", "conversation_available", "server", "channel",
                null, null, observed.AddSeconds(2)), CancellationToken.None);
            await store.ApplyAsync(
                Require(await store.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
            Assert.True(await IsNullAsync(connectionString,
                "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                bindingId));
            await store.ApplyAsync(new(Guid.NewGuid(), owner.Id, accountId,
                    unavailable with
                    {
                        EventKey = "topology:equal-delete",
                        OccurredAt = observed.AddSeconds(2)
                    }, 1),
                CancellationToken.None);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
            await store.ApplyAsync(new(Guid.NewGuid(), owner.Id, accountId,
                    unavailable with
                    {
                        EventKey = "topology:late-delete",
                        OccurredAt = unavailable.OccurredAt!.Value.AddMinutes(-1)
                    }, 1),
                CancellationToken.None);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));

            await store.ReceiveAsync(account, new(
                "topology:scope-delete", "scope_unavailable", "server", null,
                null, null, observed.AddSeconds(3)), CancellationToken.None);
            await store.ApplyAsync(
                Require(await store.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            Assert.False(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
            Assert.Equal("scope_unavailable", await ScalarAsync<string>(connectionString,
                "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                bindingId));
            await store.ReceiveAsync(account, new(
                "topology:scope-recovered", "scope_available", "server", null,
                null, null, observed.AddSeconds(4)), CancellationToken.None);
            await store.ApplyAsync(
                Require(await store.ClaimAsync(CancellationToken.None)),
                CancellationToken.None);
            Assert.True(await ScalarAsync<bool>(connectionString,
                "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));

            await store.ReceiveAsync(account, new(
                "topology:without-timestamp", "scope_changed", "server", null,
                null, null, null), CancellationToken.None);
            var timestamped = Require(await store.ClaimAsync(CancellationToken.None));
            Assert.NotNull(timestamped.Event.OccurredAt);
            await store.ApplyAsync(timestamped, CancellationToken.None);
            Assert.Equal(conversation.Id, await ScalarAsync<Guid>(connectionString,
                "SELECT conversation_id FROM channel_bindings WHERE id=@id", bindingId));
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
        string accountType = CloakChannelAdapter.Type,
        string routingMode = "single",
        string channelMode = "text")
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
                native_conversation_id, routing_mode, channel_mode, enabled)
            VALUES (@binding, @owner, @account, @agent, @conversation,
                    'Cloak channel', 'group', 'server', 'channel', @routing_mode,
                    @channel_mode, TRUE);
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
        command.Parameters.AddWithValue("routing_mode", routingMode);
        command.Parameters.AddWithValue("channel_mode", channelMode);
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

    private sealed class ModelCatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(
                HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"data\":[{\"id\":\"test-model\",\"n_ctx\":8192}," +
                    "{\"id\":\"alternate-model\",\"n_ctx\":8192}]}",
                    System.Text.Encoding.UTF8, "application/json")
            });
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

    private sealed class AttachmentPlugin(byte[] bytes) :
        IChannelPlugin,
        IChannelInboundTextCapability,
        IChannelInboundGroupMessagesCapability,
        IChannelInboundAttachmentsCapability
    {
        internal const string Type = "attachment-test";
        internal byte[] Bytes { get; set; } = bytes;
        internal int DownloadCount { get; private set; }

        public ChannelPluginDescriptor Descriptor { get; } = new(
            Type, "Attachment test",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundGroupMessages |
            ChannelCapabilities.InboundAttachments, [],
            ChannelBindingPresentationDescriptor.Generic);

        public async Task DownloadAsync(
            ChannelAccountContext account,
            ChannelAttachmentReference attachment,
            Stream destination,
            CancellationToken cancellationToken)
        {
            DownloadCount++;
            await destination.WriteAsync(Bytes, cancellationToken);
        }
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

    private sealed class RecordingActivityPlugin :
        IChannelPlugin,
        IChannelOutboundTextCapability,
        IChannelOutboundGroupMessagesCapability,
        IChannelOutboundReactionsCapability
    {
        internal const string Type = "activity-test";
        internal int FailuresRemaining { get; set; }
        internal List<(ChannelActivityTarget Target, ChannelTurnActivity Activity)> Attempts
        { get; } = [];
        internal List<(ChannelActivityTarget Target, ChannelTurnActivity Activity)> Updates
        { get; } = [];

        public ChannelPluginDescriptor Descriptor { get; } = new(
            Type, "Activity test",
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.OutboundGroupMessages |
            ChannelCapabilities.OutboundReactions,
            []);

        public Task SetTurnActivityAsync(
            ChannelAccountContext account,
            ChannelActivityTarget target,
            ChannelTurnActivity activity,
            CancellationToken cancellationToken)
        {
            Attempts.Add((target, activity));
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new ChannelProtocolException("Activity update failed for testing.");
            }
            Updates.Add((target, activity));
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan value) => _now += value;
    }
}
