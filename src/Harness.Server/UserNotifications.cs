using System.Collections.Concurrent;
using System.Net;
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
        NpgsqlTransaction? transaction,
        Guid ownerUserId,
        Guid conversationId,
        Guid? executionId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH cleared AS (
                DELETE FROM pending_user_questions
                WHERE owner_user_id=@owner AND conversation_id=@conversation
                  AND (NOT @require_execution OR tool_execution_id=@execution)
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
    DateTime CreatedAt)
{
    internal object PushPayload() => new
    {
        kind = Kind,
        title = Kind switch
        {
            "needs_input" => $"{AgentName} needs your input",
            "needs_input_reminder" => $"{AgentName} is still waiting",
            "turn_failed" => $"Turn failed · {ConversationTitle}",
            "turn_cancelled" => $"Turn cancelled · {ConversationTitle}",
            _ => $"Turn complete · {ConversationTitle}"
        },
        body = Kind switch
        {
            "needs_input" => $"Open {ConversationTitle} to answer the question.",
            "needs_input_reminder" => $"A question in {ConversationTitle} has waited 15 minutes.",
            "turn_failed" => $"{AgentName} could not complete the turn.",
            "turn_cancelled" => $"{AgentName}'s turn was cancelled.",
            _ => $"{AgentName} finished responding."
        },
        tag = Kind.StartsWith("needs_input", StringComparison.Ordinal)
            ? $"harness-question-{QuestionExecutionId:N}"
            : $"harness-run-{RunId:N}",
        conversationId = ConversationId,
        agentId = AgentId,
        url = $"/?agent={AgentId:D}&conversation={ConversationId:D}",
        createdAt = CreatedAt
    };
}

internal sealed class UserNotificationBroadcaster : IDisposable
{
    internal const int MaxSubscribersPerOwner = 8;
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<Event>>> _owners = [];
    private int _disposed;

