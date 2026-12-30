using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Npgsql;

internal sealed record PendingUserQuestion(
    Guid ConversationId,
    Guid AgentId,
    Guid RunId,
    Guid ExecutionId,
    string ConversationTitle,
    string AgentName,
    DateTime CreatedAt,
    DateTime ReminderDueAt);

internal static class PendingUserQuestionStore
{
    internal static async Task<bool> ClearAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        Guid? executionId,
        CancellationToken cancellationToken,
        Guid? executionScopeId = null)
    {
        const string sql = """
            WITH cleared AS (
                DELETE FROM pending_user_questions
                WHERE owner_user_id=@owner AND conversation_id=@conversation
                  AND (NOT @require_execution OR tool_execution_id=@execution)
                  AND (NOT @require_scope OR EXISTS (SELECT 1 FROM runs r
                      WHERE r.id=pending_user_questions.run_id AND r.execution_scope_id=@scope))
                RETURNING tool_execution_id
            ), discarded_notifications AS (
                DELETE FROM user_notification_events event USING cleared
                WHERE event.owner_user_id=@owner
                  AND event.question_execution_id=cleared.tool_execution_id
            )
            SELECT EXISTS (SELECT 1 FROM cleared);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("require_execution", executionId is not null);
        command.Parameters.AddWithValue("require_scope", executionScopeId is not null);
        command.Parameters.AddWithValue("scope", executionScopeId ?? Guid.Empty);
        command.Parameters.AddWithValue("execution", executionId ?? Guid.Empty);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}

internal sealed record UserNotification(
    long Id,
    [property: JsonIgnore] Guid OwnerUserId,
    string Kind,
    Guid ConversationId,
    Guid AgentId,
    Guid? RunId,
    Guid? QuestionExecutionId,
    string ConversationTitle,
    string AgentName,
    DateTime CreatedAt,
    Guid? DeviceConfirmationId = null,
    // About the agent's heartbeat: its report, or (turn_failed) that it was switched off after a series of failures.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Heartbeat = false)
{
    // DeviceConfirmationId: a needs_input that waits for a device confirmation (docs/design/device-protections.md), so the page
    // says it needs approval. The push payload below does not carry it: the OS only ever shows fixed text.
    // Identifiers only (spec 17.3): the OS and the push service hold whatever is sent, so no conversation or agent
    // name leaves here. The worker shows fixed text and the page resolves the rest after authorizing the account.
    internal object PushPayload() => new
    {
        kind = Kind,
        tag = Kind.StartsWith("needs_input", StringComparison.Ordinal)
            ? $"harness-question-{QuestionExecutionId:N}"
            : $"harness-run-{RunId:N}",
        conversationId = ConversationId,
        agentId = AgentId,
        url = $"/?agent={AgentId:D}&conversation={ConversationId:D}",
        createdAt = CreatedAt
    };
}

/// <summary>What a companion missed while it was not connected: the newest published event, and each event it has not had, newest first.</summary>
internal sealed record MissedNotifications(long LastEventId, IReadOnlyList<MissedNotification> Events);

internal sealed record MissedNotification(long Id, string Kind, Guid? QuestionExecutionId);

internal static class UserNotificationReader
{
    /// <summary>A question or device confirmation that still waits for the person: nothing else about it is worth telling later.</summary>
    internal const string StillWaitingSql = """
        (event.device_confirmation_id IS NULL AND EXISTS (
            SELECT 1 FROM pending_user_questions question
            WHERE question.conversation_id=event.conversation_id
              AND question.owner_user_id=event.owner_user_id
              AND question.tool_execution_id=event.question_execution_id)
         OR EXISTS (
            SELECT 1 FROM device_action_confirmations confirmation
            WHERE confirmation.id=event.device_confirmation_id
              AND confirmation.owner_user_id=event.owner_user_id
              AND confirmation.status='pending' AND confirmation.expires_at > clock_timestamp()))
        """;

    internal static async Task<IReadOnlyList<UserNotification>> ReadAsync(
        string connectionString, Guid ownerUserId, long[] ids, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT event.id, event.owner_user_id, event.kind, event.conversation_id,
                   conversation.agent_id, event.run_id,
                   event.question_execution_id, conversation.title, agent.name,
                   event.created_at, event.device_confirmation_id, {AgentHeartbeat.ConversationSql("event.conversation_id")}
            FROM user_notification_events event
            JOIN conversations conversation ON conversation.id=event.conversation_id
              AND conversation.owner_user_id=event.owner_user_id
            JOIN agents agent ON agent.id=conversation.agent_id
              AND agent.owner_user_id=conversation.owner_user_id
            WHERE event.owner_user_id=@owner AND event.id=ANY(@ids)
            ORDER BY event.created_at, event.id;
            """;
        var notifications = new List<UserNotification>(ids.Length);
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            notifications.Add(new(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.GetString(7),
                reader.GetString(8), reader.GetDateTime(9), reader.IsDBNull(10) ? null : reader.GetGuid(10), reader.GetBoolean(11)));
        return notifications;
    }

    /// <summary>
    /// The last day's events after <paramref name="lastEventId"/>. A null is a companion that has had none yet: it starts
    /// from now, so nothing counts as missed.
    /// </summary>
    internal static async Task<MissedNotifications> ReadMissedAsync(
        string connectionString, Guid ownerUserId, long? lastEventId, CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT COALESCE(MAX(id), 0) FROM user_notification_events WHERE owner_user_id=@owner AND published_at IS NOT NULL;
            SELECT event.id, event.kind, event.question_execution_id
            FROM user_notification_events event
            WHERE event.owner_user_id=@owner AND event.id > @last AND event.published_at IS NOT NULL
              AND event.created_at >= clock_timestamp() - interval '24 hours'
              AND (event.kind NOT IN ('needs_input', 'needs_input_reminder') OR {StillWaitingSql})
            ORDER BY event.id DESC;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("last", lastEventId ?? long.MaxValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var newest = reader.GetInt64(0);
        await reader.NextResultAsync(cancellationToken);
        var events = new List<MissedNotification>();
        while (await reader.ReadAsync(cancellationToken))
            events.Add(new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        return new(newest, events);
    }
}

/// <summary>The <c>channel-chatter</c> event: refetch this conversation's chatter item (docs/api.md).</summary>
internal sealed record ChannelChatterChange(Guid ConversationId, Guid EventId);

internal sealed class UserNotificationBroadcaster : IDisposable
{
    internal const int MaxSubscribersPerOwner = 8;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Dictionary<Guid, Channel<Event>>> _owners = [];
    private bool _disposed;

    internal Subscription? Subscribe(Guid ownerUserId)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (!_owners.TryGetValue(ownerUserId, out var owner))
                _owners.Add(ownerUserId, owner = []);
            if (owner.Count >= MaxSubscribersPerOwner) return null;
            var id = Guid.NewGuid();
            var subscription = new Subscription(this, ownerUserId, id);
            owner.Add(id, subscription.Channel);
            return subscription;
        }
    }

    internal void Publish(Guid ownerUserId, UserNotification notification) =>
        Broadcast(ownerUserId, new(notification, false));

    internal void NotifyAttentionChanged(Guid ownerUserId) =>
        Broadcast(ownerUserId, new(null, true));

    /// <summary>A conversation of the owner's list was created, changed or deleted (ConversationDirectoryListener).</summary>
    internal void NotifyConversationChanged(Guid ownerUserId, ConversationDirectoryChange change) =>
        Broadcast(ownerUserId, new(null, false, change));

    /// <summary>A channel chatter item of the conversation was recorded or changed (ChannelChatterNotifier).</summary>
    internal void NotifyChannelChatter(Guid ownerUserId, Guid conversationId, Guid eventId) =>
        Broadcast(ownerUserId, new(null, false, null, new(conversationId, eventId)));

    /// <summary>Conversation list changes may have been missed: every subscriber rereads its list.</summary>
    internal void NotifyConversationsResync()
    {
        Channel<Event>[] channels;
        lock (_gate) channels = [.. _owners.Values.SelectMany(owner => owner.Values)];
        foreach (var channel in channels) channel.Writer.TryWrite(new(null, false, ConversationDirectoryChange.Resync));
    }

    private void Broadcast(Guid ownerUserId, Event value)
    {
        Channel<Event>[] channels;
        lock (_gate)
        {
            if (!_owners.TryGetValue(ownerUserId, out var owner)) return;
            channels = [.. owner.Values];
        }
        foreach (var channel in channels) channel.Writer.TryWrite(value);
    }

    private void Unsubscribe(Guid ownerUserId, Guid id)
    {
        Channel<Event>? channel;
        lock (_gate)
        {
            if (!_owners.TryGetValue(ownerUserId, out var owner)
                || !owner.Remove(id, out channel)) return;
            if (owner.Count == 0) _owners.Remove(ownerUserId);
        }
        channel.Writer.TryComplete();
    }

    public void Dispose()
    {
        Channel<Event>[] channels;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            channels = [.. _owners.Values.SelectMany(owner => owner.Values)];
            _owners.Clear();
        }
        foreach (var channel in channels) channel.Writer.TryComplete();
    }

    internal sealed record Event(UserNotification? Notification, bool AttentionChanged, ConversationDirectoryChange? Conversation = null,
        ChannelChatterChange? Chatter = null)
    {
        internal bool InvalidatesAttention => AttentionChanged || Notification?.Kind == "needs_input";
    }

    internal sealed class Subscription : IDisposable
    {
        private readonly UserNotificationBroadcaster _owner;
        private readonly Guid _ownerUserId;
        private readonly Guid _id;
        private int _droppedAttention;
        private int _droppedConversations;
        // Every distinct dropped chatter change, sent again. Not only the first of each conversation: arrival order is not
        // item order (a score or a dormant-to-carried change names an item older than one recorded before it), and the
        // client rereads from the oldest held item it is told about. At most MaxDroppedChatter changes wait at once (the
        // Count check races with concurrent drop callbacks, so a few more can be kept); beyond that the client sees new
        // items on its next change or reconnect, as before.
        internal const int MaxDroppedChatter = 256;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ChannelChatterChange, byte> _droppedChatter = new();

        internal Subscription(UserNotificationBroadcaster owner, Guid ownerUserId, Guid id)
        {
            _owner = owner;
            _ownerUserId = ownerUserId;
            _id = id;
            Channel = System.Threading.Channels.Channel.CreateBounded<Event>(new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false
            }, dropped =>
            {
                if (dropped.InvalidatesAttention)
                    Interlocked.Exchange(ref _droppedAttention, 1);
                if (dropped.Conversation is not null)
                    Interlocked.Exchange(ref _droppedConversations, 1);
                if (dropped.Chatter is { } chatter && _droppedChatter.Count < MaxDroppedChatter)
                    _droppedChatter.TryAdd(chatter, 0);
            });
        }

        internal Channel<Event> Channel { get; }
        internal ChannelReader<Event> Reader => Channel.Reader;

        internal bool ShouldRefreshAttention(Event item)
        {
            // Consume before loading the snapshot. A concurrent dropped invalidation
            // stays dirty for the next read instead of being cleared after the query.
            var droppedAttention = ConsumeDroppedAttention();
            return droppedAttention || item.InvalidatesAttention;
        }

        internal bool ConsumeDroppedAttention() => Interlocked.Exchange(ref _droppedAttention, 0) != 0;

        // A dropped conversation list change is recovered as one resync, like a dropped attention change.
        internal bool ConsumeDroppedConversations() => Interlocked.Exchange(ref _droppedConversations, 0) != 0;

        // A change dropped while this runs stays for the next read or heartbeat.
        internal IReadOnlyList<ChannelChatterChange> ConsumeDroppedChatter()
        {
            var taken = new List<ChannelChatterChange>();
            foreach (var change in _droppedChatter.Keys)
                if (_droppedChatter.TryRemove(change, out _)) taken.Add(change);
            return taken;
        }

        public void Dispose() => _owner.Unsubscribe(_ownerUserId, _id);
    }
}

