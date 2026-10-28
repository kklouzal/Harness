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
        NpgsqlTransaction? transaction,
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

    internal sealed record Event(UserNotification? Notification, bool AttentionChanged)
    {
        internal bool InvalidatesAttention => AttentionChanged || Notification?.Kind == "needs_input";
    }

    internal sealed class Subscription : IDisposable
    {
        private readonly UserNotificationBroadcaster _owner;
        private readonly Guid _ownerUserId;
        private readonly Guid _id;
        private int _droppedAttention;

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
        catch (CryptographicException)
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
        catch (CryptographicException)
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
        app.MapGet("/api/notifications/state", GetStateAsync);
        app.MapGet("/api/notifications/events", StreamAsync);
        // Bounded owned protocol (AttentionPages). Versioned routes fail closed on an
        // older server instead of silently returning the complete legacy array.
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

    private static async Task<IResult> GetStatePageAsync(
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        AttentionCursor? cursor = null;
        Guid? agentId = null, conversationId = null;
        foreach (var (name, values) in context.Request.Query)
        {
            if (values.Count != 1 || values[0] is not { Length: > 0 } value)
                return Results.BadRequest(new { error = "Each attention query field must appear once with a value." });
            switch (name)
            {
                case "cursor" when AttentionCursor.TryParse(value, out var position):
                    cursor = position;
                    break;
                case "agentId" when Guid.TryParseExact(value, "D", out var agent):
                    agentId = agent;
                    break;
                case "conversationId" when Guid.TryParseExact(value, "D", out var conversation):
                    conversationId = conversation;
                    break;
                case "cursor" or "agentId" or "conversationId":
                    return Results.BadRequest(new { error = $"The attention {name} is malformed." });
                default:
                    return Results.BadRequest(new { error = "The attention query has an unsupported field." });
            }
        }
        return Results.Ok(await AttentionPages.ReadAsync(configuration.GetConnectionString("Postgres"),
            currentIdentity.User.Id, cursor, agentId, conversationId, cancellationToken));
    }

    private static Task StreamAsync(
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime lifetime,
        UserNotificationBroadcaster broadcaster) =>
        StreamSubscriptionAsync(context, lifetime, broadcaster, currentIdentity, token => WriteAttentionAsync(context.Response,
            ReadPendingQuestionsAsync(configuration.GetConnectionString("Postgres"), currentIdentity.User.Id, token), token));

    // The bounded protocol never reads questions here: each attention change, the initial
    // connection and drop recovery send one constant invalidation and the client rereads its page.
    private static Task StreamInvalidationsAsync(
        HttpContext context,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime lifetime,
        UserNotificationBroadcaster broadcaster) =>
        StreamSubscriptionAsync(context, lifetime, broadcaster, currentIdentity, token => WriteEventAsync(context.Response,
            "attention-invalidated", new { protocol = AttentionPages.Protocol }, token));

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

    internal static Task StreamEventsAsync(HttpResponse response,
        UserNotificationBroadcaster.Subscription subscription,
        Func<CancellationToken, Task<IReadOnlyList<PendingUserQuestion>>> readAttention,
        CancellationToken cancellationSignal, TimeProvider clock) =>
        StreamEventsAsync(response, subscription,
            token => WriteAttentionAsync(response, readAttention(token), token), cancellationSignal, clock);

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
                    read = subscription.Reader.ReadAsync(cancellationToken).AsTask();
                }
                if (heartbeat.IsCompleted)
                {
                    if (!await heartbeat) break;
                    // A drop callback can finish after the reader has drained the
                    // queue. Recover that invalidation even if no more events arrive.
                    if (subscription.ConsumeDroppedAttention())
                        await publishAttention(cancellationToken);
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
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var serialize = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(hashtextextended(@endpoint, 0));
            DELETE FROM web_push_subscriptions
            WHERE endpoint=@endpoint AND owner_user_id<>@owner;
            SELECT id FROM users WHERE id=@owner FOR UPDATE;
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
            WHERE delivery.subscription_id=@subscription
              AND delivery.event_id=event.id
              AND delivery.delivered_at IS NULL AND delivery.abandoned_at IS NULL
              AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                    AND NOT @needs_input)
                OR (event.kind='turn_completed' AND NOT @turn_completed)
                OR (event.kind IN ('turn_failed', 'turn_cancelled')
                    AND NOT @turn_failed));
            """, connection, transaction))
        {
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

    private static async Task WriteAttentionAsync(
        HttpResponse response,
        Task<IReadOnlyList<PendingUserQuestion>> questions,
        CancellationToken cancellationToken) =>
        await WriteEventAsync(response, "attention-state", new { pendingQuestions = await questions },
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

internal sealed class UserNotificationWorker(
    IConfiguration configuration,
    DatabaseInitializationReadiness readiness,
    UserNotificationBroadcaster broadcaster,
    WebPushSettings settings,
    ILogger<UserNotificationWorker> logger) : BackgroundService
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
    private readonly WebPushTransport? _push = settings.Enabled ? new(settings) : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                    await EnqueueDueRemindersAsync(stoppingToken);
                    await PublishEventsAsync(stoppingToken);
                    if (_push is not null) await DeliverPushAsync(stoppingToken);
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
        finally { _push?.Dispose(); }
    }

    public override void Dispose()
    {
        base.Dispose();
        // An active loop retains its signing/client resources until its finally
        // joins. Never-started or completed services have no outstanding borrow.
        // .NET 10 starts ExecuteAsync through Task.Run with the stopping token, so a
        // service stopped before the thread pool ran it completes canceled without
        // entering ExecuteAsync or its finally; release on completion in that case.
        // Transport disposal is idempotent if the loop's finally released it first.
        var execution = ExecuteTask;
        if (execution is null || execution.IsCompleted) _push?.Dispose();
        else if (_push is { } push)
            _ = execution.ContinueWith(static (_, state) => ((WebPushTransport)state!).Dispose(), push,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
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
        foreach (var notification in await ReadNotificationsAsync(ids, cancellationToken))
            broadcaster.Publish(notification.OwnerUserId, notification);
    }

    private async Task<IReadOnlyList<UserNotification>> ReadNotificationsAsync(
        IReadOnlyCollection<long> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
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
            WHERE event.id=ANY(@ids)
            ORDER BY event.created_at, event.id;
            """;
        var notifications = new List<UserNotification>(ids.Count);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            notifications.Add(new(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.GetString(7),
                reader.GetString(8), reader.GetDateTime(9)));
        return notifications;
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
              AND ((event.kind IN ('needs_input', 'needs_input_reminder')
                    AND subscription.notify_needs_input)
                OR (event.kind='turn_completed'
                    AND subscription.notify_turn_completed)
                OR (event.kind IN ('turn_failed', 'turn_cancelled')
                    AND subscription.notify_turn_failed))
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
        var notifications = (await ReadNotificationsAsync(
                deliveries.Select(delivery => delivery.EventId).Distinct().ToArray(),
                cancellationToken))
            .ToDictionary(notification => notification.Id);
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
                await MarkDeliveryAsync(delivery.EventId, delivery.SubscriptionId,
                    succeeded: true, abandon: false, null, cancellationToken);
            }
            catch (PushServiceClientException exception) when (
                exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                await DeleteExpiredSubscriptionAsync(delivery.SubscriptionId, cancellationToken);
            }
            catch (PushServiceClientException exception) when (
                IsPermanentPushRejection(exception.StatusCode))
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                    "Web Push service permanently rejected event {EventId} with {StatusCode}",
                    delivery.EventId, exception.StatusCode);
                await MarkDeliveryAsync(delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, abandon: true,
                    "Push service permanently rejected delivery.", cancellationToken);
            }
            catch (Exception exception) when (
                exception is CryptographicException or FormatException or ArgumentException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Invalid Web Push subscription {SubscriptionId}: {ErrorType}",
                    delivery.SubscriptionId, exception.GetType().Name);
                await MarkDeliveryAsync(delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, abandon: true,
                    "Push subscription is invalid.", cancellationToken);
            }
            catch (Exception exception) when (
                exception is PushServiceClientException or HttpRequestException or TaskCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Web Push delivery failed for event {EventId}: {ErrorType}",
                    delivery.EventId, exception.GetType().Name);
                await MarkDeliveryAsync(delivery.EventId, delivery.SubscriptionId,
                    succeeded: false, abandon: false,
                    "Push service delivery failed.", cancellationToken);
            }
        }
    }

    private async Task MarkDeliveryAsync(long eventId, Guid subscriptionId, bool succeeded,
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
            WHERE event_id=@event AND subscription_id=@subscription
              AND delivered_at IS NULL AND abandoned_at IS NULL;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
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

    private static int RemainingTimeToLive(UserNotification notification)
    {
        var maximum = notification.Kind.StartsWith("needs_input", StringComparison.Ordinal)
            ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1);
        var remaining = maximum - (DateTime.UtcNow - notification.CreatedAt.ToUniversalTime());
        return Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, (int)maximum.TotalSeconds);
    }
}