    internal Subscription? Subscribe(Guid ownerUserId)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        var owner = _owners.GetOrAdd(ownerUserId, _ => []);
        if (owner.Count >= MaxSubscribersPerOwner) return null;
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<Event>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        });
        return owner.TryAdd(id, channel)
            ? new Subscription(this, ownerUserId, id, channel.Reader)
            : null;
    }

    internal void Publish(Guid ownerUserId, UserNotification notification) =>
        Broadcast(ownerUserId, new(notification, false));

    internal void NotifyAttentionChanged(Guid ownerUserId) =>
        Broadcast(ownerUserId, new(null, true));

    private void Broadcast(Guid ownerUserId, Event value)
    {
        if (!_owners.TryGetValue(ownerUserId, out var owner)) return;
        foreach (var channel in owner.Values) channel.Writer.TryWrite(value);
    }

    private void Unsubscribe(Guid ownerUserId, Guid id)
    {
        if (!_owners.TryGetValue(ownerUserId, out var owner)
            || !owner.TryRemove(id, out var channel)) return;
        channel.Writer.TryComplete();
        if (owner.IsEmpty) _owners.TryRemove(new(ownerUserId, owner));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var owner in _owners.Values)
            foreach (var channel in owner.Values) channel.Writer.TryComplete();
        _owners.Clear();
    }

    internal sealed record Event(UserNotification? Notification, bool AttentionChanged);

    internal sealed class Subscription(
        UserNotificationBroadcaster owner,
        Guid ownerUserId,
        Guid id,
        ChannelReader<Event> reader) : IDisposable
    {
        internal ChannelReader<Event> Reader { get; } = reader;
        public void Dispose() => owner.Unsubscribe(ownerUserId, id);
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
        if (DecodeBase64Url(publicKey)?.Length != 65 || DecodeBase64Url(privateKey)?.Length != 32)
            throw new InvalidOperationException("Web Push VAPID keys are invalid.");
        if (!Uri.TryCreate(subject, UriKind.Absolute, out var subjectUri)
            || subjectUri.Scheme is not ("https" or "mailto"))
            throw new InvalidOperationException("WebPush:Subject must be an absolute https: or mailto: URI.");
        return new(true, publicKey, privateKey, subject);
    }

    internal static byte[]? DecodeBase64Url(string? value)
    {
        if (string.IsNullOrEmpty(value) || value != value.Trim()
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
}

internal static class UserNotificationEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static void MapUserNotifications(this WebApplication app)
    {
        app.MapGet("/api/notifications/state", GetStateAsync);
        app.MapGet("/api/notifications/events", StreamAsync);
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
    }

    private static async Task<IResult> GetStateAsync(
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken) =>
        Results.Ok(new
        {
            pendingQuestions = await ReadPendingQuestionsAsync(
                configuration.GetConnectionString("Postgres"), currentIdentity.User.Id,
                cancellationToken)
        });

    private static async Task StreamAsync(
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime lifetime,
        UserNotificationBroadcaster broadcaster)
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
        try
        {
            await context.Response.WriteAsync("retry: 2000\n\n", cancellationToken);
            await WriteAttentionAsync(context.Response, await ReadPendingQuestionsAsync(
                configuration.GetConnectionString("Postgres"), currentIdentity.User.Id,
                cancellationToken), cancellationToken);
            using var heartbeatTimer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            var read = subscription.Reader.ReadAsync(cancellationToken).AsTask();
            var heartbeat = heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
            while (!cancellationToken.IsCancellationRequested)
            {
                _ = await Task.WhenAny(read, heartbeat);
                if (read.IsCompleted)
                {
                    var item = await read;
                    if (item.Notification is not null)
                        await WriteEventAsync(context.Response, "notification",
                            item.Notification, cancellationToken);
                    if (item.AttentionChanged || item.Notification is not null)
                        await WriteAttentionAsync(context.Response, await ReadPendingQuestionsAsync(
                            configuration.GetConnectionString("Postgres"), currentIdentity.User.Id,
                            cancellationToken), cancellationToken);
                    read = subscription.Reader.ReadAsync(cancellationToken).AsTask();
                }
                if (heartbeat.IsCompleted)
                {
                    if (!await heartbeat) break;
                    await context.Response.WriteAsync(": keepalive\n\n", cancellationToken);
                    await context.Response.BodyWriter.FlushAsync(cancellationToken);
                    heartbeat = heartbeatTimer.WaitForNextTickAsync(cancellationToken).AsTask();
                }
            }
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or IOException or ChannelClosedException)
        {
            // Expected when a browser disconnects or the application stops.
        }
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
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        if (!await PendingUserQuestionStore.ClearAsync(
                connection, null, currentIdentity.User.Id, conversationId,
                executionId, cancellationToken))
            return Results.NotFound();
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.NoContent();
    }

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
            VALUES (@id, @owner, @endpoint, @p256dh, @auth,
                    @needs_input, @turn_completed, @turn_failed)
            ON CONFLICT (owner_user_id, endpoint) DO UPDATE
            SET p256dh=EXCLUDED.p256dh, auth=EXCLUDED.auth,
                notify_needs_input=EXCLUDED.notify_needs_input,
                notify_turn_completed=EXCLUDED.notify_turn_completed,
                notify_turn_failed=EXCLUDED.notify_turn_failed,
                updated_at=clock_timestamp()
            RETURNING id;
            """;
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        command.Parameters.AddWithValue("endpoint", endpoint!.AbsoluteUri);
        command.Parameters.AddWithValue("p256dh", request.P256dh);
        command.Parameters.AddWithValue("auth", request.Auth);
        command.Parameters.AddWithValue("needs_input", request.NotifyNeedsInput);
        command.Parameters.AddWithValue("turn_completed", request.NotifyTurnCompleted);
        command.Parameters.AddWithValue("turn_failed", request.NotifyTurnFailed);
        var id = (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
        return Results.Ok(new { id });
    }

    private static async Task<IResult> DeleteSubscriptionAsync(
        Guid subscriptionId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM web_push_subscriptions WHERE id=@id AND owner_user_id=@owner",
            connection);
        command.Parameters.AddWithValue("id", subscriptionId);
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 0
            ? Results.NotFound()
            : Results.NoContent();
    }

    internal static bool TryValidateSubscription(
        SavePushSubscriptionRequest request,
        out Uri? endpoint,
        out string? error)
    {
        endpoint = null;
        error = null;
        if (!Uri.TryCreate(request.Endpoint, UriKind.Absolute, out endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps || !IsKnownPushHost(endpoint.Host)
            || !endpoint.IsDefaultPort || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !string.IsNullOrEmpty(endpoint.Fragment) || endpoint.AbsoluteUri.Length > 4096)
        {
            error = "The browser returned an unsupported push endpoint.";
            return false;
        }
        if (WebPushSettings.DecodeBase64Url(request.P256dh)?.Length != 65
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

    internal static async Task<IReadOnlyList<PendingUserQuestion>> ReadPendingQuestionsAsync(
        string? connectionString,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT q.conversation_id, c.agent_id, q.run_id, q.tool_execution_id,
                   c.title, a.name, q.created_at, q.reminder_due_at
            FROM pending_user_questions q
            JOIN conversations c ON c.id=q.conversation_id
              AND c.owner_user_id=q.owner_user_id
            JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            WHERE q.owner_user_id=@owner
            ORDER BY q.created_at, q.tool_execution_id;
            """;
        var result = new List<PendingUserQuestion>();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.GetGuid(3), reader.GetString(4), reader.GetString(5),
                reader.GetDateTime(6), reader.GetDateTime(7)));
        return result;
    }

    private static Task WriteAttentionAsync(
        HttpResponse response,
        IReadOnlyList<PendingUserQuestion> questions,
        CancellationToken cancellationToken) =>
        WriteEventAsync(response, "attention-state", new { pendingQuestions = questions },
            cancellationToken);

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
            throw new OperationCanceledException(cancellationToken);
    }
}