internal sealed record WebPushSettings(
    bool Enabled,
    string? PublicKey,
    string? PrivateKey,
    string? Subject)
{
    internal const int ReminderSeconds = 900;

    internal static WebPushSettings FromConfiguration(IConfiguration configuration)
    {
        static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var publicKey = Clean(configuration["WebPush:PublicKey"]);
        var privateKey = Clean(configuration["WebPush:PrivateKey"]);
        var subject = Clean(configuration["WebPush:Subject"]);
        if (publicKey is null && privateKey is null && subject is null)
            return new(false, null, null, null);
        if (publicKey is null || privateKey is null || subject is null)
            throw new InvalidOperationException(
                "WebPush:PublicKey, WebPush:PrivateKey, and WebPush:Subject must be configured together.");
        var publicKeyBytes = DecodeBase64Url(publicKey);
        var privateKeyBytes = DecodeBase64Url(privateKey);
        if (!IsMatchingP256KeyPair(publicKeyBytes, privateKeyBytes))
            throw new InvalidOperationException("Web Push VAPID keys are invalid.");
        if (!Uri.TryCreate(subject, UriKind.Absolute, out var subjectUri)
            || subjectUri.Scheme is not ("https" or "mailto"))
            throw new InvalidOperationException("WebPush:Subject must be an absolute https: or mailto: URI.");
        return new(true, publicKey, privateKey, subject);
    }

    internal static byte[]? DecodeBase64Url(string? value)
    {
        // The largest supported key is the 65-byte public point (88 padded
        // Base64 characters). Reject size before scanning/copying/decoding.
        if (string.IsNullOrEmpty(value) || value.Length > 88 || value != value.Trim()
            || value.Any(character => !char.IsAsciiLetterOrDigit(character)
                && character is not ('-' or '_' or '=')))
            return null;
        var padding = value.IndexOf('=');
        if (padding >= 0 && (value.Length - padding > 2
            || value[padding..].Any(character => character != '=')))
            return null;
        try
        {
            var normalized = value.Replace('-', '+').Replace('_', '/');
            normalized += new string('=', (4 - normalized.Length % 4) % 4);
            return Convert.FromBase64String(normalized);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static bool IsValidP256PublicKey(byte[]? value)
    {
        if (value is not { Length: 65 } || value[0] != 4) return false;
        try
        {
            using var key = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = value[1..33], Y = value[33..65] }
            });
            _ = key.ExportSubjectPublicKeyInfo();
            return true;
        }
        // Windows CNG can report an invalid named-curve import through a platform exception wrapping the crypto error.
        catch (Exception error) when (error is CryptographicException
            or PlatformNotSupportedException { InnerException: CryptographicException })
        {
            return false;
        }
    }

    private static bool IsMatchingP256KeyPair(byte[]? publicKey, byte[]? privateKey)
    {
        if (!IsValidP256PublicKey(publicKey) || privateKey is not { Length: 32 }) return false;
        try
        {
            using var key = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = privateKey
            });
            var derived = key.ExportParameters(false).Q;
            return derived.X is not null && derived.Y is not null
                && CryptographicOperations.FixedTimeEquals(derived.X, publicKey![1..33])
                && CryptographicOperations.FixedTimeEquals(derived.Y, publicKey[33..65]);
        }
        catch (Exception error) when (error is CryptographicException
            or PlatformNotSupportedException { InnerException: CryptographicException })
        {
            return false;
        }
    }
}

