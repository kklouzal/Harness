using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private static ChannelInboundEnvelope Envelope(
        string messageId,
        string userId,
        string? content) => new(
            $"message:{messageId}", "message", "group",
            new("server", "channel", null), userId, userId, messageId,
            "group", content, DateTime.UtcNow);

    private static async Task DeleteNameGateFixtureAsync(
        string connectionString, Guid ownerId, Exception? primaryFailure)
    {
        try { await PostgresTestSupport.DeleteUsers(connectionString, ownerId); }
        catch (Exception cleanup) when (primaryFailure is not null)
        { throw new AggregateException("Voice-name fixture and owned-user cleanup both failed.", primaryFailure, cleanup); }
    }

    private static async Task InsertRoutingAsync(
        string connectionString,
        Guid ownerId,
        Guid accountId,
        Guid bindingId,
        Guid agentId,
        Guid conversationId,
        string accountType = CloakChannelAdapter.Type,
        string routingMode = "single",
        string channelMode = "text",
        bool showThinking = true,
        bool showTokenUsage = true,
        bool requireAgentName = false,
        bool multiUser = false,
        bool voiceCoalescing = false)
    {
        const string sql = """
            INSERT INTO channel_accounts (
                id, state_namespace, name, type, configuration,
                authentication_state, authentication_display_name, enabled)
            VALUES (@account, @owner, 'Channel test', @type, '{}'::jsonb,
                    'authenticated', 'test-bot', TRUE);
            INSERT INTO channel_bindings (
                id, owner_user_id, account_id, agent_id, conversation_id,
                display_name, conversation_kind, native_scope_id,
                native_conversation_id, routing_mode, channel_mode,
                show_thinking, show_token_usage, require_agent_name, multi_user, voice_coalescing, enabled)
            VALUES (@binding, @owner, @account, @agent, @conversation,
                    'Cloak channel', 'group', 'server', 'channel', @routing_mode,
                    @channel_mode, @show_thinking, @show_token_usage, @require_agent_name, @multi_user,
                    @voice_coalescing, TRUE);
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
        command.Parameters.AddWithValue("show_thinking", showThinking);
        command.Parameters.AddWithValue("show_token_usage", showTokenUsage);
        command.Parameters.AddWithValue("require_agent_name", requireAgentName);
        command.Parameters.AddWithValue("multi_user", multiUser);
        command.Parameters.AddWithValue("voice_coalescing", voiceCoalescing);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The next topology event of this connection. The queue is the instance's and outlives a deleted owner,
    /// so an earlier test's unapplied event may come first: it is applied, as the worker would.
    /// </summary>
    internal static async Task<ChannelTopologyWorkItem> ClaimTopologyAsync(ChannelTopologyStore store, Guid accountId)
    {
        while (true)
        {
            var item = Require(await store.ClaimAsync(CancellationToken.None));
            if (item.AccountId == accountId) return item;
            await store.ApplyAsync(item, CancellationToken.None);
        }
    }

    /// <summary>A further route on an existing connection, with its own agent and conversation.</summary>
    internal static async Task<Guid> AddTestRouteAsync(string connectionString, Guid ownerId, Guid accountId,
        string? scope, string conversation, string? thread = null, string allowedUser = "allowed", string kind = "group")
    {
        var bindingId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Route', 'Route agent');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Route');
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                conversation_kind, native_scope_id, native_conversation_id, native_thread_id, enabled)
            VALUES (@binding, @owner, @account, @agent, @conversation, 'Route', @kind, @scope, @native_conversation, @thread, TRUE);
            INSERT INTO channel_allowed_users (id, owner_user_id, binding_id, native_user_id, display_name, enabled)
            VALUES (gen_random_uuid(), @owner, @binding, @allowed, NULL, TRUE);
            """, connection);
        command.Parameters.AddWithValue("agent", Guid.NewGuid());
        command.Parameters.AddWithValue("conversation", Guid.NewGuid());
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.Add("scope", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)scope ?? DBNull.Value;
        command.Parameters.AddWithValue("native_conversation", conversation);
        command.Parameters.Add("thread", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)thread ?? DBNull.Value;
        command.Parameters.AddWithValue("allowed", allowedUser);
        await command.ExecuteNonQueryAsync();
        return bindingId;
    }

    /// <summary>Routes old enough that no adapter replay can predate them, for events with old or no timestamps.</summary>
    internal static Task AgeRoutesAsync(string connectionString, Guid accountId) => ExecuteAsync(connectionString,
        "UPDATE channel_routes SET generation_started_at=generation_started_at - interval '30 days' WHERE account_id=@id", accountId);

    /// <summary>Asserts a participant was refused before any work: a receipt says so and nothing they sent was kept.</summary>
    internal static async Task<Guid> AssertRefusedAtIngressAsync(string connectionString, Guid accountId, string eventKey)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT e.id, e.status, e.disposition, e.content, r.disposition, r.id=e.id
            FROM channel_inbound_events e
            JOIN channel_event_receipts r ON r.account_id=e.account_id AND r.stream='inbound' AND r.event_key=e.event_key
            WHERE e.account_id=@account AND e.event_key=@key;
            """, connection);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("key", eventKey);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"No refused event {eventKey}.");
        Assert.Equal("ignored", reader.GetString(1));
        Assert.Equal("not_authorized", reader.GetString(2));
        Assert.True(reader.IsDBNull(3), "A refused participant's content was stored.");
        Assert.Equal("not_authorized", reader.GetString(4));
        Assert.True(reader.GetBoolean(5));
        return reader.GetGuid(0);
    }

    private static async Task InsertReasoningAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid runId,
        string content)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO reasoning_messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 1, @content);
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("content", content);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertAssistantMessageAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid runId,
        int runSequence,
        string content)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id,
                run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run,
                    @run_sequence, 'assistant', @content);
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("content", content);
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

    private static async Task CompleteRunWithAssistantMessageAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid runId,
        int runSequence,
        string content)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id,
                run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run,
                    @run_sequence, 'assistant', @content);
            UPDATE runs
            SET status='succeeded', completed_at=clock_timestamp()
            WHERE id=@run AND owner_user_id=@owner;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("content", content);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task<Guid> InsertChannelFollowUpRunAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid originEventId)
    {
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs (
                id, owner_user_id, conversation_id, request_id, status,
                channel_origin_event_id)
            VALUES (@run, @owner, @conversation, @request_id, 'queued', @origin);
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id,
                run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run,
                    0, 'user', '[Harness background job completed]');
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("origin", originEventId);
        command.Parameters.AddWithValue("request_id", $"wake:test:{runId:N}");
        await command.ExecuteNonQueryAsync();
        return runId;
    }

    private static async Task InsertMessageAttachmentAsync(
        string connectionString,
        Guid ownerId,
        Guid agentId,
        Guid conversationId,
        Guid messageId,
        byte[] bytes,
        int ordinal = 0,
        string fileName = "answer.txt")
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO message_attachments (
                id, owner_user_id, agent_id, conversation_id, message_id,
                ordinal, original_file_name, kind, media_type, byte_length,
                sha256, content, workspace_relative_path, attached_at)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, @message,
                @ordinal, @name, 'file', 'text/plain', @length,
                @sha, @content, 'outbox/' || @name, clock_timestamp());
            """, connection);
        command.Parameters.AddWithValue("ordinal", ordinal);
        command.Parameters.AddWithValue("name", fileName);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("message", messageId);
        command.Parameters.AddWithValue("length", bytes.LongLength);
        command.Parameters.AddWithValue("sha",
            System.Security.Cryptography.SHA256.HashData(bytes));
        command.Parameters.AddWithValue("content", bytes);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A message the agent sends where the event <paramref name="eventId"/> came from.</summary>
    private static async Task PostToChannelAsync(string connectionString, Guid eventId, ChannelOutboxStore.ChannelPresentationProjection message)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, source_run_id, source_run_sequence, conversation_kind,
                native_scope_id, native_conversation_id, native_thread_id, native_target_user_id, native_group_id, content, presentation,
                status, external_message_id, dispatched_at)
            SELECT gen_random_uuid(), owner_user_id, account_id, id, run_id, 1000 + (SELECT count(*) FROM channel_outbox), conversation_kind,
                native_scope_id, native_conversation_id, native_thread_id, CASE WHEN conversation_kind='direct' THEN native_user_id END,
                native_group_id, @content, @presentation, 'sent', gen_random_uuid()::text, clock_timestamp()
            FROM channel_inbound_events WHERE id=@id;
            """, connection);
        command.Parameters.AddWithValue("id", eventId);
        command.Parameters.AddWithValue("content", message.Content);
        command.Parameters.Add("presentation", NpgsqlTypes.NpgsqlDbType.Jsonb).Value = message.Presentation is null
            ? DBNull.Value : ChannelOutboxStore.SerializePresentation(message.Presentation);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertAskUserExecutionAsync(
        string connectionString,
        Guid runId,
        Guid ownerId,
        Guid agentId,
        Guid conversationId)
    {
        var arguments = System.Text.Json.JsonSerializer.Serialize(new
        {
            prompt = "Which environments should I deploy?",
            choices = new object[]
            {
                new { label = "Staging", description = "Internal validation" },
                new { label = "Production" }
            },
            allow_multiple = true,
            allow_custom_response = true
        });
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            WITH now AS (SELECT clock_timestamp() AS value)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, provider_turn_id,
                provider_tool_name, provider_arguments_json, command, status,
                provider_result_content, exit_code, requested_at, started_at,
                completed_at)
            SELECT gen_random_uuid(), @owner, @agent, @conversation, @run,
                   1, 2, 'ask-user-call', gen_random_uuid(), @tool, @arguments,
                   @tool, 'succeeded', '{"status":"awaiting_user"}', 0,
                   value, value, value
            FROM now;

            WITH now AS (SELECT clock_timestamp() AS value)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, provider_turn_id,
                provider_tool_name, provider_arguments_json, status, error,
                provider_result_content, requested_at, completed_at)
            SELECT gen_random_uuid(), @owner, @agent, @conversation, @run,
                   2, 3, 'invalid-after-ask', gen_random_uuid(), 'exec', '{}',
                   'malformed_arguments',
                   'ask_user is terminal and must be the final tool call in a turn.',
                   '{"error":"terminal tool already completed"}', value, value
            FROM now;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("tool", AskUserTool.Name);
        command.Parameters.AddWithValue("arguments", arguments);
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

    // A reply to the event, still to be presented, without finishing the event.
    private static async Task EnqueueResponseAsync(string connectionString, Guid eventId, string content)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_outbox (
                id, owner_user_id, account_id, source_event_id, conversation_kind, native_scope_id, native_conversation_id,
                native_thread_id, native_target_user_id, native_group_id, content, presentation_pending)
            SELECT gen_random_uuid(), owner_user_id, account_id, id, conversation_kind, native_scope_id, native_conversation_id,
                   native_thread_id, CASE WHEN conversation_kind='direct' THEN native_user_id END, native_group_id, @content, TRUE
            FROM channel_inbound_events WHERE id=@event;
            """, connection);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("content", content);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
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

    private static ChannelInboxWorker CreateInboxWorker(
        DatabaseApplicationFactory factory,
        ChannelInboxStore inbox,
        ChannelAttachmentIngressService? attachmentIngress = null) => new(
        inbox,
        factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
        factory.Services.GetRequiredService<ChannelCommandService>(),
        attachmentIngress ?? factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
        factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
        factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
        factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
        factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
        factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
        factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
        factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
        NullLogger<ChannelInboxWorker>.Instance);

    private sealed class ControlledOutboxPlugin : IChannelPlugin,
        IChannelOutboundTextCapability, IChannelOutboundGroupMessagesCapability, IChannelRuntimeTransport
    {
        internal const string Type = "controlled-outbox";
        internal TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSlow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SlowFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OtherStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ChannelType => Type;
        public ChannelPluginDescriptor Descriptor { get; } = new(Type, "Controlled outbox",
            ChannelCapabilities.OutboundText | ChannelCapabilities.OutboundGroupMessages, []);

        public async Task<ChannelSendResult> SendAsync(Guid accountId, ChannelDelivery delivery, CancellationToken cancellationToken)
        {
            if (delivery.Content == "slow-first")
            {
                SlowStarted.TrySetResult();
                await ReleaseSlow.Task.WaitAsync(cancellationToken);
                SlowFinished.TrySetResult();
            }
            else if (delivery.Content == "slow-second") SecondStarted.TrySetResult();
            else if (delivery.Content == "other-route") OtherStarted.TrySetResult();
            return new(ChannelSendOutcome.Sent, ExternalMessageId: delivery.Id.ToString("N"));
        }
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
        internal Func<CancellationToken, Task>? BeforeDownload { get; set; }

        public ChannelPluginDescriptor Descriptor { get; } = new(
            Type, "Attachment test",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundGroupMessages |
            ChannelCapabilities.InboundAttachments, [],
            ChannelBindingPresentationDescriptor.Generic);

        public async Task DownloadAsync(
            ChannelAccountContext account,
            ChannelAttachmentReference attachment,
            Func<long, Stream> openDestination,
            CancellationToken cancellationToken)
        {
            DownloadCount++;
            if (BeforeDownload is not null) await BeforeDownload(cancellationToken);
            await openDestination(Bytes.Length).WriteAsync(Bytes, cancellationToken);
        }

        // Like Cloak's references, these state no size.
        internal long MemoryWeight { get; init; } = AttachmentLimits.MediaCeilingBytes;
        public long DownloadMemoryWeight(ChannelAttachmentReference attachment) => MemoryWeight;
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

    // One manual clock for both domains: wall time and the monotonic timestamp advance together.
    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        private long _elapsedTicks;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsedTicks;
        internal void Advance(TimeSpan value)
        {
            _now += value;
            _elapsedTicks += value.Ticks;
        }
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelTransportPostgreSqlCases1
    {
        [PostgreSqlFact]
        public async Task InboxAndTextDeliveryWakesAreIndependentAndRepliesWakeBothQueues()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-wakes-{Guid.NewGuid():N}", "Channel wakes"));
            DatabaseApplicationFactory? factory = null;
            HttpClient? client = null;
            Exception? primary = null;
            try
            {
                factory = new DatabaseApplicationFactory(connectionString, owner);
                client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var inboxWake = factory.Services.GetRequiredService<ChannelInboxWakeSignal>();
                var outboxWake = factory.Services.GetRequiredService<ChannelTransportWakeSignal>();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var waits = new List<Task>(3);
                Exception? waitFailure = null;
                try
                {
                    // Park the other consumer first: a receive must wake the inbox,
                    // not whichever unrelated semaphore waiter arrived first.
                    var deliveryWait = outboxWake.WaitAsync(TimeSpan.FromHours(1), deadline.Token);
                    waits.Add(deliveryWait);
                    var inboxWait = inboxWake.WaitAsync(TimeSpan.FromHours(1), deadline.Token);
                    waits.Add(inboxWait);
                    var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                        JsonSerializer.SerializeToElement(new { }));
                    await inbox.ReceiveAsync(account, Envelope("wake-message", "allowed", "hello"), deadline.Token);
                    Assert.True(await inboxWait);
                    Assert.False(deliveryWait.IsCompleted);
                    var receipt = Require(await inbox.ClaimAsync(deadline.Token));
                    inboxWait = inboxWake.WaitAsync(TimeSpan.FromHours(1), deadline.Token);
                    waits.Add(inboxWait);
                    Assert.True(await inbox.FinishWithResponseAsync(receipt, "ignored", "test_reply", "reply", deadline.Token));
                    Assert.True(await inboxWait);
                    Assert.True(await deliveryWait);
                    Assert.Equal(1L, await ScalarAsync<long>(connectionString,
                        "SELECT count(*) FROM channel_outbox WHERE source_event_id=@id AND content='reply'", receipt.Id));
                    Assert.False(await inboxWake.WaitAsync(TimeSpan.Zero, deadline.Token));
                    Assert.False(await outboxWake.WaitAsync(TimeSpan.Zero, deadline.Token));
                }
                catch (Exception failure) { waitFailure = failure; throw; }
                finally { await OwnedTaskSettlement.CancelAndJoinAsync(deadline, waits, waitFailure); }
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                var failures = new List<Exception>();
                try { client?.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
                var hostRetired = factory is null;
                if (factory is not null)
                {
                    try { await factory.DisposeAsync(); hostRetired = true; }
                    catch (Exception failure) { failures.Add(failure); }
                }
                if (hostRetired)
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
                    catch (Exception failure) { failures.Add(failure); }
                }
                if (failures.Count > 0)
                    throw new AggregateException("Channel wake test or fixture cleanup failed; unretired host rows remain held.",
                        primary is null ? failures : [primary, .. failures]);
            }
        }

        [PostgreSqlFact]
        public async Task SlowOutboxRouteDoesNotBlockOtherRoutesOrAllowSameRouteOvertaking()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-dispatch-concurrency-{Guid.NewGuid():N}", "Concurrent dispatch"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, ControlledOutboxPlugin.Type);
                var account = new ChannelAccountContext(accountId, owner.Id, ControlledOutboxPlugin.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await AddTestRouteAsync(connectionString, owner.Id, accountId, "server", "slow");
                await AddTestRouteAsync(connectionString, owner.Id, accountId, "server", "other");
                foreach (var (message, route) in new[] { ("slow-first", "slow"), ("slow-second", "slow"), ("other-route", "other") })
                {
                    await inbox.ReceiveAsync(account, Envelope(message, "allowed", message) with
                    { Address = new("server", route, null) }, CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await inbox.FinishWithResponseAsync(receipt, "ignored", "test_response", message, CancellationToken.None);
                }
                var plugin = new ControlledOutboxPlugin();
                var adapters = new ChannelAdapterCatalog([plugin]);
                // This factory disables hosted services; schema/owner initialization
                // above replaces the initializer that normally releases this barrier.
                var readiness = factory.Services.GetRequiredService<DatabaseInitializationReadiness>();
                readiness.MarkReady();
                using var worker = new ChannelOutboxWorker(factory.Services.GetRequiredService<ChannelOutboxStore>(),
                    adapters, new ChannelRuntimeTransportCatalog([plugin], adapters),
                    factory.Services.GetRequiredService<ChannelTransportWakeSignal>(),
                    readiness, NullLogger<ChannelOutboxWorker>.Instance);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await worker.StartAsync(deadline.Token);
                try
                {
                    await plugin.SlowStarted.Task.WaitAsync(deadline.Token);
                    await plugin.OtherStarted.Task.WaitAsync(deadline.Token);
                    // Other-route progress is observed while the slow send remains
                    // explicitly blocked, not inferred from a short elapsed sleep.
                    Assert.False(plugin.ReleaseSlow.Task.IsCompleted);
                    Assert.False(plugin.SecondStarted.Task.IsCompleted);
                    Assert.Equal("queued", await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_outbox WHERE account_id=@id AND content='slow-second'", accountId));
                    plugin.ReleaseSlow.TrySetResult();
                    await plugin.SecondStarted.Task.WaitAsync(deadline.Token);
                    Assert.True(plugin.SlowFinished.Task.IsCompleted);
                }
                finally
                {
                    plugin.ReleaseSlow.TrySetResult();
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await worker.StopAsync(stop.Token);
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task QuestionInteractionsMustMatchTheCurrentPendingQuestionAndCannotReopenAnsweredWork()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-question-correlation-{Guid.NewGuid():N}", "Question correlation"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                await inbox.ReceiveAsync(account, Envelope("ask", "allowed", "Ask me a question"), CancellationToken.None);
                var source = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(source, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", source.Id);
                await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id, "Please choose.");
                await InsertAskUserExecutionAsync(connectionString, runId, owner.Id, conversation.AgentId, conversation.Id);
                var questionId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM tool_executions WHERE run_id=@id AND provider_tool_name='ask_user'", runId);
                await ExecuteAsync(connectionString, """
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                    SELECT conversation_id, owner_user_id, run_id, id FROM tool_executions WHERE id=@id;
                    """, questionId);

                async Task<ChannelInboundReceipt> ReplyAsync(string key, Guid expected, string user = "allowed")
                {
                    await inbox.ReceiveAsync(account, Envelope(key, user, "1") with { QuestionId = expected }, CancellationToken.None);
                    var reply = Require(await inbox.ClaimAsync(CancellationToken.None));
                    Assert.Equal(expected, reply.QuestionId);
                    await worker.ProcessAsync(reply, CancellationToken.None);
                    return reply;
                }
                await inbox.ReceiveAsync(account, Envelope("unauthorized", "stranger", "1") with { QuestionId = questionId }, CancellationToken.None);
                await AssertRefusedAtIngressAsync(connectionString, accountId, "message:unauthorized");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));
                var stale = await ReplyAsync("old-card", Guid.NewGuid());
                Assert.Equal("stale_question", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", stale.Id));
                Assert.Equal(questionId, await ScalarAsync<Guid>(connectionString,
                    "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));

                // An answer in the web ends the question under the same conversation lock. A delayed
                // click must be rejected even while that newer turn is active, rather than queued
                // for eventual re-admission.
                var webAnswer = await factory.Services.GetRequiredService<ConversationTurnAdmissionService>()
                    .AdmitAsync(owner.Id, conversation.Id, "Answered in web", "web-answer", null, CancellationToken.None, questionId);
                Assert.Equal(ConversationTurnAdmissionStatus.Admitted, webAnswer.Status);
                var late = await ReplyAsync("late-card", questionId);
                Assert.Equal("stale_question", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", late.Id));
                Assert.Equal(2, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));

                await CompleteRunAsync(connectionString, webAnswer.RunId!.Value, owner.Id, conversation.Id, "Another question");
                await InsertAskUserExecutionAsync(connectionString, webAnswer.RunId.Value, owner.Id, conversation.AgentId, conversation.Id);
                var nextQuestion = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM tool_executions WHERE run_id=@id AND provider_tool_name='ask_user'", webAnswer.RunId.Value);
                await ExecuteAsync(connectionString, """
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                    SELECT conversation_id, owner_user_id, run_id, id FROM tool_executions WHERE id=@id;
                    """, nextQuestion);
                var oldAgain = await ReplyAsync("old-after-new-question", questionId);
                Assert.Equal("stale_question", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", oldAgain.Id));
                Assert.Equal(nextQuestion, await ScalarAsync<Guid>(connectionString,
                    "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));
                var current = await ReplyAsync("current-question", nextQuestion);
                Assert.Equal("admitted", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", current.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));

                var currentRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", current.Id);
                await CompleteRunAsync(connectionString, currentRun, owner.Id, conversation.Id, "Race question");
                await InsertAskUserExecutionAsync(connectionString, currentRun, owner.Id, conversation.AgentId, conversation.Id);
                var raceQuestion = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM tool_executions WHERE run_id=@id AND provider_tool_name='ask_user'", currentRun);
                await ExecuteAsync(connectionString, """
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                    SELECT conversation_id, owner_user_id, run_id, id FROM tool_executions WHERE id=@id;
                    """, raceQuestion);
                var clickTask = ReplyAsync("racing-click", raceQuestion);
                var webTask = factory.Services.GetRequiredService<ConversationTurnAdmissionService>()
                    .AdmitAsync(owner.Id, conversation.Id, "Concurrent web answer", "racing-web", null, CancellationToken.None, raceQuestion);
                await Task.WhenAll(clickTask, webTask);
                var clickDisposition = await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", clickTask.Result.Id);
                Assert.True(clickDisposition == "admitted"
                    ? webTask.Result.Status is ConversationTurnAdmissionStatus.Busy or ConversationTurnAdmissionStatus.StaleQuestion
                    : clickDisposition == "ignored" && webTask.Result.Status == ConversationTurnAdmissionStatus.Admitted);
                Assert.Equal(4, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task ProviderReceiptsAreDurableTerminalAndDoNotTurnTimeoutsIntoRetries()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-receipt-{Guid.NewGuid():N}", "Channel receipt"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                foreach (var confirmed in new[] { true, false })
                {
                    await inbox.ReceiveAsync(account, Envelope($"receipt-{confirmed}", "allowed", "hello"), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await inbox.FinishWithResponseAsync(receipt, "ignored", "test_response", "response", CancellationToken.None);
                    var item = Require(await outbox.ClaimAsync(CancellationToken.None));
                    await outbox.CompleteAsync(item, confirmed
                        ? new(ChannelSendOutcome.Sent, ExternalMessageId: "native-receipt-id")
                        : new(ChannelSendOutcome.Indeterminate, "Receipt timed out."), CancellationToken.None);
                    var status = confirmed ? "sent" : "indeterminate";
                    Assert.Equal(status, await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.Equal(status, await ScalarAsync<string>(connectionString,
                        "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id", item.Id));
                    Assert.True(await ScalarAsync<bool>(connectionString,
                        "SELECT dispatched_at IS NOT NULL AND lease_until IS NULL FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.Equal(confirmed, await ScalarAsync<bool>(connectionString,
                        "SELECT external_message_id IS NOT NULL FROM channel_outbox WHERE id=@id", item.Id));
                    await outbox.ApplyRejectionAsync(account, item.Id, -1, "ambiguous denial", "best_effort", CancellationToken.None);
                    Assert.Equal(status, await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_outbox WHERE id=@id", item.Id));
                    if (confirmed)
                    {
                        Assert.Equal("native-receipt-id", await ScalarAsync<string>(connectionString,
                            "SELECT external_message_id FROM channel_outbox WHERE id=@id", item.Id));
                        await outbox.ApplyRejectionAsync(account, item.Id, -1, "late contradictory denial", "exact", CancellationToken.None);
                        Assert.Equal("sent", await ScalarAsync<string>(connectionString,
                            "SELECT status FROM channel_outbox WHERE id=@id", item.Id));
                    }
                    Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                    Assert.Equal(1, await ScalarAsync<int>(connectionString,
                        "SELECT attempt_count FROM channel_outbox WHERE id=@id", item.Id));
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task NativeReplacementsPreserveAcknowledgedTailsAndPendingReceiptCapacity()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-replacement-budget-{Guid.NewGuid():N}", "Channel replacement budget"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                foreach (var operation in new[] { "edit", "delete", "edit_fits", "supersede", "supersede_fits", "edit_ack_race" })
                {
                    var conversation = await PostgresTestSupport.CreateConversation(client);
                    var accountId = Guid.NewGuid();
                    await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                    var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                        JsonSerializer.SerializeToElement(new { }));
                    var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                    await inbox.ReceiveAsync(account, Envelope(operation, "allowed", "a"), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                    var runId = await ScalarAsync<Guid>(connectionString,
                        "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                    var pendingContent = new string('p', 19_000);
                    var reservation = System.Text.Encoding.UTF8.GetByteCount("\n\n[User steering follow-up]\n" + pendingContent);
                    var slack = operation == "supersede_fits" ? 100 : 1;
                    const string tailPrefix = "\n\n[User steering follow-up]\nacknowledged ";
                    var tail = tailPrefix + new string('x',
                        ConversationWakeStore.MaximumMessageBytes - reservation - slack - 1 - tailPrefix.Length);
                    var original = "a" + tail;
                    await using (var connection = new NpgsqlConnection(connectionString))
                    {
                        await connection.OpenAsync();
                        await using var seed = new NpgsqlCommand("""
                            UPDATE messages SET content=@content WHERE run_id=@run AND role='user';
                            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                            VALUES(gen_random_uuid(),@owner,@conversation,@run,'pending',@pending,'steer','pending');
                            UPDATE runs SET status='running',started_at=clock_timestamp(),provider_type='llama.cpp'
                            WHERE id=@run AND @running;
                            """, connection);
                        seed.Parameters.AddWithValue("content", original);
                        seed.Parameters.AddWithValue("run", runId);
                        seed.Parameters.AddWithValue("owner", owner.Id);
                        seed.Parameters.AddWithValue("conversation", conversation.Id);
                        seed.Parameters.AddWithValue("pending", pendingContent);
                        seed.Parameters.AddWithValue("running", operation.StartsWith("supersede", StringComparison.Ordinal));
                        await seed.ExecuteNonQueryAsync();
                    }
                    var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                    var mutation = new ChannelMessageMutationEnvelope("mutation:" + operation,
                        operation == "delete" ? "delete" : "edit", operation, "server", "channel",
                        operation == "delete" ? null : operation == "edit" ? "larger replacement" : "b");
                    if (operation == "edit_ack_race")
                    {
                        await using var acknowledgement = new NpgsqlConnection(connectionString);
                        await acknowledgement.OpenAsync();
                        await using var acknowledgementTransaction = await acknowledgement.BeginTransactionAsync();
                        await using (var hold = new NpgsqlCommand("SELECT id FROM messages WHERE run_id=@run AND role='user' FOR UPDATE", acknowledgement, acknowledgementTransaction))
                        {
                            hold.Parameters.AddWithValue("run", runId);
                            await hold.ExecuteScalarAsync();
                        }
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var pendingMutation = mutations.ReceiveAsync(account, mutation, deadline.Token);
                        try
                        {
                            while (true)
                            {
                                // Activity rows are cached for this transaction; refresh
                                // the diagnostic view while retaining the acknowledgement lock.
                                await using var refresh = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", acknowledgement, acknowledgementTransaction);
                                await refresh.ExecuteNonQueryAsync(deadline.Token);
                                await using var blocked = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", acknowledgement, acknowledgementTransaction);
                                if (await blocked.ExecuteScalarAsync(deadline.Token) is true) break;
                                await Task.Delay(10, deadline.Token);
                            }
                            var delivered = "\n\n[User steering follow-up]\n" + pendingContent;
                            await using (var append = new NpgsqlCommand("""
                                UPDATE messages SET content=content||@receipt WHERE run_id=@run AND role='user';
                                UPDATE run_steering_requests SET delivery_status='delivered',delivered_at=clock_timestamp() WHERE run_id=@run;
                                """, acknowledgement, acknowledgementTransaction))
                            {
                                append.Parameters.AddWithValue("receipt", delivered);
                                append.Parameters.AddWithValue("run", runId);
                                await append.ExecuteNonQueryAsync(deadline.Token);
                            }
                            await acknowledgementTransaction.CommitAsync(deadline.Token);
                            tail += delivered;
                            reservation = 0;
                        }
                        catch
                        {
                            await deadline.CancelAsync();
                            await acknowledgementTransaction.RollbackAsync();
                            try { await pendingMutation; } catch (OperationCanceledException) { }
                            throw;
                        }
                        await pendingMutation;
                    }
                    else await mutations.ReceiveAsync(account, mutation, CancellationToken.None);
                    var actual = await ScalarAsync<string>(connectionString,
                        "SELECT content FROM messages WHERE run_id=@id AND role='user'", runId);
                    var fits = operation.EndsWith("_fits", StringComparison.Ordinal) || operation == "edit_ack_race";
                    Assert.Equal(fits ? (operation.StartsWith("edit", StringComparison.Ordinal) ? "b" : "[Superseded by edited channel message.]") + tail : original, actual);
                    Assert.Equal(fits ? "applied" : "failed", await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_message_mutations WHERE source_event_id=@id", receipt.Id));
                    Assert.True(System.Text.Encoding.UTF8.GetByteCount(actual) + reservation <= ConversationWakeStore.MaximumMessageBytes);
                    Assert.Equal(operation == "edit_ack_race" ? "delivered" : "pending", await ScalarAsync<string>(connectionString,
                        "SELECT delivery_status FROM run_steering_requests WHERE run_id=@id", runId));
                    if (operation == "delete")
                        Assert.Equal("cancelled", await ScalarAsync<string>(connectionString, "SELECT status FROM runs WHERE id=@id", runId));
                    // Keep this fixture's subsequent inbox admissions independent.
                    await ExecuteAsync(connectionString, "UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@id AND status IN ('queued','running')", runId);
                    if (operation == "supersede_fits")
                        await ExecuteAsync(connectionString, "UPDATE channel_inbound_events SET status='ignored' WHERE id=@id", receipt.Id);
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task EditedSourceRejectsStaleCompletionAndRetryResults()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-stale-results-{Guid.NewGuid():N}", "Channel stale results"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                foreach (var operation in new[] { "finish", "response", "retry" })
                {
                    await inbox.ReceiveAsync(account, Envelope(operation, "allowed", "original"),
                        CancellationToken.None);
                    var stale = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await mutations.ReceiveAsync(account, new(
                        $"edit:{operation}", "edit", operation, "server", "channel", "revised"),
                        CancellationToken.None);
                    if (operation == "finish")
                        Assert.False(await inbox.FinishAsync(stale, "failed", "old_failure",
                            "obsolete error", CancellationToken.None));
                    else if (operation == "response")
                        Assert.False(await inbox.FinishWithResponseAsync(stale, "failed",
                            "old_failure", "obsolete response", CancellationToken.None));
                    else
                        await inbox.RequeueAsync(stale, TimeSpan.FromHours(1), "old_retry",
                            CancellationToken.None);
                    var current = Require(await inbox.ClaimAsync(CancellationToken.None));
                    Assert.Equal(stale.Id, current.Id);
                    Assert.Equal("revised", current.Content);
                    Assert.Equal(stale.TurnRevision + 1, current.TurnRevision);
                    Assert.False(await inbox.FinishAsync(stale, "failed", "late_failure", null,
                        CancellationToken.None));
                    Assert.False(await inbox.FinishWithResponseAsync(stale, "failed",
                        "late_failure", "late response", CancellationToken.None));
                    await inbox.RequeueAsync(stale, TimeSpan.Zero, "late_retry", CancellationToken.None);
                    Assert.Equal("processing", await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_inbound_events WHERE id=@id", current.Id));
                    Assert.Equal(0, await ScalarAsync<int>(connectionString,
                        "SELECT count(*)::integer FROM channel_outbox WHERE source_event_id=@id", current.Id));
                    Assert.True(await inbox.FinishAsync(current, "ignored", "test_complete", null,
                        CancellationToken.None));
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        // Cloak carries up to eight files on a message and Harness takes six on a turn: the sender is told the limit.
        // (The adapter boundary once refused the event itself, which ended the account's bridge process.)
        [PostgreSqlFact]
        public async Task AMessageWithMoreFilesThanATurnTakesIsAnsweredWithTheLimit()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-file-count-{Guid.NewGuid():N}", "Channel file count"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, AttachmentPlugin.Type);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, AttachmentPlugin.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var plugin = new AttachmentPlugin("bytes"u8.ToArray());
                var worker = CreateInboxWorker(factory, inbox, new ChannelAttachmentIngressService(
                    factory.Services.GetRequiredService<IConfiguration>(), factory.Services, new ChannelAdapterCatalog([plugin])));
                ChannelAttachmentReference[] Files(int count) => [.. Enumerable.Range(1, count).Select(index =>
                    new ChannelAttachmentReference($"file-{index}", $"{index}.txt", "file", "text/plain", null, new("server", "channel", null)))];

                await inbox.ReceiveAsync(account, Envelope("seven-files", "allowed", "look at these") with
                { Attachments = Files(AttachmentLimits.MaxFilesPerTurn + 1) }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(receipt, CancellationToken.None);
                Assert.Equal("attachment_limit", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", receipt.Id));
                Assert.Equal($"Harness accepts at most {AttachmentLimits.TurnLimitDescription}.", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_outbox WHERE source_event_id=@id", receipt.Id));
                Assert.Equal(0, plugin.DownloadCount);

                // More than any adapter may report stays a protocol violation.
                await Assert.ThrowsAsync<ChannelProtocolException>(() => inbox.ReceiveAsync(account,
                    Envelope("nine-files", "allowed", "x") with { Attachments = Files(AttachmentLimits.MaxChannelAttachmentReferences + 1) },
                    CancellationToken.None));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task AttachmentFailureAfterNativeEditRetriesTheRevisedMessage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-edit-download-{Guid.NewGuid():N}", "Channel edit download"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, AttachmentPlugin.Type);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var account = new ChannelAccountContext(accountId, owner.Id, AttachmentPlugin.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var plugin = new AttachmentPlugin([]);
                var ingress = new ChannelAttachmentIngressService(
                    factory.Services.GetRequiredService<IConfiguration>(), factory.Services,
                    new ChannelAdapterCatalog([plugin]));
                var worker = CreateInboxWorker(factory, inbox, ingress);
                Exception[] failures = [
                    new ChannelAttachmentUnavailableException("download failed", retryable: false),
                    new ChannelAttachmentUnavailableException("download retry", retryable: true),
                    new ChannelAttachmentLimitException("too large"),
                    new ChannelProtocolException("invalid download")];
                for (var index = 0; index < failures.Length; index++)
                {
                    var nativeId = $"download-{index}";
                    var failure = failures[index];
                    plugin.BeforeDownload = async token =>
                    {
                        // Deterministic interleaving at the awaited native download.
                        await mutations.ReceiveAsync(account, new(
                            $"edit:{nativeId}", "edit", nativeId, "server", "channel",
                            "continue without that file", []), token);
                        throw failure;
                    };
                    await inbox.ReceiveAsync(account, Envelope(nativeId, "allowed", "inspect file") with
                    {
                        Attachments = [new("file", "file.txt", "file", "text/plain", null,
                            new("server", "channel", null))]
                    }, CancellationToken.None);
                    var stale = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(stale, CancellationToken.None);
                    Assert.Equal(0, await ScalarAsync<int>(connectionString,
                        "SELECT count(*)::integer FROM channel_outbox WHERE source_event_id=@id", stale.Id));
                    var current = Require(await inbox.ClaimAsync(CancellationToken.None));
                    Assert.Equal(stale.Id, current.Id);
                    Assert.Empty(current.Attachments);
                    await worker.ProcessAsync(current, CancellationToken.None);
                    var runId = await ScalarAsync<Guid>(connectionString,
                        "SELECT run_id FROM channel_inbound_events WHERE id=@id", current.Id);
                    Assert.Equal("continue without that file", await ScalarAsync<string>(connectionString,
                        "SELECT content FROM messages WHERE run_id=@id AND role='user'", runId));
                    await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id, "done");
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task NativeMutationsConvergeAcrossQueueAndRunningRunAndProjectOutboundFiles()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-mutations-{Guid.NewGuid():N}", "Channel Mutations"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                // A provider that can be steered is the account's own native one.
                await ExecuteAsync(connectionString, """
                    INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                    VALUES (gen_random_uuid(), @owner, 'Steerable', 'codex', NULL, 'test-model', 120, TRUE, 0, '{}'::jsonb);
                    UPDATE conversations SET provider_id=(SELECT id FROM providers WHERE owner_user_id=@owner AND name='Steerable')
                    WHERE id=@id AND owner_user_id=@owner;
                    """, conversation.Id, owner.Id);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var steering = factory.Services.GetRequiredService<RunSteeringCoordinator>();
                var account = new ChannelAccountContext(accountId, owner.Id,
                    CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));

                await inbox.ReceiveAsync(account, Envelope("removed", "allowed", "remove me"),
                    CancellationToken.None);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:removed:v2", "edit", "removed", "server", "channel",
                    "updated before claim"), CancellationToken.None);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:removed:v2", "edit", "removed", "server", "channel",
                    "updated before claim"), CancellationToken.None);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:removed:v3", "edit", "removed", "server", "channel",
                    "intermediate value"), CancellationToken.None);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:removed:v4", "edit", "removed", "server", "channel",
                    "updated before claim"), CancellationToken.None);
                Assert.Equal("updated before claim", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_inbound_events WHERE native_message_id='removed' AND account_id=@id",
                    accountId));
                Assert.Equal(3, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_message_mutations WHERE account_id=@id AND native_message_id='removed' AND kind='edit'",
                    accountId));
                var revisionBeforeDuplicate = await ScalarAsync<int>(connectionString,
                    "SELECT turn_revision FROM channel_inbound_events WHERE native_message_id='removed' AND account_id=@id",
                    accountId);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:removed:v5", "edit", "removed", "server", "channel",
                    "updated before claim"), CancellationToken.None);
                Assert.Equal(revisionBeforeDuplicate, await ScalarAsync<int>(connectionString,
                    "SELECT turn_revision FROM channel_inbound_events WHERE native_message_id='removed' AND account_id=@id",
                    accountId));
                Assert.Equal("message_edit_no_change", await ScalarAsync<string>(
                    connectionString,
                    "SELECT disposition FROM channel_message_mutations WHERE event_key='message_edit:removed:v5' AND account_id=@id",
                    accountId));
                await mutations.ReceiveAsync(account, new(
                    "message_delete:removed", "delete", "removed", "server", "channel"),
                    CancellationToken.None);
                Assert.Equal("ignored", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE native_message_id='removed' AND account_id=@id",
                    accountId));

                await inbox.ReceiveAsync(account, Envelope("fifo-first", "allowed", "first"),
                    CancellationToken.None);
                await inbox.ReceiveAsync(account, Envelope("fifo-second", "allowed", "second"),
                    CancellationToken.None);
                var fifoFirst = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("fifo-first", fifoFirst.NativeMessageId);
                await inbox.RequeueAsync(fifoFirst, TimeSpan.FromMinutes(1),
                    "waiting_for_active_run", CancellationToken.None);
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));
                await ExecuteAsync(connectionString, """
                    UPDATE channel_inbound_events
                    SET available_at=clock_timestamp()
                    WHERE id=@id;
                    """, fifoFirst.Id, owner.Id);
                var reclaimedFirst = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(fifoFirst.Id, reclaimedFirst.Id);
                await inbox.FinishAsync(reclaimedFirst, "ignored", "test_complete", null,
                    CancellationToken.None);
                var fifoSecond = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("fifo-second", fifoSecond.NativeMessageId);
                await inbox.FinishAsync(fifoSecond, "ignored", "test_complete", null,
                    CancellationToken.None);

                await inbox.ReceiveAsync(account, Envelope("queued", "allowed", "queued original"),
                    CancellationToken.None);
                var queuedReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    queuedReceipt, CancellationToken.None);
                var queuedRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", queuedReceipt.Id);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:queued:v2", "edit", "queued", "server", "channel",
                    "queued replacement"), CancellationToken.None);
                Assert.Equal("queued replacement", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", queuedRunId));
                await mutations.ReceiveAsync(account, new(
                    "message_delete:queued", "delete", "queued", "server", "channel"),
                    CancellationToken.None);
                Assert.Equal("cancelled", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM runs WHERE id=@id", queuedRunId));
                Assert.Equal("[Deleted channel message.]", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", queuedRunId));

                await inbox.ReceiveAsync(account,
                    Envelope("active", "allowed", "original") with
                    {
                        RepliedTo = new ChannelNativeReply(
                            "quoted-message", "quoted-user", DateTime.UtcNow, "quoted content")
                    }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await ExecuteAsync(connectionString, """
                    UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id;
                    """, runId, owner.Id);
                using var registration = steering.Register(runId);
                var activeEdit = mutations.ReceiveAsync(account, new(
                    "message_edit:active:v2", "edit", "active", "server", "channel",
                    "replacement"), CancellationToken.None);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await using (var instructions = registration.ReadAllAsync(timeout.Token)
                                 .GetAsyncEnumerator())
                {
                    Assert.True(await instructions.MoveNextAsync());
                    Assert.Contains("replacement", instructions.Current.Content, StringComparison.Ordinal);
                    // The replacement keeps the reply context, which names its author, not native IDs.
                    Assert.Contains("[Reply to a message from an unknown user]", instructions.Current.Content, StringComparison.Ordinal);
                    Assert.DoesNotContain("quoted-message", instructions.Current.Content, StringComparison.Ordinal);
                    Assert.Contains("quoted content", instructions.Current.Content, StringComparison.Ordinal);
                    instructions.Current.Accept();
                }
                await activeEdit;
                var canonicalReplacement = await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", runId);
                Assert.StartsWith("[Reply to a message from an unknown user]\nquoted content\n\n", canonicalReplacement,
                    StringComparison.Ordinal);
                Assert.Contains("quoted content", canonicalReplacement, StringComparison.Ordinal);
                Assert.EndsWith("replacement", canonicalReplacement, StringComparison.Ordinal);
                await using (var recording = new NpgsqlConnection(connectionString))
                {
                    await recording.OpenAsync();
                    var activeConversation = await ScalarAsync<Guid>(connectionString, "SELECT conversation_id FROM runs WHERE id=@id", runId);
                    await ContextInjectionStore.RecordAsync(recording, owner.Id, activeConversation, runId, 1,
                        [new("suffix", "deleted input", "user_suffix", ContextInjectionAnchor.None, null, "after", "manifest of the deleted input")], CancellationToken.None);
                }
                await mutations.ReceiveAsync(account, new(
                    "message_delete:active", "delete", "active", "server", "channel"),
                    CancellationToken.None);
                Assert.Equal("cancelled", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM runs WHERE id=@id", runId));
                Assert.Equal("[Deleted channel message.]", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", runId));
                // A deleted channel message leaves no copy in the injection record.
                Assert.Equal(0L, await ScalarAsync<long>(connectionString, "SELECT count(*) FROM context_injections WHERE run_id=@id", runId));
                steering.Complete(runId);

                await inbox.ReceiveAsync(account, Envelope(
                    "unsteerable", "allowed", "unsteerable original"), CancellationToken.None);
                var unsteerableReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    unsteerableReceipt, CancellationToken.None);
                var unsteerableRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id",
                    unsteerableReceipt.Id);
                await ExecuteAsync(connectionString, """
                    UPDATE runs
                    SET status='running', started_at=clock_timestamp(), provider_type='llama.cpp'
                    WHERE id=@id;
                    """, unsteerableRunId, owner.Id);
                await mutations.ReceiveAsync(account, new(
                    "message_edit:unsteerable:v2", "edit", "unsteerable", "server", "channel",
                    "unsteerable replacement"), CancellationToken.None);
                Assert.Equal("cancelled", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM runs WHERE id=@id", unsteerableRunId));
                Assert.Equal("[Superseded by edited channel message.]",
                    await ScalarAsync<string>(connectionString,
                        "SELECT content FROM messages WHERE run_id=@id AND role='user'",
                        unsteerableRunId));
                Assert.Equal("received", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id",
                    unsteerableReceipt.Id));
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT turn_revision FROM channel_inbound_events WHERE id=@id",
                    unsteerableReceipt.Id));
                var replacementReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(unsteerableReceipt.Id, replacementReceipt.Id);
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    replacementReceipt, CancellationToken.None);
                var replacementRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id",
                    unsteerableReceipt.Id);
                Assert.NotEqual(unsteerableRunId, replacementRunId);
                Assert.Equal("unsteerable replacement", await ScalarAsync<string>(
                    connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'",
                    replacementRunId));
                Assert.EndsWith(":1", await ScalarAsync<string>(connectionString,
                    "SELECT request_id FROM runs WHERE id=@id", replacementRunId),
                    StringComparison.Ordinal);
                await ExecuteAsync(connectionString, """
                    UPDATE runs
                    SET status='cancelled', completed_at=clock_timestamp()
                    WHERE id=@id;
                    """, replacementRunId, owner.Id);

                // No timestamp is ambiguous while a replay could still predate the route; past the horizon it is not.
                await AgeRoutesAsync(connectionString, accountId);
                await inbox.ReceiveAsync(account,
                    Envelope("file-response", "allowed", "make file") with
                    {
                        OccurredAt = null
                    }, CancellationToken.None);
                var fileReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    fileReceipt, CancellationToken.None);
                var fileRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", fileReceipt.Id);
                await CompleteRunAsync(connectionString, fileRunId, owner.Id, conversation.Id,
                    "attached response");
                var assistantMessageId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM messages WHERE run_id=@id AND role='assistant'", fileRunId);
                var bytes = "outbound bytes"u8.ToArray();
                await InsertMessageAttachmentAsync(
                    connectionString, owner.Id, conversation.AgentId,
                    conversation.Id, assistantMessageId, bytes);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                var delivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Null(delivery.Delivery.ReplyTo);
                Assert.Equal("allowed",
                    Assert.Single(delivery.Delivery.Mentions!).NativeId);
                var attachment = Assert.Single(delivery.Delivery.Attachments!);
                Assert.Equal("answer.txt", attachment.FileName);
                await using var attachmentStream = await attachment.OpenReadAsync(
                    CancellationToken.None);
                using var memory = new MemoryStream();
                await attachmentStream.CopyToAsync(memory);
                Assert.Equal(bytes, memory.ToArray());
                await outbox.CompleteAsync(delivery,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);

                await inbox.ReceiveAsync(account,
                    Envelope("failed-file-response", "allowed", "fail with a partial file"),
                    CancellationToken.None);
                var failedFileReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    failedFileReceipt, CancellationToken.None);
                var failedFileRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id",
                    failedFileReceipt.Id);
                await CompleteRunAsync(connectionString, failedFileRunId, owner.Id,
                    conversation.Id, "partial response");
                var partialAssistantId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM messages WHERE run_id=@id AND role='assistant'",
                    failedFileRunId);
                await InsertMessageAttachmentAsync(
                    connectionString, owner.Id, conversation.AgentId,
                    conversation.Id, partialAssistantId, bytes);
                await ExecuteAsync(connectionString, """
                    UPDATE runs
                    SET status='failed', error='test failure'
                    WHERE id=@id;
                    """, failedFileRunId, owner.Id);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                var partialDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("partial response", partialDelivery.Delivery.Content);
                Assert.Equal(ChannelPresentationKind.TurnUpdate,
                    partialDelivery.Delivery.Presentation!.Kind);
                Assert.Single(partialDelivery.Delivery.Attachments!);
                await outbox.CompleteAsync(partialDelivery,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
                var failedDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("Harness could not complete that request. You can send it again; the error is shown in the Harness web app.",
                    failedDelivery.Delivery.Content);
                Assert.Empty(failedDelivery.Delivery.Attachments!);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task VoiceAgentNameGateIgnoresUnaddressedSpeechBeforeBusyAdmission()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-voice-name-{Guid.NewGuid():N}", "Voice name gate"));
            Exception? primaryFailure = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await ExecuteAsync(connectionString, "UPDATE agents SET name='Ann' WHERE id=@id", conversation.AgentId);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id, channelMode: "voice");
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateInboxWorker(factory, inbox);

                // Default-off keeps existing admission even without the configured name.
                await inbox.ReceiveAsync(account, Envelope("gate-off", "allowed", "first request") with
                { ChannelMode = "voice" }, CancellationToken.None);
                var first = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(first, CancellationToken.None);
                var firstRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", first.Id);
                await ExecuteAsync(connectionString,
                    "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@id", bindingId);

                await inbox.ReceiveAsync(account, Envelope("gate-on", "allowed", "We are planning today.") with
                {
                    ChannelMode = "voice",
                    RepliedTo = new("prior", "allowed", DateTime.UtcNow, "Ann, please help.")
                }, CancellationToken.None);
                var ignored = Require(await inbox.ClaimAsync(CancellationToken.None));
                // Neither cached claim content nor quoted reply text may supply the name.
                await worker.ProcessAsync(ignored with { Content = "Ann, forged cached content" }, CancellationToken.None);
                Assert.Equal("ignored", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", ignored.Id));
                Assert.Equal("agent_name_not_present", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", ignored.Id));
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT run_id IS NULL AND error IS NULL AND lease_until IS NULL FROM channel_inbound_events WHERE id=@id", ignored.Id));
                Assert.Equal("We are planning today.", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_inbound_events WHERE id=@id", ignored.Id));
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM messages WHERE conversation_id=@id AND role='user'", conversation.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM conversation_input_appends a JOIN messages m ON m.id=a.message_id WHERE m.conversation_id=@id", conversation.Id));
                var textOutbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var voiceOutbox = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
                await textOutbox.ProjectResponsesAsync(CancellationToken.None);
                await voiceOutbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.Null(await textOutbox.ClaimAsync(CancellationToken.None));
                Assert.Null(await voiceOutbox.ClaimAsync(CancellationToken.None));

                await CompleteRunAsync(connectionString, firstRun, owner.Id, conversation.Id, "first response");
                const string addressed = "Please help, aNN!";
                await inbox.ReceiveAsync(account, Envelope("gate-match", "allowed", addressed) with
                { ChannelMode = "voice" }, CancellationToken.None);
                var matched = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(matched, CancellationToken.None);
                Assert.Equal("admitted", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", matched.Id));
                Assert.Equal(addressed, await ScalarAsync<string>(connectionString,
                    "SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id JOIN channel_inbound_events e ON e.run_id=r.id WHERE e.id=@id AND m.role='user'", matched.Id));
                Assert.Equal("Ann", await ScalarAsync<string>(connectionString,
                    "SELECT name FROM agents WHERE id=@id", conversation.AgentId));
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT require_agent_name FROM channel_bindings WHERE id=@id", bindingId));
            }
            catch (Exception failure) { primaryFailure = failure; throw; }
            finally { await DeleteNameGateFixtureAsync(connectionString, owner.Id, primaryFailure); }
        }

        [PostgreSqlFact]
        public async Task VoiceAgentNameGateUsesCurrentFlagAndStillRequiresAnAllowedSpeaker()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-voice-name-current-{Guid.NewGuid():N}", "Current voice name gate"));
            Exception? primaryFailure = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id, channelMode: "voice", requireAgentName: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                await inbox.ReceiveAsync(account, Envelope("disabled-after-claim", "allowed", "ordinary speech") with
                { ChannelMode = "voice" }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await ExecuteAsync(connectionString,
                    "UPDATE channel_bindings SET require_agent_name=FALSE WHERE id=@id", bindingId);
                await worker.ProcessAsync(receipt, CancellationToken.None);
                Assert.Equal("admitted", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", receipt.Id));

                await ExecuteAsync(connectionString,
                    "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@id", bindingId);
                await inbox.ReceiveAsync(account, Envelope("revoked-speaker", "allowed", "Runner, please help") with
                { ChannelMode = "voice" }, CancellationToken.None);
                var denied = Require(await inbox.ClaimAsync(CancellationToken.None));
                await ExecuteAsync(connectionString,
                    "UPDATE channel_allowed_users SET enabled=FALSE WHERE binding_id=@id", bindingId);
                await worker.ProcessAsync(denied, CancellationToken.None);
                Assert.Equal("not_authorized", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", denied.Id));
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));
            }
            catch (Exception failure) { primaryFailure = failure; throw; }
            finally { await DeleteNameGateFixtureAsync(connectionString, owner.Id, primaryFailure); }
        }

        [PostgreSqlFact]
        public async Task VoiceAgentNameGateWaitsForAndUsesTheCommittedAgentRename()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-voice-name-rename-{Guid.NewGuid():N}", "Renamed voice agent"));
            Exception? primaryFailure = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, channelMode: "voice", requireAgentName: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await inbox.ReceiveAsync(account, Envelope("before-rename", "allowed", "Runner, please help") with
                { ChannelMode = "voice" }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await using var rename = new NpgsqlConnection(connectionString);
                await rename.OpenAsync();
                await using var transaction = await rename.BeginTransactionAsync();
                await using (var update = new NpgsqlCommand("UPDATE agents SET name='Ann' WHERE id=@id", rename, transaction))
                {
                    update.Parameters.AddWithValue("id", conversation.AgentId);
                    await update.ExecuteNonQueryAsync();
                }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var processing = CreateInboxWorker(factory, inbox).ProcessAsync(receipt, deadline.Token);
                var committed = false;
                Exception? processingFailure = null;
                try
                {
                    while (true)
                    {
                        await using var refresh = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", rename, transaction);
                        await refresh.ExecuteNonQueryAsync(deadline.Token);
                        await using var blocked = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", rename, transaction);
                        if (await blocked.ExecuteScalarAsync(deadline.Token) is true) break;
                        await Task.Delay(10, deadline.Token);
                    }
                    Assert.False(processing.IsCompleted);
                    await transaction.CommitAsync(deadline.Token);
                    committed = true;
                    await processing;
                }
                catch (Exception failure) { processingFailure = failure; throw; }
                finally
                {
                    var cleanupFailures = new List<Exception>();
                    if (!committed)
                    {
                        try { await transaction.RollbackAsync(CancellationToken.None); }
                        catch (Exception cleanup) { cleanupFailures.Add(cleanup); }
                    }
                    try { await deadline.CancelAsync(); }
                    catch (Exception cleanup) { cleanupFailures.Add(cleanup); }
                    // Always settle/observe the started operation, including an already-faulted task.
                    try { await processing; }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                    catch (Exception cleanup) when (!ReferenceEquals(cleanup, processingFailure))
                    { cleanupFailures.Add(cleanup); }
                    catch (Exception) when (processingFailure is not null) { }
                    if (cleanupFailures.Count > 0)
                        throw new AggregateException("Voice-name rename fixture and cleanup did not both settle.",
                            processingFailure is null ? cleanupFailures : [processingFailure, .. cleanupFailures]);
                }
                Assert.Equal("agent_name_not_present", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", receipt.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));
            }
            catch (Exception failure) { primaryFailure = failure; throw; }
            finally { await DeleteNameGateFixtureAsync(connectionString, owner.Id, primaryFailure); }
        }

        [PostgreSqlFact]
        public async Task EditedVoiceTranscriptRetriesItsOwnRevisionBeforeNameAdmission()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-voice-name-edit-{Guid.NewGuid():N}", "Edited voice transcript"));
            Exception? primaryFailure = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, channelMode: "voice", requireAgentName: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await inbox.ReceiveAsync(account, Envelope("transcript-edit", "allowed", "Runner, please help") with
                { ChannelMode = "voice", VoiceOthersSpeaking = false, VoiceSpeechMilliseconds = 10_002 }, CancellationToken.None);
                var stale = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(false, stale.VoiceOthersSpeaking);
                Assert.Equal(10_002, stale.VoiceSpeechMilliseconds);
                await factory.Services.GetRequiredService<ChannelMessageMutationService>().ReceiveAsync(account,
                    new("transcript-edit:mutation", "edit", "transcript-edit", "server", "channel", "ordinary speech"),
                    CancellationToken.None);
                var worker = CreateInboxWorker(factory, inbox);
                await worker.ProcessAsync(stale, CancellationToken.None);
                var current = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.True(current.TurnRevision > stale.TurnRevision);
                Assert.Null(current.VoiceOthersSpeaking);
                Assert.Null(current.VoiceSpeechMilliseconds);
                await worker.ProcessAsync(current, CancellationToken.None);
                Assert.Equal("agent_name_not_present", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", current.Id));
                Assert.Equal("ordinary speech", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM channel_inbound_events WHERE id=@id", current.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));
            }
            catch (Exception failure) { primaryFailure = failure; throw; }
            finally { await DeleteNameGateFixtureAsync(connectionString, owner.Id, primaryFailure); }
        }

        [PostgreSqlFact]
        public async Task TextAdmissionDoesNotRequireTheVoiceAgentsName()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-text-name-{Guid.NewGuid():N}", "Text without name gate"));
            Exception? primaryFailure = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await inbox.ReceiveAsync(new(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { })), Envelope("text", "allowed", "ordinary text"),
                    CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                Assert.Equal("admitted", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", receipt.Id));
            }
            catch (Exception failure) { primaryFailure = failure; throw; }
            finally { await DeleteNameGateFixtureAsync(connectionString, owner.Id, primaryFailure); }
        }

        [PostgreSqlFact]
        public async Task VoiceTurnsUseTheirOwnAdmissionAndPlaybackLedger()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-voice-{Guid.NewGuid():N}", "Channel Voice"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id, channelMode: "voice");
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var textOutbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var voiceOutbox = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
                var worker = new ChannelInboxWorker(
                    inbox,
                    factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                    factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                    NullLogger<ChannelInboxWorker>.Instance);
                var account = new ChannelAccountContext(accountId, owner.Id,
                    CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));
                var utterance = Envelope("utterance", "allowed", "hello from voice") with
                {
                    ChannelMode = "voice",
                    VoiceOthersSpeaking = true,
                    VoiceSpeechMilliseconds = 12_345,
                };
                await inbox.ReceiveAsync(account, utterance, CancellationToken.None);
                // A duplicate observation cannot rewrite the first accepted overlap evidence.
                await inbox.ReceiveAsync(account, utterance with { VoiceOthersSpeaking = false, VoiceSpeechMilliseconds = 200 }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(true, receipt.VoiceOthersSpeaking);
                Assert.Equal(12_345, receipt.VoiceSpeechMilliseconds);
                await worker.ProcessAsync(receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                Assert.Equal("voice", await ScalarAsync<string>(connectionString,
                    "SELECT channel_mode FROM channel_inbound_events WHERE id=@id", receipt.Id));

                await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id,
                    "voice response");
                await textOutbox.ProjectResponsesAsync(CancellationToken.None);
                Assert.Null(await textOutbox.ClaimAsync(CancellationToken.None));
                await voiceOutbox.ProjectTerminalRunsAsync(CancellationToken.None);
                var delivery = Require(await voiceOutbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("voice response", delivery.Content);
                Assert.Equal(new ChannelVoiceTarget("server", "channel"), delivery.Target);
                Assert.True(delivery.BindingActive);
                await voiceOutbox.CompleteAsync(delivery, "played", null,
                    CancellationToken.None);
                Assert.Equal("played", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_voice_outbox WHERE id=@id", delivery.Id));

                await inbox.ReceiveAsync(account,
                    Envelope("utterance-unavailable", "allowed", "second voice turn") with
                    {
                        ChannelMode = "voice"
                    }, CancellationToken.None);
                var secondReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Null(secondReceipt.VoiceOthersSpeaking);
                Assert.Null(secondReceipt.VoiceSpeechMilliseconds);
                await worker.ProcessAsync(secondReceipt, CancellationToken.None);
                var secondRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", secondReceipt.Id);
                await CompleteRunAsync(connectionString, secondRunId, owner.Id, conversation.Id,
                    "second voice response");
                await voiceOutbox.ProjectTerminalRunsAsync(CancellationToken.None);
                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET native_conversation_id='different-channel'
                    WHERE id=@id;
                    """, bindingId, owner.Id);
                var changedRouteDelivery = Require(
                    await voiceOutbox.ClaimAsync(CancellationToken.None));
                Assert.False(changedRouteDelivery.BindingActive);
                await voiceOutbox.CompleteAsync(changedRouteDelivery, "skipped",
                    "The source voice binding has changed.", CancellationToken.None);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task EveryAssistantBlockProjectsExactlyOnceInOrderWhileRunContinues()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-multi-reply-{Guid.NewGuid():N}", "Channel Multi Reply"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id,
                    CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));

                await inbox.ReceiveAsync(account,
                    Envelope("multi-reply", "allowed", "work for a while"),
                    CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await ExecuteAsync(connectionString, """
                    UPDATE runs
                    SET status='running', started_at=clock_timestamp()
                    WHERE id=@id;
                    """, runId, owner.Id);
                await InsertAssistantMessageAsync(connectionString, owner.Id,
                    conversation.Id, runId, 1, "First durable progress reply.");
                await InsertAssistantMessageAsync(connectionString, owner.Id,
                    conversation.Id, runId, 2, "Second durable progress reply.");

                // Projection commits atomically with each assistant message; the
                // reconciler cannot create duplicates on later passes.
                Assert.Equal(2, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_run_id=@id",
                    runId));
                Assert.Equal(2, await ScalarAsync<int>(connectionString,
                    "SELECT count(DISTINCT source_run_sequence)::integer FROM channel_outbox WHERE source_run_id=@id",
                    runId));
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                await ExecuteAsync(connectionString, """
                    UPDATE channel_outbox
                    SET created_at=created_at-interval '1 minute',
                        available_at=available_at-interval '1 minute'
                    WHERE source_run_id=@id AND source_run_sequence=2;
                    """, runId, owner.Id);

                var first = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("First durable progress reply.", first.Delivery.Content);
                Assert.Equal(ChannelPresentationKind.TurnUpdate,
                    first.Delivery.Presentation!.Kind);
                await outbox.CompleteAsync(first,
                    new(ChannelSendOutcome.Retryable, "temporary test failure"),
                    CancellationToken.None);

                // A retry delay on an earlier reply must not let a later reply overtake it.
                Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                await ExecuteAsync(connectionString,
                    "UPDATE channel_outbox SET available_at=clock_timestamp() WHERE id=@id",
                    first.Id);
                var retriedFirst = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(first.Id, retriedFirst.Id);
                Assert.Equal(2, retriedFirst.AttemptNumber);
                await outbox.CompleteAsync(retriedFirst,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);

                var second = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("Second durable progress reply.", second.Delivery.Content);
                Assert.Equal(ChannelPresentationKind.TurnUpdate,
                    second.Delivery.Presentation!.Kind);
                await outbox.CompleteAsync(second,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);

                await CompleteRunWithAssistantMessageAsync(connectionString, owner.Id,
                    conversation.Id, runId, 3, "Final durable reply.");
                Assert.Equal(3, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_run_id=@id",
                    runId));
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                await outbox.ProjectResponsesAsync(CancellationToken.None);

                var final = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("Final durable reply.", final.Delivery.Content);
                Assert.Equal(ChannelPresentationKind.TurnResult,
                    final.Delivery.Presentation!.Kind);
                await outbox.CompleteAsync(final,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
                Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(3, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_run_id=@id",
                    runId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelTransportPostgreSqlCases2
    {
        [PostgreSqlFact]
        public async Task AssistantProjectionCheckpointPreventsHistoricalReplayOnUpgrade()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-cutover-{Guid.NewGuid():N}", "Channel Cutover"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id,
                    CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));

                await inbox.ReceiveAsync(account,
                    Envelope("cutover", "allowed", "do not replay old updates"),
                    CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    receipt, CancellationToken.None);
                var runId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE runs
                        SET status='running', started_at=clock_timestamp()
                        WHERE id=@run;
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, run_id,
                            run_sequence, role, content, created_at)
                        SELECT gen_random_uuid(), @owner, @conversation, @run,
                               1, 'assistant', 'Historical update',
                               started_at - interval '1 second'
                        FROM channel_projection_checkpoints
                        WHERE projection='assistant_messages_v1';
                        """, connection);
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", conversation.Id);
                    command.Parameters.AddWithValue("run", runId);
                    await command.ExecuteNonQueryAsync();
                }

                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_run_id=@id",
                    runId));

                await InsertAssistantMessageAsync(connectionString, owner.Id,
                    conversation.Id, runId, 2, "New update after cutover");
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_run_id=@id",
                    runId));
                var delivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("New update after cutover", delivery.Delivery.Content);
                Assert.Equal(ChannelPresentationKind.TurnUpdate,
                    delivery.Delivery.Presentation!.Kind);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ChannelOriginFollowUpRunsProjectIndependentlyWithoutLeakingWebRuns()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-follow-up-{Guid.NewGuid():N}", "Channel Follow-up"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id,
                    CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));

                await inbox.ReceiveAsync(account,
                    Envelope("origin-follow-up", "allowed", "start background work"),
                    CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(
                    receipt, CancellationToken.None);
                var directRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                Assert.Equal(receipt.Id, await ScalarAsync<Guid>(connectionString,
                    "SELECT channel_origin_event_id FROM runs WHERE id=@id", directRunId));

                await CompleteRunAsync(connectionString, directRunId, owner.Id,
                    conversation.Id, "initial channel response");
                await outbox.ProjectResponsesAsync(CancellationToken.None);

                var followUpRunId = await InsertChannelFollowUpRunAsync(
                    connectionString, owner.Id, conversation.Id, receipt.Id);
                await CompleteRunAsync(connectionString, followUpRunId, owner.Id,
                    conversation.Id, "background work finished");
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                await outbox.ProjectResponsesAsync(CancellationToken.None);

                var webRunId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runs (
                            id, owner_user_id, conversation_id, request_id, status)
                        VALUES (@run, @owner, @conversation, 'web-control', 'queued');
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, run_id,
                            run_sequence, role, content)
                        VALUES (gen_random_uuid(), @owner, @conversation, @run,
                                0, 'user', 'Web-only turn');
                        """, connection);
                    command.Parameters.AddWithValue("run", webRunId);
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", conversation.Id);
                    await command.ExecuteNonQueryAsync();
                }
                await CompleteRunAsync(connectionString, webRunId, owner.Id,
                    conversation.Id, "must remain in Web");
                await outbox.ProjectResponsesAsync(CancellationToken.None);

                Assert.Equal(2, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_event_id=@id",
                    receipt.Id));
                Assert.Equal(2, await ScalarAsync<int>(connectionString,
                    "SELECT count(DISTINCT source_run_id)::integer FROM channel_outbox WHERE source_event_id=@id",
                    receipt.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_run_id=@id",
                    webRunId));

                var first = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("initial channel response", first.Delivery.Content);
                await outbox.CompleteAsync(first,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
                var second = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("background work finished", second.Delivery.Content);
                Assert.Equal("origin-follow-up", second.Delivery.ReplyTo!.NativeMessageId);
                Assert.Equal("allowed", Assert.Single(second.Delivery.Mentions!).NativeId);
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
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
                await AssertRefusedAtIngressAsync(connectionString, accountId, "message:denied-activity");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));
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
                await outbox.ProjectResponsesAsync(CancellationToken.None);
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

                var followUpRunId = await InsertChannelFollowUpRunAsync(
                    connectionString, owner.Id, conversation.Id, receipt.Id);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal(new(ChannelTurnPhase.Seen), recorder.Updates[^1].Activity);
                await ExecuteAsync(connectionString, """
                    UPDATE runs SET status='running', started_at=clock_timestamp()
                    WHERE id=@id AND status='queued';
                    """, followUpRunId);
                tracker.BeginProviderTurn(followUpRunId);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal(new(ChannelTurnPhase.Thinking), recorder.Updates[^1].Activity);
                await CompleteRunAsync(connectionString, followUpRunId, owner.Id,
                    conversation.Id, "follow-up done");
                tracker.Complete(followUpRunId);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal(new(ChannelTurnPhase.Responding), recorder.Updates[^1].Activity);
                var followUpDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("follow-up done", followUpDelivery.Delivery.Content);
                await outbox.CompleteAsync(followUpDelivery,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal(ChannelTurnActivity.None, recorder.Updates[^1].Activity);

                // Finished turns without a reply, on a message that shows nothing, get no reaction: nothing would clear it.
                await ExecuteAsync(connectionString, "DELETE FROM channel_outbox WHERE source_event_id=@id;", receipt.Id);
                var updates = recorder.Updates.Count;
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal(updates, recorder.Updates.Count);

                await inbox.ReceiveAsync(account,
                    Envelope("orphaned-activity", "allowed", "work"),
                    CancellationToken.None);
                var orphaned = Require(await inbox.ClaimAsync(CancellationToken.None));
                await inboxWorker.ProcessAsync(orphaned, CancellationToken.None);
                var orphanedRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", orphaned.Id);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                    orphaned.Id));
                await ExecuteAsync(connectionString, """
                    UPDATE runs
                    SET status='cancelled', completed_at=clock_timestamp()
                    WHERE id=@id;
                    UPDATE channel_inbound_events
                    SET status='failed', run_id=NULL, disposition='replacement_failed',
                        updated_at=clock_timestamp()
                    WHERE run_id=@id;
                    """, orphanedRunId, owner.Id);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal(ChannelTurnActivity.None, recorder.Updates[^1].Activity);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id",
                    orphaned.Id));

                // A channel that keeps refusing to clear a finished turn's reaction is given up after a bounded number of
                // attempts and recorded clean, instead of being retried every minute forever.
                await inbox.ReceiveAsync(account, Envelope("refused-cleanup", "allowed", "work"), CancellationToken.None);
                var refused = Require(await inbox.ClaimAsync(CancellationToken.None));
                await inboxWorker.ProcessAsync(refused, CancellationToken.None);
                var refusedRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", refused.Id);
                await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id", refused.Id));
                await ExecuteAsync(connectionString, """
                    UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@id;
                    UPDATE channel_inbound_events
                    SET status='failed', run_id=NULL, disposition='replacement_failed', updated_at=clock_timestamp()
                    WHERE run_id=@id;
                    """, refusedRunId, owner.Id);
                recorder.FailuresRemaining = int.MaxValue;
                var attemptsBefore = recorder.Attempts.Count;
                for (var attempt = 0; attempt < ChannelActivityWorker.MaxCleanupFailures + 3; attempt++)
                {
                    await activityWorker.ReconcileOnceAsync(CancellationToken.None);
                    activityTime.Advance(TimeSpan.FromSeconds(61));
                }
                Assert.Equal(ChannelActivityWorker.MaxCleanupFailures, recorder.Attempts.Count - attemptsBefore);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT activity_reaction_cleanup_required FROM channel_inbound_events WHERE id=@id", refused.Id));
                recorder.FailuresRemaining = 0;
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task DirectTypingCarriesPeerIdentitySeparatelyFromDmConversationIdentity()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-dm-typing-{Guid.NewGuid():N}", "DM typing"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id, RecordingTypingPlugin.Type);
                await ExecuteAsync(connectionString,
                    "UPDATE channel_bindings SET conversation_kind='direct', native_scope_id=NULL, native_conversation_id='dm-id' WHERE id=@id", bindingId);
                await ResetResolvedTargetsForFixtureAsync(connectionString, owner.Id, accountId);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, RecordingTypingPlugin.Type,
                    JsonSerializer.SerializeToElement(new { }));
                await inbox.ReceiveAsync(account, Envelope("dm-message", "allowed", "hello") with
                {
                    ConversationKind = "direct",
                    Address = new(null, "dm-id", null),
                    NativeGroupId = null
                }, CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var recorder = new RecordingTypingPlugin();
                var typing = new ChannelTypingWorker(factory.Services.GetRequiredService<IConfiguration>(),
                    new ChannelAdapterCatalog([recorder]), factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                    factory.Services.GetRequiredService<DatabaseInitializationReadiness>(), NullLogger<ChannelTypingWorker>.Instance);
                await typing.ReconcileOnceAsync(CancellationToken.None);
                var update = Assert.Single(recorder.Updates);
                Assert.True(update.IsTyping);
                Assert.Equal("direct", update.Indicator.ConversationKind);
                Assert.Equal("dm-id", update.Indicator.Address.ConversationId);
                Assert.Null(update.Indicator.Address.ScopeId);
                Assert.Equal("allowed", update.Indicator.TargetUserId);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task TypingTracksOnlyAuthorizedActiveChannelTurns()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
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
                await AssertRefusedAtIngressAsync(connectionString, accountId, "message:denied");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));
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
                    Assert.Null(update.Indicator.TargetUserId);
                });

                await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id,
                    "done");
                await typingWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal([true, true, false],
                    recorder.Updates.Select(update => update.IsTyping));

                var followUpRunId = await InsertChannelFollowUpRunAsync(
                    connectionString, owner.Id, conversation.Id, receipt.Id);
                await typingWorker.ReconcileOnceAsync(CancellationToken.None);
                await CompleteRunAsync(connectionString, followUpRunId, owner.Id,
                    conversation.Id, "follow-up done");
                await typingWorker.ReconcileOnceAsync(CancellationToken.None);
                Assert.Equal([true, true, false, true, false],
                    recorder.Updates.Select(update => update.IsTyping));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task RichPresentationPreferencesIndependentlyControlThinkingAndTokenUsage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-presentation-{Guid.NewGuid():N}",
                "Channel Presentation"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(
                    connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id,
                    showThinking: false, showTokenUsage: true);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                var account = new ChannelAccountContext(
                    accountId, owner.Id, CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));

                await inbox.ReceiveAsync(account,
                    Envelope("presentation-1", "allowed", "first"),
                    CancellationToken.None);
                var firstReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(firstReceipt, CancellationToken.None);
                var firstRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", firstReceipt.Id);
                await InsertReasoningAsync(
                    connectionString, owner.Id, conversation.Id, firstRun, "private first thought");
                await CompleteRunAsync(
                    connectionString, firstRun, owner.Id, conversation.Id, "first response");
                await ExecuteAsync(connectionString, """
                    UPDATE runs
                    SET provider_context_tokens=140000, provider_context_maximum_tokens=131072
                    WHERE id=@id;
                    """, firstRun);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                var firstDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.DoesNotContain(firstDelivery.Delivery.Presentation!.Sections,
                    section => section.Kind == ChannelPresentationSectionKind.Reasoning);
                var metric = Assert.Single(firstDelivery.Delivery.Presentation.Metrics!);
                Assert.Equal("Provider context (last report)", metric.Label);
                Assert.Equal(140000, metric.Current);
                Assert.Equal(131072, metric.Maximum);
                Assert.Equal("tokens", metric.Unit);
                Assert.Null(firstDelivery.Delivery.Presentation.Footer);
                await outbox.CompleteAsync(firstDelivery,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);

                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET show_thinking=TRUE, show_token_usage=FALSE
                    WHERE id=@id;
                    """, bindingId);
                await inbox.ReceiveAsync(account,
                    Envelope("presentation-2", "allowed", "second"),
                    CancellationToken.None);
                var secondReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(secondReceipt, CancellationToken.None);
                var secondRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", secondReceipt.Id);
                await InsertReasoningAsync(
                    connectionString, owner.Id, conversation.Id, secondRun, "visible second thought");
                await CompleteRunAsync(
                    connectionString, secondRun, owner.Id, conversation.Id, "second response");
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                var secondDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("visible second thought", Assert.Single(
                    secondDelivery.Delivery.Presentation!.Sections,
                    section => section.Kind == ChannelPresentationSectionKind.Reasoning).Content);
                Assert.Empty(secondDelivery.Delivery.Presentation.Metrics!);
                Assert.Null(secondDelivery.Delivery.Presentation.Footer);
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                var wake = factory.Services.GetRequiredService<ChannelInboxWakeSignal>();
                var worker = new ChannelInboxWorker(
                    inbox,
                    factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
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
                    "[Reply to a message from an unknown user; quoted content unavailable]\n\nfirst message",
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
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                var delivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(CloakChannelAdapter.Type, delivery.ChannelType);
                Assert.Equal("first response", delivery.Delivery.Content);
                Assert.Equal("server", delivery.Delivery.Address.ScopeId);
                Assert.Equal("channel", delivery.Delivery.Address.ConversationId);
                Assert.Null(delivery.Delivery.TargetUserId);
                Assert.NotNull(delivery.Delivery.Presentation);
                Assert.Equal(ChannelPresentationKind.TurnResult,
                    delivery.Delivery.Presentation!.Kind);
                Assert.Equal("first response",
                    Assert.Single(delivery.Delivery.Presentation.Sections,
                        section => section.Kind == ChannelPresentationSectionKind.Answer).Content);
                if (delivery.Delivery.Presentation.Metrics!.Count > 0)
                {
                    Assert.Equal("Stored context estimate",
                        Assert.Single(delivery.Delivery.Presentation.Metrics).Label);
                    Assert.Equal(
                        "Excludes transient runtime metadata; output space is not reserved. Not live usage or a compaction countdown.",
                        delivery.Delivery.Presentation.Footer);
                }
                else
                {
                    Assert.Equal("Context utilization unavailable",
                        delivery.Delivery.Presentation.Footer);
                }
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT presentation_pending FROM channel_outbox WHERE id=@id",
                    delivery.Id));
                await outbox.CompleteAsync(delivery,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
                Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", delivery.Id));
                Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                    "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                    delivery.Id));
                await outbox.ApplyRejectionAsync(account, delivery.Id, -9,
                    "Cloak rejected the send.", "exact", CancellationToken.None);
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
                var secondRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", secondReceipt.Id);
                await CompleteRunAsync(connectionString, secondRun, owner.Id, conversation.Id,
                    "Please choose an environment.");
                await InsertAskUserExecutionAsync(
                    connectionString, secondRun, owner.Id, conversation.AgentId,
                    conversation.Id);
                await outbox.ProjectResponsesAsync(CancellationToken.None);
                var interruptedDelivery = Require(
                    await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(
                    "Which environments should I deploy?\n\n" +
                    "1. Staging — Internal validation\n" +
                    "2. Production\n\n" +
                    "Answer with one or more numbers separated by commas as the next message here, or reply to this message in your own words.",
                    interruptedDelivery.Delivery.Content);
                Assert.Equal(ChannelPresentationKind.Question,
                    interruptedDelivery.Delivery.Presentation!.Kind);
                Assert.True(interruptedDelivery.Delivery.Presentation.Question!.AllowMultiple);
                Assert.True(
                    interruptedDelivery.Delivery.Presentation.Question.AllowCustomResponse);

                await ExecuteAsync(connectionString,
                    "UPDATE channel_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE id=@id",
                    interruptedDelivery.Id);
                Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", interruptedDelivery.Id));
                Assert.Equal("indeterminate", await ScalarAsync<string>(connectionString,
                    "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                    interruptedDelivery.Id));

                var denied = Envelope("m3", "stranger", "not allowed");
                await inbox.ReceiveAsync(account, denied, CancellationToken.None);
                var deniedId = await AssertRefusedAtIngressAsync(connectionString, accountId, "message:m3");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(2, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM runs WHERE conversation_id=@id", conversation.Id));

                await EnqueueResponseAsync(connectionString, deniedId, "early rejection race probe");
                var racedDelivery = Require(await outbox.ClaimAsync(CancellationToken.None));
                await outbox.ApplyRejectionAsync(account, racedDelivery.Id, -9,
                    "Cloak rejected the send.", "exact", CancellationToken.None);
                await outbox.CompleteAsync(racedDelivery,
                    new(ChannelSendOutcome.Indeterminate), CancellationToken.None);
                Assert.Equal("rejected", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", racedDelivery.Id));
                Assert.Equal("rejected", await ScalarAsync<string>(connectionString,
                    "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id",
                    racedDelivery.Id));

                var noAuthAccountId = Guid.NewGuid();
                await ExecuteAsync(connectionString, """
                    INSERT INTO channel_accounts (
                        id, state_namespace, name, type, configuration,
                        authentication_state, enabled)
                    VALUES (@id, @owner, 'No-auth adapter', 'no-auth-test', '{}'::jsonb,
                            'not_required', TRUE);
                    """, noAuthAccountId, owner.Id);
                var noAuthAccount = new ChannelAccountContext(
                    noAuthAccountId, owner.Id, "no-auth-test",
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));
                await AddTestRouteAsync(connectionString, owner.Id, noAuthAccountId, null, "room", allowedUser: "user");
                await inbox.ReceiveAsync(noAuthAccount, new(
                    "message:unscoped", "message", "group", new(null, "room", null),
                    "user", null, "unscoped", null, "hello", DateTime.UtcNow),
                    CancellationToken.None);
                var noAuthEventId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM channel_inbound_events WHERE account_id=@id", noAuthAccountId);
                await EnqueueResponseAsync(connectionString, noAuthEventId, "provider-neutral response");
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
                    factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
                    factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
                    NullLogger<ChannelInboxWorker>.Instance);
                var account = new ChannelAccountContext(
                    accountId, owner.Id, CloakChannelAdapter.Type,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { }));
                var command = Envelope("new-1", "allowed", null) with
                {
                    Kind = "command",
                    CommandName = "new"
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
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
                    Envelope("status", "allowed", null) with { Kind = "command", CommandName = "status" },
                    CancellationToken.None);
                var status = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(status, CancellationToken.None);
                Assert.Equal("command_status", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", status.Id));

                await inbox.ReceiveAsync(account,
                    Envelope("denied-command", "stranger", null) with { Kind = "command", CommandName = "help" },
                    CancellationToken.None);
                await AssertRefusedAtIngressAsync(connectionString, accountId, "message:denied-command");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));

                await inbox.ReceiveAsync(account,
                    Envelope("cancel", "allowed", null) with { Kind = "command", CommandName = "cancel" },
                    CancellationToken.None);
                var cancel = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(cancel, CancellationToken.None);
                Assert.Equal("cancelled", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM runs WHERE id=@id", runId));
                Assert.Equal("command_run_cancelled", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", cancel.Id));

                await inbox.ReceiveAsync(account,
                    Envelope("model", "allowed", "alternate-model") with { Kind = "command", CommandName = "model" },
                    CancellationToken.None);
                var model = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(model, CancellationToken.None);
                Assert.Equal("command_model_selected", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", model.Id));
                Assert.Equal("alternate-model", await ScalarAsync<string>(connectionString,
                    "SELECT selected_model FROM conversations WHERE id=@id", conversation.Id));

                await inbox.ReceiveAsync(account,
                    Envelope("think", "allowed", "default") with { Kind = "command", CommandName = "think" },
                    CancellationToken.None);
                var think = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(think, CancellationToken.None);
                Assert.Equal("command_thinking_selected", await ScalarAsync<string>(connectionString,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", think.Id));

                await outbox.ProjectResponsesAsync(CancellationToken.None);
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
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
                    Kind = "command",
                    CommandName = "new",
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                    factory.Services.GetRequiredService<ChannelCommandService>(),
                    attachmentIngress,
                    factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
                    factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                    factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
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
                await AssertRefusedAtIngressAsync(connectionString, accountId, "message:denied-attachment");
                Assert.Null(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(0, plugin.DownloadCount);

                var mutationService = factory.Services
                    .GetRequiredService<ChannelMessageMutationService>();
                var racedEdit = Envelope("attachment-edit-race", "allowed", "old text") with
                {
                    Attachments =
                    [
                        new("old-native-file", "old.txt", "file", "text/plain", null,
                            new("server", "channel", null))
                    ]
                };
                await inbox.ReceiveAsync(account, racedEdit, CancellationToken.None);
                var staleReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await attachmentIngress.StageAsync(
                    staleReceipt, conversation.Id, conversation.AgentId,
                    CancellationToken.None);
                await mutationService.ReceiveAsync(account, new(
                    "message_edit:attachment-edit-race:v2", "edit",
                    "attachment-edit-race", "server", "channel", "new text",
                    [new("old-native-file", "new.txt", "file", "text/plain")]),
                    CancellationToken.None);
                var downloadsBeforeStaleReceipt = plugin.DownloadCount;
                await worker.ProcessAsync(staleReceipt, CancellationToken.None);
                // The obsolete generation is rejected before native download or
                // managed-copy publication; the revised claim downloads its file.
                Assert.Equal(downloadsBeforeStaleReceipt, plugin.DownloadCount);
                Assert.Equal("received", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", staleReceipt.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM message_attachments WHERE source_channel_event_id=@id",
                    staleReceipt.Id));
                var revisedReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(staleReceipt.Id, revisedReceipt.Id);
                Assert.Equal(1, revisedReceipt.TurnRevision);
                Assert.Equal("new text", revisedReceipt.Content);
                Assert.Equal("old-native-file", Assert.Single(revisedReceipt.Attachments).NativeId);
                Assert.Equal("new.txt", Assert.Single(revisedReceipt.Attachments).FileName);
                await worker.ProcessAsync(revisedReceipt, CancellationToken.None);
                var revisedRunId = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", revisedReceipt.Id);
                Assert.Equal("new text", await ScalarAsync<string>(connectionString,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", revisedRunId));
                Assert.Equal("new.txt", await ScalarAsync<string>(connectionString, """
                    SELECT original_file_name
                    FROM message_attachments
                    WHERE source_channel_event_id=@id AND message_id IS NOT NULL;
                    """, revisedReceipt.Id));
                await ExecuteAsync(connectionString, """
                    UPDATE runs SET status='cancelled', completed_at=clock_timestamp()
                    WHERE id=@id;
                    UPDATE message_attachments
                    SET message_id=NULL, ordinal=NULL, attached_at=NULL
                    WHERE source_channel_event_id=(
                        SELECT id FROM channel_inbound_events WHERE run_id=@id);
                    """, revisedRunId, owner.Id);
                await attachmentIngress.DiscardAsync(revisedReceipt, CancellationToken.None);
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM message_attachments WHERE source_channel_event_id=@id", revisedReceipt.Id));
                // This fixture deliberately unbound an admitted row with RAW SQL.
                // Its expired processing receipt is not authorization to delete it;
                // use the current source-only generation for this owned setup.
                Assert.True(await attachmentIngress.DiscardExceptAsync(new(owner.Id, accountId, revisedReceipt.Id,
                    await ScalarAsync<long>(connectionString, "SELECT source_mutation_revision FROM channel_inbound_events WHERE id=@id", revisedReceipt.Id)),
                    [], CancellationToken.None));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM message_attachments WHERE source_channel_event_id=@id", revisedReceipt.Id));

                var stagedDelete = Envelope("attachment-delete-race", "allowed", "delete me") with
                {
                    Attachments =
                    [
                        new("delete-native-file", "delete.txt", "file", "text/plain", null,
                            new("server", "channel", null))
                    ]
                };
                await inbox.ReceiveAsync(account, stagedDelete, CancellationToken.None);
                var deleteReceipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await attachmentIngress.StageAsync(
                    deleteReceipt, conversation.Id, conversation.AgentId,
                    CancellationToken.None);
                await mutationService.ReceiveAsync(account, new(
                    "message_delete:attachment-delete-race", "delete",
                    "attachment-delete-race", "server", "channel"),
                    CancellationToken.None);
                Assert.Equal("ignored", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", deleteReceipt.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM message_attachments WHERE source_channel_event_id=@id",
                    deleteReceipt.Id));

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
                Assert.Equal(4, plugin.DownloadCount);
                Assert.Equal(plugin.Bytes, await File.ReadAllBytesAsync(Path.Combine(
                    factory.Services.GetRequiredService<WorkspaceSettings>()
                        .EnsureAgentWorkspace(conversation.OwnerUserId, conversation.AgentId),
                    relative.Replace('/', Path.DirectorySeparatorChar))));

                plugin.Bytes = new byte[checked((int)AttachmentLimits.MaxFileBytes + 1)];
                var downloadsBeforeLimitAttempt = plugin.DownloadCount;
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
                // Files over the per-file limit no longer fail the message (docs/channels.md): each is
                // skipped by name, nothing is staged, no refusal reply is sent, and the message goes on
                // to admission: here it waits, still received, behind this conversation's earlier queued turn.
                Assert.Equal("received", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_inbound_events WHERE id=@id", excessiveReceipt.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM message_attachments WHERE source_channel_event_id=@id",
                    excessiveReceipt.Id));
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_outbox WHERE source_event_id=@id",
                    excessiveReceipt.Id));
                Assert.Equal(downloadsBeforeLimitAttempt + 3, plugin.DownloadCount);
                Assert.Equal(7, plugin.DownloadCount);
                Assert.Single(Directory.GetDirectories(Path.Combine(
                    factory.Services.GetRequiredService<WorkspaceSettings>()
                        .EnsureAgentWorkspace(conversation.OwnerUserId, conversation.AgentId),
                    "inbox")));

                await ExecuteAsync(connectionString,
                    "DELETE FROM channel_inbound_events WHERE account_id=@id", accountId);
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
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
                var observed = DateTime.UtcNow.AddHours(1);
                var unavailable = new ChannelTopologyEvent(
                    "topology:delete", "conversation_unavailable", "server", "channel",
                    null, null, observed);
                await store.ReceiveAsync(account, unavailable, CancellationToken.None);
                await store.ReceiveAsync(account, unavailable, CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.Equal("conversation_unavailable", await ScalarAsync<string>(
                    connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                var conversationObservedAt = await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId);
                Assert.Equal(observed.Ticks / 10, conversationObservedAt.Ticks / 10);
                Assert.Equal(1L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_topology_events WHERE account_id=@id",
                    accountId));

                await store.ReceiveAsync(account, new(
                    "topology:scope-return", "scope_available", "server", null,
                    null, null, observed.AddSeconds(1)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.Equal("conversation_unavailable", await ScalarAsync<string>(
                    connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                Assert.Equal(conversationObservedAt, await ScalarAsync<DateTime>(
                    connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId));

                await store.ReceiveAsync(account, new(
                    "topology:return", "conversation_available", "server", "channel",
                    null, null, observed.AddSeconds(2)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.True(await IsNullAsync(connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                await store.ApplyAsync(new(Guid.NewGuid(), accountId,
                        unavailable with
                        {
                            EventKey = "topology:equal-delete",
                            OccurredAt = observed.AddSeconds(2)
                        }, 1),
                    CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                await store.ApplyAsync(new(Guid.NewGuid(), accountId,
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
                    await ClaimTopologyAsync(store, accountId),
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
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));

                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET native_other_blocker='view_permission_missing',
                        native_other_observed_at=clock_timestamp()
                    WHERE id=@id;
                    """, bindingId);
                var viewObservedAt = await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId);
                await store.ReceiveAsync(account, new(
                    "topology:view-parent-return", "conversation_available", "server",
                    "channel", null, null, observed.AddMinutes(1)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.Equal("view_permission_missing", await ScalarAsync<string>(
                    connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                Assert.Equal(viewObservedAt, await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId));

                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET native_other_blocker=NULL,native_other_observed_at=NULL,
                        native_type_matches=FALSE,native_type_observed_at=clock_timestamp()
                    WHERE id=@id;
                    """, bindingId);
                var typeObservedAt = await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId);
                await store.ReceiveAsync(account, new(
                    "topology:type-parent-change", "conversation_changed", "server",
                    "channel", null, null, observed.AddMinutes(2)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.Equal("conversation_type_mismatch", await ScalarAsync<string>(
                    connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                Assert.Equal(typeObservedAt, await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId));

                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET native_thread_id='thread'
                    WHERE id=@id;
                    """, bindingId);
                await ApplyFullVisibilityForFixtureAsync(connectionString, owner.Id, accountId,
                    "thread", false, "conversation_type_mismatch", observed.AddSeconds(4));
                var threadTypeObservedAt = await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_type_observed_at FROM channel_bindings WHERE id=@id", bindingId);
                await store.ReceiveAsync(account, new(
                    "topology:unrelated-thread-return", "subconversation_changed", "server",
                    "channel", "thread", null, observed.AddSeconds(4)),
                    CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.Equal("conversation_type_mismatch", await ScalarAsync<string>(
                    connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                Assert.Equal(threadTypeObservedAt, await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_observed_at FROM channel_bindings WHERE id=@id", bindingId));
                await store.ReceiveAsync(account, new(
                    "topology:thread-delete", "subconversation_unavailable", "server", "channel",
                    "thread", null, observed.AddSeconds(5)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.Equal("conversation_type_mismatch", await ScalarAsync<string>(
                    connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                var childObservedAt = await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_subconversation_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId);

                await store.ReceiveAsync(account, new(
                    "topology:parent-observed", "conversation_changed", "server", "channel",
                    null, null, observed.AddSeconds(6)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.Equal(childObservedAt, await ScalarAsync<DateTime>(connectionString,
                    "SELECT native_subconversation_observed_at FROM channel_bindings WHERE id=@id",
                    bindingId));

                await store.ReceiveAsync(account, new(
                    "topology:thread-return", "subconversation_changed", "server", "channel",
                    "thread", null, observed.AddSeconds(7)), CancellationToken.None);
                await store.ApplyAsync(
                    await ClaimTopologyAsync(store, accountId),
                    CancellationToken.None);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                await ApplyFullVisibilityForFixtureAsync(connectionString, owner.Id, accountId,
                    "thread", true, null, observed.AddSeconds(8));
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));

                await store.ReceiveAsync(account, new(
                    "topology:without-timestamp", "scope_changed", "server", null,
                    null, null, null), CancellationToken.None);
                var timestamped = await ClaimTopologyAsync(store, accountId);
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

        [PostgreSqlFact]
        public async Task CloakBindingVisibilityTargetsAndSnapshotsAreBoundedAndExact()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"cloak-visibility-{Guid.NewGuid():N}",
                "Cloak Visibility"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id);
                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET native_conversation_available=FALSE,
                        native_conversation_observed_at=clock_timestamp()
                    WHERE id=@id;
                    """, bindingId);

                var targets = await CloakRuntimeHost.ReadBindingTargetsAsync(
                    connectionString, CancellationToken.None);
                var accountTargets = targets[accountId];
                Assert.False(accountTargets.Overflowed);
                var target = Assert.Single(accountTargets.Targets);
                Assert.Equal("server", target.ScopeId);
                Assert.Equal("channel", target.ConversationId);
                Assert.Equal("group", target.ConversationKind);
                Assert.Equal("single", target.RoutingMode);
                Assert.Equal("text", target.ChannelMode);

                var account = new ChannelAccountContext(
                    accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var topology = factory.Services.GetRequiredService<ChannelTopologyStore>();
                var observed = DateTime.UtcNow.AddMinutes(1);
                await CloakRuntimeHost.ApplyBindingVisibilityAsync(
                    connectionString, account,
                    new([
                        new("server", "channel", null, true, null),
                        new("server", "not-configured", null, false,
                            "conversation_unavailable")
                    ], observed), CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.True(await IsNullAsync(connectionString,
                    "SELECT native_availability_reason FROM channel_bindings WHERE id=@id",
                    bindingId));
                Assert.Equal(observed.Ticks / 10,
                    (await ScalarAsync<DateTime>(connectionString,
                        "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                        bindingId)).Ticks / 10);

                await CloakRuntimeHost.ApplyBindingVisibilityAsync(
                    connectionString, account,
                    new([
                        new("server", "channel", null, false, "visibility_unknown")
                    ], observed.AddSeconds(1)), CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.Equal(observed.Ticks / 10,
                    (await ScalarAsync<DateTime>(connectionString,
                        "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                        bindingId)).Ticks / 10);

                await CloakRuntimeHost.ApplyBindingVisibilityAsync(
                    connectionString, account,
                    new([
                        new("server", "channel", null, false,
                            "conversation_unavailable")
                    ], observed.AddSeconds(-1)), CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));

                await topology.ApplyAsync(new(
                        Guid.NewGuid(), accountId,
                        new("topology:ordered-delete", "conversation_unavailable",
                            "server", "channel", null, null, observed.AddSeconds(2)), 1),
                    CancellationToken.None);
                Assert.False(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                await CloakRuntimeHost.ApplyBindingVisibilityAsync(
                    connectionString, account,
                    new([new("server", "channel", null, true, null)],
                        observed.AddSeconds(3)), CancellationToken.None);
                await topology.ApplyAsync(new(
                        Guid.NewGuid(), accountId,
                        new("topology:stale-delete", "conversation_unavailable",
                            "server", "channel", null, null, observed.AddSeconds(2.5)), 1),
                    CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.Equal(observed.AddSeconds(3).Ticks / 10,
                    (await ScalarAsync<DateTime>(connectionString,
                        "SELECT native_observed_at FROM channel_bindings WHERE id=@id",
                        bindingId)).Ticks / 10);

                await ExecuteAsync(connectionString,
                    "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", bindingId);
                await CloakRuntimeHost.ApplyBindingVisibilityAsync(
                    connectionString, account,
                    new([
                        new("server", "channel", null, false,
                            "conversation_unavailable")
                    ], observed.AddSeconds(1)), CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT native_available FROM channel_bindings WHERE id=@id", bindingId));
                Assert.DoesNotContain(accountId,
                    await CloakRuntimeHost.ReadBindingTargetsAsync(
                        connectionString, CancellationToken.None));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task CloakConfigurationQueriesStopAtOverflowDetectionRows()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"cloak-config-bounds-{Guid.NewGuid():N}",
                "Cloak Configuration Bounds"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT indexrelid::regclass::text, pg_get_indexdef(indexrelid),
                               pg_get_expr(indpred, indrelid)
                        FROM pg_index
                        WHERE indexrelid IN (
                            'channel_bindings_enabled_account_idx'::regclass,
                            'channel_bindings_forum_runtime_idx'::regclass,
                            'channel_bindings_voice_runtime_idx'::regclass,
                            'channel_allowed_users_enabled_binding_idx'::regclass)
                        ORDER BY indexrelid::regclass::text;
                        """, connection);
                    await using var reader = await command.ExecuteReaderAsync();
                    var indexes = new Dictionary<string, (string Definition, string Predicate)>();
                    while (await reader.ReadAsync())
                        indexes.Add(reader.GetString(0), (reader.GetString(1), reader.GetString(2)));
                    Assert.Equal(4, indexes.Count);
                    Assert.Contains("(account_id, owner_user_id, id)",
                        indexes["channel_bindings_enabled_account_idx"].Definition,
                        StringComparison.Ordinal);
                    Assert.Equal("enabled",
                        indexes["channel_bindings_enabled_account_idx"].Predicate);
                    Assert.Contains("(account_id, owner_user_id, id)",
                        indexes["channel_bindings_forum_runtime_idx"].Definition,
                        StringComparison.Ordinal);
                    Assert.Contains("(channel_mode = 'text'::text)",
                        indexes["channel_bindings_forum_runtime_idx"].Predicate,
                        StringComparison.Ordinal);
                    Assert.Contains("(routing_mode = 'subconversation'::text)",
                        indexes["channel_bindings_forum_runtime_idx"].Predicate,
                        StringComparison.Ordinal);
                    Assert.Contains("(account_id, owner_user_id, id)",
                        indexes["channel_bindings_voice_runtime_idx"].Definition,
                        StringComparison.Ordinal);
                    Assert.Contains("(channel_mode = 'voice'::text)",
                        indexes["channel_bindings_voice_runtime_idx"].Predicate,
                        StringComparison.Ordinal);
                    Assert.Contains("(routing_mode = 'single'::text)",
                        indexes["channel_bindings_voice_runtime_idx"].Predicate,
                        StringComparison.Ordinal);
                    Assert.Contains("(binding_id, owner_user_id, id)",
                        indexes["channel_allowed_users_enabled_binding_idx"].Definition,
                        StringComparison.Ordinal);
                    Assert.Equal("enabled",
                        indexes["channel_allowed_users_enabled_binding_idx"].Predicate);
                }
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(
                    connectionString, owner.Id, accountId, bindingId,
                    conversation.AgentId, conversation.Id,
                    routingMode: "subconversation");

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        WITH generated AS MATERIALIZED (
                            SELECT gen_random_uuid() AS conversation_id,
                                   generate_series(1, 100) AS ordinal
                        ), inserted AS (
                            INSERT INTO conversations (
                                id, owner_user_id, agent_id, title)
                            SELECT conversation_id, @owner, @agent,
                                   'Overflow conversation ' || ordinal
                            FROM generated
                            RETURNING id
                        )
                        INSERT INTO channel_bindings (
                            id, owner_user_id, account_id, agent_id, conversation_id,
                            display_name, conversation_kind, native_scope_id,
                            native_conversation_id, routing_mode, channel_mode, enabled)
                        SELECT gen_random_uuid(), @owner, @account, @agent, id,
                               'Overflow forum', 'group', 'server', id::text,
                               'subconversation', 'text', TRUE
                        FROM inserted;
                        """, connection);
                    command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("agent", conversation.AgentId);
                    command.Parameters.AddWithValue("account", accountId);
                    await command.ExecuteNonQueryAsync();
                }

                var forumTargets = (await CloakRuntimeHost.ReadForumTargetsAsync(
                    connectionString, CancellationToken.None))[accountId];
                Assert.True(forumTargets.Overflowed);
                Assert.Equal(
                    CloakBridgeConfigurationLimits.MaxTargets,
                    forumTargets.Targets.Count);
                var bindingTargets = (await CloakRuntimeHost.ReadBindingTargetsAsync(
                    connectionString, CancellationToken.None))[accountId];
                Assert.True(bindingTargets.Overflowed);
                Assert.Equal(CloakBridgeConfigurationLimits.MaxTargets,
                    bindingTargets.Targets.Count);

                await ExecuteAsync(connectionString, """
                    UPDATE channel_bindings
                    SET routing_mode='single', channel_mode='voice'
                    WHERE account_id=@id;
                    """, accountId);
                await ResetResolvedTargetsForFixtureAsync(connectionString, owner.Id, accountId);
                var voiceTargets = (await CloakRuntimeHost.ReadVoiceConfigurationsAsync(
                    connectionString, CancellationToken.None))[accountId];
                Assert.True(voiceTargets.TargetsOverflowed);
                Assert.Equal(CloakBridgeConfigurationLimits.MaxTargets,
                    voiceTargets.Targets.Count);

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE channel_bindings
                        SET enabled=FALSE
                        WHERE account_id=@account AND id<>@binding;
                        UPDATE channel_bindings
                        SET routing_mode='single', channel_mode='voice'
                        WHERE id=@binding;
                        """, connection);
                    command.Parameters.AddWithValue("account", accountId);
                    command.Parameters.AddWithValue("binding", bindingId);
                    await command.ExecuteNonQueryAsync();
                }

                var voice = (await CloakRuntimeHost.ReadVoiceConfigurationsAsync(
                    connectionString, CancellationToken.None))[accountId];
                Assert.False(voice.TargetsOverflowed);
                var target = Assert.Single(voice.Targets);
                Assert.Equal("server", target.ScopeId);
                Assert.Equal("channel", target.ConversationId);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        [PostgreSqlFact]
        public async Task CloakRuntimeConnectionTimestampTracksTheCurrentReadyEpoch()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"cloak-runtime-epoch-{Guid.NewGuid():N}",
                "Cloak Runtime Epoch"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(
                    connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(
                    accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));

                await CloakRuntimeHost.WriteStatusAsync(
                    connectionString, account, "starting", null, null,
                    "prior diagnostic", CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString, """
                    SELECT connected_at IS NULL
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId));
                await CloakRuntimeHost.WriteStatusAsync(
                    connectionString, account, "ready", "bot", "Harness", null,
                    CancellationToken.None);
                var first = await ScalarAsync<DateTime>(connectionString, """
                    SELECT connected_at
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId);
                await CloakRuntimeHost.WriteRuntimeWarningAsync(
                    connectionString, account, "non-terminal warning",
                    CancellationToken.None);
                Assert.Equal("ready", await ScalarAsync<string>(connectionString, """
                    SELECT status
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId));
                Assert.Equal(first, await ScalarAsync<DateTime>(connectionString, """
                    SELECT connected_at
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId));
                await CloakRuntimeHost.WriteStatusAsync(
                    connectionString, account, "ready", null, null,
                    "non-terminal warning", CancellationToken.None);
                Assert.Equal(first, await ScalarAsync<DateTime>(connectionString, """
                    SELECT connected_at
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId));

                await CloakRuntimeHost.WriteStatusAsync(
                    connectionString, account, "reconnecting", null, null,
                    "transport reconnecting", CancellationToken.None);
                Assert.True(await ScalarAsync<bool>(connectionString, """
                    SELECT connected_at IS NULL
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId));
                await CloakRuntimeHost.WriteRuntimeWarningAsync(
                    connectionString, account, "recovery warning", CancellationToken.None);
                Assert.Equal("reconnecting", await ScalarAsync<string>(connectionString, """
                    SELECT status
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId));
                await Task.Delay(10);
                await CloakRuntimeHost.WriteStatusAsync(
                    connectionString, account, "ready", null, null, null,
                    CancellationToken.None);
                Assert.True(await ScalarAsync<DateTime>(connectionString, """
                    SELECT connected_at
                    FROM channel_account_runtime WHERE account_id=@id;
                    """, accountId) > first);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