internal sealed record SavePushSubscriptionRequest(
    string Endpoint,
    string P256dh,
    string Auth,
    bool NotifyNeedsInput = true,
    bool NotifyTurnCompleted = true,
    bool NotifyTurnFailed = true);

internal sealed class UserNotificationWorker(
    IConfiguration configuration,
    DatabaseInitializationReadiness readiness,
    UserNotificationBroadcaster broadcaster,
    WebPushSettings settings,
    ILogger<UserNotificationWorker> logger) : BackgroundService
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
    private readonly PushServiceClient? _pushClient = CreateClient(settings);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EnqueueDueRemindersAsync(stoppingToken);
                await PublishEventsAsync(stoppingToken);
                if (_pushClient is not null) await DeliverPushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "User notification worker iteration failed");
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private async Task EnqueueDueRemindersAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            WITH due AS (
                UPDATE pending_user_questions
                SET reminded_at=clock_timestamp()
                WHERE reminded_at IS NULL AND reminder_due_at <= clock_timestamp()
                RETURNING owner_user_id, conversation_id, run_id, tool_execution_id
            )
            INSERT INTO user_notification_events (
                owner_user_id, conversation_id, run_id, question_execution_id, kind)
            SELECT owner_user_id, conversation_id, run_id, tool_execution_id,
                   'needs_input_reminder'
            FROM due
            ON CONFLICT (run_id, kind) WHERE run_id IS NOT NULL DO NOTHING;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task PublishEventsAsync(CancellationToken cancellationToken)
    {
        const string claimSql = """
            WITH claimed AS (
                SELECT id FROM user_notification_events
                WHERE published_at IS NULL ORDER BY created_at, id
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
        var ids = new List<long>();
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = new NpgsqlCommand(claimSql, connection, transaction);
            command.Parameters.AddWithValue("push_enabled", settings.Enabled);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetInt64(0));
            await reader.DisposeAsync();
            await transaction.CommitAsync(cancellationToken);
        }
        foreach (var id in ids)
        {
            var notification = await ReadNotificationAsync(id, cancellationToken);
            if (notification is null) continue;
            broadcaster.Publish(notification.OwnerUserId, notification);
        }
        if (ids.Count > 0) await CleanupAsync(cancellationToken);
    }

    private async Task<UserNotification?> ReadNotificationAsync(
        long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT event.id, event.owner_user_id, event.kind, event.conversation_id,
                   conversation.agent_id, event.run_id,
                   event.question_execution_id, conversation.title, agent.name,
                   event.created_at
            FROM user_notification_events event
            JOIN conversations conversation ON conversation.id=event.conversation_id
              AND conversation.owner_user_id=event.owner_user_id
            JOIN agents agent ON agent.id=conversation.agent_id
              AND agent.owner_user_id=conversation.owner_user_id
            WHERE event.id=@id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.GetString(7),
                reader.GetString(8), reader.GetDateTime(9))
            : null;
    }

    private async Task DeliverPushAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            WITH expired AS (
                UPDATE web_push_deliveries delivery
                SET abandoned_at=clock_timestamp(), last_error='Notification expired.'
                FROM user_notification_events event
                WHERE event.id=delivery.event_id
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
            WHERE delivery.delivered_at IS NULL AND delivery.abandoned_at IS NULL
              AND delivery.next_attempt_at <= clock_timestamp()
              AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                    AND event.created_at >= clock_timestamp() - interval '24 hours')
                OR (event.kind NOT IN ('needs_input', 'needs_input_reminder')
                    AND event.created_at >= clock_timestamp() - interval '1 hour'))
              AND (event.kind NOT IN ('needs_input', 'needs_input_reminder')
                   OR EXISTS (
                       SELECT 1 FROM pending_user_questions question
                       WHERE question.conversation_id=event.conversation_id
                         AND question.owner_user_id=event.owner_user_id
                         AND question.tool_execution_id=event.question_execution_id))
            ORDER BY delivery.next_attempt_at, delivery.event_id, delivery.subscription_id
            LIMIT 10;
            """;
        var deliveries = new List<(long EventId, Guid SubscriptionId, string Endpoint,
            string P256dh, string Auth)>();
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                deliveries.Add((reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4)));
        }
        foreach (var delivery in deliveries)
        {
            var notification = await ReadNotificationAsync(delivery.EventId, cancellationToken);
            if (notification is null) continue;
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
                await _pushClient!.RequestPushMessageDeliveryAsync(
                    subscription, message, cancellationToken);
                await MarkDeliveryAsync(delivery.EventId, delivery.SubscriptionId,
                    succeeded: true, null, cancellationToken);
            }
            catch (PushServiceClientException exception) when (
                exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                await DeleteExpiredSubscriptionAsync(delivery.SubscriptionId, cancellationToken);
            }
            catch (Exception exception) when (
                exception is PushServiceClientException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning("Web Push delivery failed for event {EventId}: {ErrorType}",
                    delivery.EventId, exception.GetType().Name);
                await MarkDeliveryAsync(delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, "Push service delivery failed.", cancellationToken);
            }
        }
    }

    private async Task MarkDeliveryAsync(long eventId, Guid subscriptionId, bool succeeded,
        string? error, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE web_push_deliveries
            SET attempts=attempts + 1,
                delivered_at=CASE WHEN @succeeded THEN clock_timestamp() ELSE NULL END,
                abandoned_at=CASE WHEN NOT @succeeded AND attempts + 1 >= 5
                                  THEN clock_timestamp() ELSE NULL END,
                next_attempt_at=CASE WHEN @succeeded THEN next_attempt_at ELSE
                    clock_timestamp() + make_interval(secs => LEAST(900,
                        15 * power(2, attempts)::integer)) END,
                last_error=@error
            WHERE event_id=@event AND subscription_id=@subscription
              AND delivered_at IS NULL AND abandoned_at IS NULL;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("subscription", subscriptionId);
        command.Parameters.AddWithValue("succeeded", succeeded);
        command.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task DeleteExpiredSubscriptionAsync(
        Guid subscriptionId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM web_push_subscriptions WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", subscriptionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            DELETE FROM user_notification_events
            WHERE created_at < clock_timestamp() - interval '30 days';
            """, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PushServiceClient? CreateClient(WebPushSettings settings)
    {
        if (!settings.Enabled) return null;
        var authentication = new VapidAuthentication(
            settings.PublicKey!, settings.PrivateKey!)
        {
            Subject = settings.Subject
        };
        return new PushServiceClient(new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        })
        {
            AutoRetryAfter = false,
            DefaultTimeToLive = 3600,
            DefaultAuthentication = authentication,
            DefaultAuthenticationScheme = VapidAuthenticationScheme.Vapid
        };
    }

    private static int RemainingTimeToLive(UserNotification notification)
    {
        var maximum = notification.Kind.StartsWith("needs_input", StringComparison.Ordinal)
            ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1);
        var remaining = maximum - (DateTime.UtcNow - notification.CreatedAt.ToUniversalTime());
        return Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, (int)maximum.TotalSeconds);
    }
}