internal static class UserNotificationEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    internal const int MaxPushSubscriptionsPerOwner = 32;

    internal static void MapUserNotifications(this WebApplication app)
    {
        // Bounded owned protocol (AttentionPages). Versioned routes fail closed on an
        // older server instead of silently returning a complete question array.
        app.MapGet("/api/notifications/state/v2", GetStatePageAsync);
        app.MapGet("/api/notifications/events/v2", StreamInvalidationsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/pending-question",
            AttentionPages.GetPendingQuestionReceiptAsync);
        app.MapDelete("/api/conversations/{conversationId:guid}/pending-question/{executionId:guid}",
            DismissQuestionAsync);
        app.MapGet("/api/push/configuration", (WebPushSettings settings) => Results.Ok(new
        {
            available = settings.Enabled,
            publicKey = settings.PublicKey,
            reminderSeconds = WebPushSettings.ReminderSeconds,
            secureContextRequired = true
        }));
        app.MapPost("/api/push/subscriptions", SaveSubscriptionAsync);
        app.MapDelete("/api/push/subscriptions/{subscriptionId:guid}", DeleteSubscriptionAsync);
        app.MapPost("/api/push/subscriptions/{subscriptionId:guid}/test", TestSubscriptionAsync);
    }

    // One push to one of the account's own subscriptions, so a person can see that notifications reach this browser
    // without waiting for a real one. It creates no notification event: nothing is retried, recorded or shown in the app.
    private static async Task<IResult> TestSubscriptionAsync(
        Guid subscriptionId, HttpContext context, CurrentIdentity currentIdentity, AccountRateLimits limits,
        UserNotificationWorker worker, CancellationToken cancellationToken)
    {
        if (!limits.TryAcquire(context, "push-test", currentIdentity.User.Id.ToString("N")))
            return Results.Json(new { error = "Too many test notifications. Wait a minute and try again.", code = "rate_limited" },
                statusCode: StatusCodes.Status429TooManyRequests);
        return await worker.SendTestAsync(currentIdentity.User.Id, subscriptionId, cancellationToken) switch
        {
            PushTestOutcome.Sent => Results.NoContent(),
            PushTestOutcome.NotFound => Results.NotFound(new { error = "This browser's notification subscription is not saved for your account. Disable and enable desktop notifications again.", code = "subscription_not_found" }),
            PushTestOutcome.Expired => Results.Json(new { error = "The browser's push service no longer knows this subscription, so it was removed. Enable desktop notifications again.", code = "subscription_expired" },
                statusCode: StatusCodes.Status410Gone),
            PushTestOutcome.Rejected => Results.Json(new { error = "The browser's push service refused the notification. The server's Web Push (VAPID) keys may have changed: disable and enable desktop notifications again.", code = "push_rejected" },
                statusCode: StatusCodes.Status502BadGateway),
            PushTestOutcome.Unavailable => Results.Json(new { error = "Web Push is not configured on this Harness.", code = "push_unavailable" },
                statusCode: StatusCodes.Status409Conflict),
            _ => Results.Json(new { error = "The browser's push service could not be reached from Harness. Try again later.", code = "push_failed" },
                statusCode: StatusCodes.Status502BadGateway)
        };
    }

    private static async Task<IResult> GetStatePageAsync(
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        AttentionCursor? cursor = null;
        Guid? conversationId = null;
        foreach (var (name, values) in context.Request.Query)
        {
            if (values.Count != 1 || values[0] is not { Length: > 0 } value)
                return Results.BadRequest(new { error = "Each attention query field must appear once with a value." });
            switch (name)
            {
                case "cursor" when AttentionCursor.TryParse(value, out var position):
                    cursor = position;
                    break;
                case "conversationId" when Guid.TryParseExact(value, "D", out var conversation):
                    conversationId = conversation;
                    break;
                case "cursor" or "conversationId":
                    return Results.BadRequest(new { error = $"The attention {name} is malformed." });
                default:
                    return Results.BadRequest(new { error = "The attention query has an unsupported field." });
            }
        }
        return Results.Ok(await AttentionPages.ReadAsync(configuration.GetConnectionString("Postgres"),
            currentIdentity.User.Id, cursor, conversationId, cancellationToken));
    }

    // The bounded protocol never reads questions here: each attention change, the initial
    // connection and drop recovery send one constant invalidation and the client rereads its page.
    private static Task StreamInvalidationsAsync(
        HttpContext context,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime lifetime,
        UserNotificationBroadcaster broadcaster) =>
        StreamSubscriptionAsync(context, lifetime, broadcaster, currentIdentity,
            token => PublishInvalidationAsync(context.Response, token));

    internal static Task PublishInvalidationAsync(HttpResponse response, CancellationToken cancellationToken) =>
        WriteEventAsync(response, "attention-invalidated", new { protocol = AttentionPages.Protocol }, cancellationToken);

    private static async Task StreamSubscriptionAsync(
        HttpContext context,
        IHostApplicationLifetime lifetime,
        UserNotificationBroadcaster broadcaster,
        CurrentIdentity currentIdentity,
        Func<CancellationToken, Task> publishAttention)
    {
        using var subscription = broadcaster.Subscribe(currentIdentity.User.Id);
        if (subscription is null)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status503ServiceUnavailable,
                "Notification events are temporarily unavailable.");
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, lifetime.ApplicationStopping);
        var cancellationToken = cancellation.Token;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers.Append("X-Accel-Buffering", "no");
        await context.Response.StartAsync(cancellationToken);
        await StreamEventsAsync(context.Response, subscription, publishAttention,
            cancellationToken, TimeProvider.System);
    }

    // The HTTP owner retains the subscription/signal until this task returns.
    // Only this loop can cancel its private source, retaining the first receipt.
    internal static async Task StreamEventsAsync(HttpResponse response,
        UserNotificationBroadcaster.Subscription subscription,
        Func<CancellationToken, Task> publishAttention,
        CancellationToken cancellationSignal, TimeProvider clock)
    {
        using var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        var cancellationGate = new object();
        Task? firstCancellation = null;
        Task RequestCancellation()
        {
            lock (cancellationGate)
                return firstCancellation ??= cancellation.CancelAsync();
        }
        using var signalRegistration = cancellationSignal.Register(() => { _ = RequestCancellation(); });
        PeriodicTimer? heartbeatTimer = null;
        Task<UserNotificationBroadcaster.Event>? read = null;
        Task<bool>? heartbeat = null;
        Exception? primary = null;
        var expectedPrimary = false;
        try
        {
            await response.WriteAsync("retry: 2000\n\n", cancellationToken);
            await publishAttention(cancellationToken);
            heartbeatTimer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
            read = subscription.Reader.ReadAsync(cancellationToken).AsTask();
            heartbeat = heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
            while (!cancellationToken.IsCancellationRequested)
            {
                _ = await Task.WhenAny(read, heartbeat);
                if (read.IsCompleted)
                {
                    var item = await read;
                    if (item.Notification is not null)
                        await WriteEventAsync(response, "notification", item.Notification, cancellationToken);
                    if (subscription.ShouldRefreshAttention(item))
                        await publishAttention(cancellationToken);
                    if (item.Conversation is not null)
                        await WriteEventAsync(response, "conversations-changed", item.Conversation, cancellationToken);
                    if (item.Chatter is not null)
                        await WriteEventAsync(response, "channel-chatter", item.Chatter, cancellationToken);
                    if (subscription.ConsumeDroppedConversations())
                        await WriteEventAsync(response, "conversations-changed", ConversationDirectoryChange.Resync, cancellationToken);
                    foreach (var chatter in subscription.ConsumeDroppedChatter())
                        await WriteEventAsync(response, "channel-chatter", chatter, cancellationToken);
                    read = subscription.Reader.ReadAsync(cancellationToken).AsTask();
                }
                if (heartbeat.IsCompleted)
                {
                    if (!await heartbeat) break;
                    // A drop callback can finish after the reader has drained the
                    // queue. Recover that invalidation even if no more events arrive.
                    if (subscription.ConsumeDroppedAttention())
                        await publishAttention(cancellationToken);
                    if (subscription.ConsumeDroppedConversations())
                        await WriteEventAsync(response, "conversations-changed", ConversationDirectoryChange.Resync, cancellationToken);
                    foreach (var chatter in subscription.ConsumeDroppedChatter())
                        await WriteEventAsync(response, "channel-chatter", chatter, cancellationToken);
                    await response.WriteAsync(": keepalive\n\n", cancellationToken);
                    var flush = await response.BodyWriter.FlushAsync(cancellationToken);
                    if (flush.IsCanceled || flush.IsCompleted)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new IOException("The notification event stream closed while flushing.");
                    }
                    heartbeat = heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                }
            }
        }
        catch (Exception failure)
        {
            primary = failure;
            expectedPrimary = failure is IOException
                || failure is ChannelClosedException { InnerException: null }
                || failure is OperationCanceledException canceled
                    && cancellationToken.IsCancellationRequested && canceled.CancellationToken == cancellationToken;
        }
        finally
        {
            var waits = new Task?[] { read, heartbeat }.OfType<Task>()
                .Select(task => ObserveStreamWaitAsync(task, cancellationToken))
                // A repeated raw CancelAsync can finish before earlier callbacks.
                // Join the retained first receipt, including callback failures.
                .Append(RequestCancellation());
            Exception? outcome = null;
            try { await OwnedTaskSettlement.CancelAndJoinAsync(cancellation, waits, primary); }
            catch (Exception failure) { outcome = failure; }
            try { heartbeatTimer?.Dispose(); }
            catch (Exception cleanup)
            {
                outcome = outcome is null ? cleanup : new AggregateException(
                    "Notification event stream settlement and timer cleanup failed.", outcome, cleanup);
                expectedPrimary = false;
            }
            // A sole expected disconnect is quiet. Unexpected wait/callback or
            // timer failures retain this exact primary as part of their outcome.
            if (outcome is not null && !(expectedPrimary && ReferenceEquals(outcome, primary)))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(outcome).Throw();
        }
    }

    private static async Task ObserveStreamWaitAsync(Task task, CancellationToken cancellationToken)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException failure) when (cancellationToken.IsCancellationRequested
            && failure.CancellationToken == cancellationToken)
        { }
        catch (ChannelClosedException failure) when (failure.InnerException is null) { }
    }

    private static async Task<IResult> DismissQuestionAsync(
        Guid conversationId,
        Guid executionId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        AssistantDeltaBroadcaster deltaBroadcaster,
        UserNotificationBroadcaster notificationBroadcaster,
        CancellationToken cancellationToken)
    {
        await using (var ownerDb = await OwnerDb.ScopeAsync(
            configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken))
            if (!await PendingUserQuestionStore.ClearAsync(
                    ownerDb.Connection, ownerDb.Transaction, currentIdentity.User.Id, conversationId,
                    executionId, cancellationToken))
                return ApiErrors.NotFound("question");
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.NoContent();
    }

    // Rows of this owner whose endpoint another account has since claimed.
    internal const string RemoveSupersededSubscriptionsSql = """
        DELETE FROM web_push_subscriptions subscription
        WHERE subscription.owner_user_id=@owner AND NOT EXISTS (
            SELECT 1 FROM web_push_endpoint_claims claim
            WHERE claim.endpoint_sha256=sha256(convert_to(subscription.endpoint, 'UTF8'))
              AND claim.owner_user_id=subscription.owner_user_id)
        """;

    private static async Task<IResult> SaveSubscriptionAsync(
        SavePushSubscriptionRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        WebPushSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
            return Results.Json(new { error = "Web Push is not configured." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        if (!TryValidateSubscription(request, out var endpoint, out var error))
            return Results.BadRequest(new { error });
        const string sql = """
            INSERT INTO web_push_subscriptions (
                id, owner_user_id, endpoint, p256dh, auth,
                notify_needs_input, notify_turn_completed, notify_turn_failed)
            SELECT @id, @owner, @endpoint, @p256dh, @auth,
                   @needs_input, @turn_completed, @turn_failed
            WHERE EXISTS (
                      SELECT 1 FROM web_push_subscriptions
                      WHERE owner_user_id=@owner AND endpoint=@endpoint)
               OR (SELECT count(*) < @maximum
                   FROM web_push_subscriptions WHERE owner_user_id=@owner)
            ON CONFLICT (owner_user_id, endpoint) DO UPDATE
            SET p256dh=EXCLUDED.p256dh, auth=EXCLUDED.auth,
                notify_needs_input=EXCLUDED.notify_needs_input,
                notify_turn_completed=EXCLUDED.notify_turn_completed,
                notify_turn_failed=EXCLUDED.notify_turn_failed,
                updated_at=clock_timestamp()
            RETURNING id;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(
            configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // The claim's row lock serializes subscribers of one endpoint. A previous owner's row stops
        // delivering once the claim moves, and leaves in that owner's next worker pass.
        await using (var serialize = new NpgsqlCommand($"""
            INSERT INTO web_push_endpoint_claims (endpoint_sha256, owner_user_id)
            VALUES (sha256(convert_to(@endpoint, 'UTF8')), @owner)
            ON CONFLICT (endpoint_sha256) DO UPDATE
            SET owner_user_id=EXCLUDED.owner_user_id, updated_at=clock_timestamp();
            SELECT id FROM users WHERE id=@owner FOR NO KEY UPDATE;
            {RemoveSupersededSubscriptionsSql};
            """, connection, transaction))
        {
            serialize.Parameters.AddWithValue("endpoint", endpoint!.AbsoluteUri);
            serialize.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            await serialize.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        command.Parameters.AddWithValue("endpoint", endpoint!.AbsoluteUri);
        command.Parameters.AddWithValue("p256dh", request.P256dh);
        command.Parameters.AddWithValue("auth", request.Auth);
        command.Parameters.AddWithValue("needs_input", request.NotifyNeedsInput);
        command.Parameters.AddWithValue("turn_completed", request.NotifyTurnCompleted);
        command.Parameters.AddWithValue("turn_failed", request.NotifyTurnFailed);
        command.Parameters.AddWithValue("maximum", MaxPushSubscriptionsPerOwner);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        if (id is not Guid subscriptionId)
            return Results.Conflict(new
            {
                error = $"At most {MaxPushSubscriptionsPerOwner} browser subscriptions are allowed."
            });
        await using (var prune = new NpgsqlCommand("""
            DELETE FROM web_push_deliveries delivery
            USING user_notification_events event
            WHERE delivery.owner_user_id=@owner AND delivery.subscription_id=@subscription
              AND delivery.event_id=event.id
              AND delivery.delivered_at IS NULL AND delivery.abandoned_at IS NULL
              AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                    AND NOT @needs_input)
                OR (event.kind='turn_completed' AND NOT @turn_completed)
                OR (event.kind IN ('turn_failed', 'turn_cancelled')
                    AND NOT @turn_failed));
            """, connection, transaction))
        {
            prune.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            prune.Parameters.AddWithValue("subscription", subscriptionId);
            prune.Parameters.AddWithValue("needs_input", request.NotifyNeedsInput);
            prune.Parameters.AddWithValue("turn_completed", request.NotifyTurnCompleted);
            prune.Parameters.AddWithValue("turn_failed", request.NotifyTurnFailed);
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { id = subscriptionId });
    }

    private static async Task<IResult> DeleteSubscriptionAsync(
        Guid subscriptionId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(
            configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM web_push_subscriptions WHERE id=@id AND owner_user_id=@owner",
            ownerDb.Connection);
        command.Parameters.AddWithValue("id", subscriptionId);
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 0
            ? ApiErrors.NotFound("notification subscription")
            : Results.NoContent();
    }

    internal static bool TryValidateSubscription(
        SavePushSubscriptionRequest request,
        out Uri? endpoint,
        out string? error)
    {
        endpoint = null;
        error = null;
        if (string.IsNullOrEmpty(request.Endpoint) || request.Endpoint.Length > 4096
            || !Uri.TryCreate(request.Endpoint, UriKind.Absolute, out endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps || !IsKnownPushHost(endpoint.Host)
            || !endpoint.IsDefaultPort || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !string.IsNullOrEmpty(endpoint.Fragment) || endpoint.AbsoluteUri.Length > 4096)
        {
            error = "The browser returned an unsupported push endpoint.";
            return false;
        }
        if (!WebPushSettings.IsValidP256PublicKey(
                WebPushSettings.DecodeBase64Url(request.P256dh))
            || WebPushSettings.DecodeBase64Url(request.Auth)?.Length != 16)
        {
            error = "The browser returned invalid push encryption keys.";
            return false;
        }
        return true;
    }

    private static bool IsKnownPushHost(string host) =>
        host.Equals("fcm.googleapis.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("updates.push.services.mozilla.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("push.services.mozilla.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("web.push.apple.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".notify.windows.com", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteEventAsync(
        HttpResponse response,
        string name,
        object value,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync($"event: {name}\ndata: ", cancellationToken);
        await JsonSerializer.SerializeAsync(response.Body, value, value.GetType(), JsonOptions,
            cancellationToken);
        await response.WriteAsync("\n\n", cancellationToken);
        var flush = await response.BodyWriter.FlushAsync(cancellationToken);
        if (flush.IsCanceled || flush.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("The notification event stream closed while flushing.");
        }
    }
}

internal sealed record SavePushSubscriptionRequest(
    string Endpoint,
    string P256dh,
    string Auth,
    bool NotifyNeedsInput = true,
    bool NotifyTurnCompleted = true,
    bool NotifyTurnFailed = true);

// SDK 3.3.1 reads unsuccessful response bodies without a cancellation token.
// Harness uses only status/headers, so discard that body before SDK parsing.
// The caller owns this transport until every borrowed SDK operation is joined.
internal sealed class WebPushTransport : IDisposable
{
    private readonly HttpClient _http;
    private readonly VapidAuthentication _authentication;
    private readonly PushServiceClient _client;
    private int _disposed;

    internal WebPushTransport(WebPushSettings settings, HttpMessageHandler? handler = null)
    {
        var authentication = new VapidAuthentication(settings.PublicKey!, settings.PrivateKey!);
        HttpClient? http = null;
        HttpMessageHandler? responses = null;
        try
        {
            authentication.Subject = settings.Subject;
            responses = new HeadersOnlyResponses(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false });
            http = new HttpClient(responses) { Timeout = TimeSpan.FromSeconds(15) };
            _client = new PushServiceClient(http)
            {
                AutoRetryAfter = false,
                DefaultTimeToLive = 3600,
                DefaultAuthentication = authentication,
                DefaultAuthenticationScheme = VapidAuthenticationScheme.Vapid
            };
            _http = http;
            _authentication = authentication;
        }
        catch
        {
            http?.Dispose();
            if (http is null) responses?.Dispose();
            authentication.Dispose();
            throw;
        }
    }

    internal PushServiceClient Client
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _client;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _http.Dispose(); }
        finally { _authentication.Dispose(); }
    }

    private sealed class HeadersOnlyResponses(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            try
            {
                response.Content.Dispose();
                response.Content = new ByteArrayContent([]);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }
}

/// <summary>What one test push came to (<see cref="UserNotificationWorker.SendTestAsync"/>).</summary>
internal enum PushTestOutcome { Sent, Unavailable, NotFound, Expired, Rejected, Failed }

internal sealed class UserNotificationWorker(
    IConfiguration configuration,
    DatabaseInitializationReadiness readiness,
    UserNotificationBroadcaster broadcaster,
    WebPushSettings settings,
    ILogger<UserNotificationWorker> logger,
    HttpMessageHandler? pushHandler = null,
    CompanionDeviceRouter? companions = null) : BackgroundService
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
    private readonly WebPushTransport? _push = settings.Enabled ? new(settings, pushHandler) : null;
    // A test push is the one use of the transport outside the loop. It holds this gate while it sends, and whoever
    // releases the transport takes the gate first, so the transport is never released under a send (a send is bounded
    // by the transport's 15-second timeout) and no send starts after the release.
    private readonly SemaphoreSlim _testGate = new(1, 1);
    private readonly OwnerRotation _rotation = new();
    // Who releases the push transport: nobody yet, the loop (it entered first), or already released.
    private const int TransportUnclaimed = 0, TransportOwnedByLoop = 1, TransportReleased = 2;
    private int _transport;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Dispose released the transport before the loop got to run: it must not use it.
        // Dispose has cancelled the token by then, so this ends canceled as the loop would have.
        if (Interlocked.CompareExchange(ref _transport, TransportOwnedByLoop, TransportUnclaimed) != TransportUnclaimed)
            throw new OperationCanceledException(stoppingToken);
        try
        {
            await readiness.WaitAsync(stoppingToken);
            // Retention cleanup runs every six hours of process uptime (monotonic, so a wall-clock
            // step neither skips nor repeats it); the retention cutoff itself is database time.
            long? lastCleanup = null;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (var owner in _rotation.Order(
                                 await AccountDirectory.ActiveOwnersAsync(_connectionString, stoppingToken)))
                    {
                        _rotation.Served(owner);
                        await ProcessOwnerAsync(owner, stoppingToken);
                    }
                    if (lastCleanup is not { } last || System.Diagnostics.Stopwatch.GetElapsedTime(last) >= TimeSpan.FromHours(6))
                    {
                        await CleanupAsync(stoppingToken);
                        lastCleanup = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    if (logger.IsEnabled(LogLevel.Error)) logger.LogError(exception, "User notification worker iteration failed");
                }
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
        finally
        {
            ReleaseTransport();
        }
    }

    private void ReleaseTransport()
    {
        _testGate.Wait();
        try
        {
            Volatile.Write(ref _transport, TransportReleased);
            _push?.Dispose();
        }
        finally { _testGate.Release(); }
    }

    /// <summary>
    /// Sends one push to the owner's subscription and waits for the push service's answer. The payload names no
    /// conversation; the service worker shows its fixed test text for it. A subscription the push service has forgotten
    /// is removed, as a real delivery would remove it.
    /// </summary>
    internal async Task<PushTestOutcome> SendTestAsync(Guid ownerUserId, Guid subscriptionId, CancellationToken cancellationToken)
    {
        if (_push is null) return PushTestOutcome.Unavailable;
        var subscription = new PushSubscription();
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(
                "SELECT endpoint, p256dh, auth FROM web_push_subscriptions WHERE id=@id AND owner_user_id=@owner", ownerDb.Connection);
            command.Parameters.AddWithValue("id", subscriptionId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return PushTestOutcome.NotFound;
            subscription.Endpoint = reader.GetString(0);
            subscription.SetKey(PushEncryptionKeyName.P256DH, reader.GetString(1));
            subscription.SetKey(PushEncryptionKeyName.Auth, reader.GetString(2));
        }
        await _testGate.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _transport) == TransportReleased) return PushTestOutcome.Unavailable;
            var message = new PushMessage("{\"kind\":\"test\"}") { TimeToLive = 60, Urgency = PushMessageUrgency.High };
            await _push.Client.RequestPushMessageDeliveryAsync(subscription, message, cancellationToken);
            return PushTestOutcome.Sent;
        }
        catch (PushServiceClientException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            await DeleteExpiredSubscriptionAsync(ownerUserId, subscriptionId, cancellationToken);
            return PushTestOutcome.Expired;
        }
        catch (PushServiceClientException exception) when (IsPermanentPushRejection(exception.StatusCode))
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Web Push service rejected a test notification with {StatusCode}", exception.StatusCode);
            return PushTestOutcome.Rejected;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is PushServiceClientException
            or HttpRequestException or TaskCanceledException or CryptographicException or FormatException or ArgumentException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("A test notification could not be sent: {ErrorType}", exception.GetType().Name);
            return PushTestOutcome.Failed;
        }
        finally { _testGate.Release(); }
    }

    // The push transport is released before ExecuteTask completes, whichever way the service ends. A loop that
    // entered holds it until its finally, which runs before its task completes. .NET 10 starts ExecuteAsync through
    // Task.Run with the stopping token, so a service disposed before the thread pool ran it completes canceled
    // without entering ExecuteAsync: Dispose claims the transport first and releases it before returning, and a
    // loop that starts after that returns without touching it. Never-started services release it here too.
    public override void Dispose()
    {
        base.Dispose();
        if (Interlocked.CompareExchange(ref _transport, TransportReleased, TransportUnclaimed) == TransportUnclaimed)
            ReleaseTransport();
    }

    // One round trip for an owner with nothing due: enqueue due reminders, claim events to publish,
    // and read the deliveries due, all in that owner's transaction. Nothing is held across the pushes.
    private async Task ProcessOwnerAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string remindAndPublishSql = """
            WITH due AS (
                UPDATE pending_user_questions
                SET reminded_at=clock_timestamp()
                WHERE owner_user_id=@owner AND reminded_at IS NULL AND reminder_due_at <= clock_timestamp()
                RETURNING owner_user_id, conversation_id, run_id, tool_execution_id
            )
            INSERT INTO user_notification_events (
                owner_user_id, conversation_id, run_id, question_execution_id, kind)
            SELECT owner_user_id, conversation_id, run_id, tool_execution_id,
                   'needs_input_reminder'
            FROM due
            ON CONFLICT (run_id, kind) WHERE run_id IS NOT NULL DO NOTHING;

            WITH claimed AS (
                SELECT id FROM user_notification_events
                WHERE owner_user_id=@owner AND published_at IS NULL ORDER BY created_at, id
                FOR UPDATE SKIP LOCKED LIMIT 25
            ), deliveries AS (
                INSERT INTO web_push_deliveries (
                    event_id, subscription_id, owner_user_id)
                SELECT event.id, subscription.id, subscription.owner_user_id
                FROM claimed
                JOIN user_notification_events event ON event.id=claimed.id
                JOIN web_push_subscriptions subscription
                  ON subscription.owner_user_id=event.owner_user_id
                 AND @push_enabled
                 AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                       AND subscription.notify_needs_input)
                   OR (event.kind='turn_completed'
                       AND subscription.notify_turn_completed)
                   OR (event.kind IN ('turn_failed', 'turn_cancelled')
                       AND subscription.notify_turn_failed))
                ON CONFLICT DO NOTHING
            )
            UPDATE user_notification_events event
            SET published_at=clock_timestamp()
            FROM claimed WHERE event.id=claimed.id
            RETURNING event.id;
            """;
        const string dueDeliveriesSql = $"""
            WITH expired AS (
                UPDATE web_push_deliveries delivery
                SET abandoned_at=clock_timestamp(), last_error='Notification expired.'
                FROM user_notification_events event
                WHERE delivery.owner_user_id=@owner AND event.id=delivery.event_id
                  AND delivery.delivered_at IS NULL AND delivery.abandoned_at IS NULL
                  AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                        AND event.created_at < clock_timestamp() - interval '24 hours')
                    OR (event.kind NOT IN ('needs_input', 'needs_input_reminder')
                        AND event.created_at < clock_timestamp() - interval '1 hour'))
            )
            SELECT delivery.event_id, delivery.subscription_id,
                   subscription.endpoint, subscription.p256dh, subscription.auth
            FROM web_push_deliveries delivery
            JOIN web_push_subscriptions subscription
              ON subscription.id=delivery.subscription_id
             AND subscription.owner_user_id=delivery.owner_user_id
            JOIN user_notification_events event ON event.id=delivery.event_id
            WHERE delivery.owner_user_id=@owner
              AND delivery.delivered_at IS NULL AND delivery.abandoned_at IS NULL
              AND delivery.next_attempt_at <= clock_timestamp()
              AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                    AND event.created_at >= clock_timestamp() - interval '24 hours')
                OR (event.kind NOT IN ('needs_input', 'needs_input_reminder')
                    AND event.created_at >= clock_timestamp() - interval '1 hour'))
              AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                    AND subscription.notify_needs_input)
                OR (event.kind='turn_completed'
                    AND subscription.notify_turn_completed)
                OR (event.kind IN ('turn_failed', 'turn_cancelled')
                    AND subscription.notify_turn_failed))
              AND (event.kind NOT IN ('needs_input', 'needs_input_reminder') OR {UserNotificationReader.StillWaitingSql})
            ORDER BY delivery.next_attempt_at, delivery.event_id, delivery.subscription_id
            LIMIT 10;
            """;
        var sql = _push is null ? remindAndPublishSql
            : $"{UserNotificationEndpoints.RemoveSupersededSubscriptionsSql};\n{remindAndPublishSql}\n{dueDeliveriesSql}";
        var published = new List<long>();
        var deliveries = new List<(long EventId, Guid SubscriptionId, string Endpoint,
            string P256dh, string Auth)>();
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("push_enabled", settings.Enabled);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) published.Add(reader.GetInt64(0));
            if (await reader.NextResultAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken))
                    deliveries.Add((reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(4)));
            await reader.DisposeAsync();
            await ownerDb.CommitAsync(cancellationToken);
        }
        if (published.Count == 0 && deliveries.Count == 0) return;
        var notifications = (await UserNotificationReader.ReadAsync(_connectionString, ownerUserId,
                [.. published.Union(deliveries.Select(delivery => delivery.EventId))], cancellationToken))
            .ToDictionary(notification => notification.Id);
        foreach (var id in published)
            if (notifications.TryGetValue(id, out var notification))
            {
                broadcaster.Publish(ownerUserId, notification);
                companions?.Notify(notification);
            }
        await DeliverPushAsync(ownerUserId, deliveries, notifications, cancellationToken);
    }

    private async Task DeliverPushAsync(
        Guid ownerUserId,
        IReadOnlyList<(long EventId, Guid SubscriptionId, string Endpoint, string P256dh, string Auth)> deliveries,
        IReadOnlyDictionary<long, UserNotification> notifications,
        CancellationToken cancellationToken)
    {
        foreach (var delivery in deliveries)
        {
            if (!notifications.TryGetValue(delivery.EventId, out var notification)) continue;
            try
            {
                var subscription = new PushSubscription { Endpoint = delivery.Endpoint };
                subscription.SetKey(PushEncryptionKeyName.P256DH, delivery.P256dh);
                subscription.SetKey(PushEncryptionKeyName.Auth, delivery.Auth);
                var message = new PushMessage(JsonSerializer.Serialize(
                    notification.PushPayload(), new JsonSerializerOptions(JsonSerializerDefaults.Web)))
                {
                    TimeToLive = RemainingTimeToLive(notification),
                    Urgency = notification.Kind.StartsWith("needs_input", StringComparison.Ordinal)
                        ? PushMessageUrgency.High : PushMessageUrgency.Normal,
                    Topic = notification.Kind.StartsWith("needs_input", StringComparison.Ordinal)
                        ? $"{notification.ConversationId:N}" : null
                };
                await _push!.Client.RequestPushMessageDeliveryAsync(
                    subscription, message, cancellationToken);
                await MarkDeliveryAsync(ownerUserId, delivery.EventId, delivery.SubscriptionId,
                    succeeded: true, abandon: false, null, cancellationToken);
            }
            catch (PushServiceClientException exception) when (
                exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                await DeleteExpiredSubscriptionAsync(ownerUserId, delivery.SubscriptionId, cancellationToken);
            }
            catch (PushServiceClientException exception) when (
                IsPermanentPushRejection(exception.StatusCode))
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                    "Web Push service permanently rejected event {EventId} with {StatusCode}",
                    delivery.EventId, exception.StatusCode);
                await MarkDeliveryAsync(ownerUserId, delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, abandon: true,
                    "Push service permanently rejected delivery.", cancellationToken);
            }
            catch (Exception exception) when (
                exception is CryptographicException or FormatException or ArgumentException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Invalid Web Push subscription {SubscriptionId}: {ErrorType}",
                    delivery.SubscriptionId, exception.GetType().Name);
                await MarkDeliveryAsync(ownerUserId, delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, abandon: true,
                    "Push subscription is invalid.", cancellationToken);
            }
            catch (Exception exception) when (
                exception is PushServiceClientException or HttpRequestException or TaskCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Web Push delivery failed for event {EventId}: {ErrorType}",
                    delivery.EventId, exception.GetType().Name);
                await MarkDeliveryAsync(ownerUserId, delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, abandon: false,
                    "Push service delivery failed.", cancellationToken);
            }
        }
    }

    private async Task MarkDeliveryAsync(Guid ownerUserId, long eventId, Guid subscriptionId, bool succeeded,
        bool abandon, string? error, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE web_push_deliveries
            SET attempts=attempts + 1,
                delivered_at=CASE WHEN @succeeded THEN clock_timestamp() ELSE NULL END,
                abandoned_at=CASE WHEN NOT @succeeded AND (@abandon OR attempts + 1 >= 5)
                                  THEN clock_timestamp() ELSE NULL END,
                next_attempt_at=CASE WHEN @succeeded THEN next_attempt_at ELSE
                    clock_timestamp() + make_interval(secs => LEAST(900,
                        15 * power(2, attempts)::integer)) END,
                last_error=@error
            WHERE owner_user_id=@owner AND event_id=@event AND subscription_id=@subscription
              AND delivered_at IS NULL AND abandoned_at IS NULL;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("subscription", subscriptionId);
        command.Parameters.AddWithValue("succeeded", succeeded);
        command.Parameters.AddWithValue("abandon", abandon);
        command.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool IsPermanentPushRejection(HttpStatusCode statusCode)
    {
        var numeric = (int)statusCode;
        return numeric is >= 400 and < 500
            && statusCode is not (HttpStatusCode.RequestTimeout
                or HttpStatusCode.TooManyRequests);
    }

    private async Task DeleteExpiredSubscriptionAsync(
        Guid ownerUserId, Guid subscriptionId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "DELETE FROM web_push_subscriptions WHERE id=@id AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("id", subscriptionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Retention visits every account in any state (spec 8.3).
    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        foreach (var owner in await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand("""
                DELETE FROM user_notification_events
                WHERE owner_user_id=@owner AND created_at < clock_timestamp() - interval '30 days';
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    internal static int RemainingTimeToLive(UserNotification notification)
    {
        // A device confirmation expires within its timeout, so its push is not worth delivering later.
        var maximum = notification.DeviceConfirmationId is not null ? TimeSpan.FromSeconds(DeviceConfirmationService.MaxTimeoutSeconds)
            : notification.Kind.StartsWith("needs_input", StringComparison.Ordinal) ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1);
        var remaining = maximum - (DateTime.UtcNow - notification.CreatedAt.ToUniversalTime());
        return Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, (int)maximum.TotalSeconds);
    }
}
