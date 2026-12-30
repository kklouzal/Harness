using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

internal static class CompanionFrames
{
    // Absent and null both mean "none" for an optional field, as the Rust side omits them. Every
    // field the wire types declare non-nullable must be present: a frame missing one is rejected
    // rather than silently misread (specification section 13.1).
    internal static readonly JsonSerializerOptions ReadOptions = new()
    {
        RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static info =>
                {
                    if (info.Kind != JsonTypeInfoKind.Object) return;
                    foreach (var property in info.Properties)
                        if (!property.IsSetNullable) property.IsRequired = true;
                }
            }
        }
    };

    internal static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32
    };

    // The wire is {"type":"<name>", ...fields}, as the Rust side's internally tagged enum reads it.
    internal static byte[] Encode<T>(string type, T frame)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(frame, ReadOptions);
        var prefix = Encoding.UTF8.GetBytes($"{{\"type\":\"{type}\",");
        var message = new byte[prefix.Length + body.Length - 1];
        prefix.CopyTo(message, 0);
        body.AsSpan(1).CopyTo(message.AsSpan(prefix.Length));
        return message;
    }

    internal static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    // A name a person chose, on its way into another program's notification: one line of bounded length.
    internal static string ShownText(string value)
    {
        var line = string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character)).Trim();
        return TextBounds.Ellipsize(line, (int)CompanionProtocol.NotificationTextChars);
    }

    internal static string CapabilitySummary(
        IReadOnlyList<string> capabilities, CompanionDesktopReadiness desktop, IReadOnlyList<CompanionShell> shells, string home) =>
        JsonSerializer.Serialize(new { capabilities, desktop, shells, home }, ReadOptions);
}

// One authenticated device connection: a single reader, a single writer that always prefers control
// frames over artifact chunks, and the pending-call and transfer tables. Reading never waits on a
// consumer or the database, so heartbeats and cancellation stay responsive whatever else is slow.
internal sealed class CompanionDeviceSession
{
    private const int ReceiveBufferBytes = (int)(CompanionProtocol.ArtifactChunkBytes + CompanionProtocol.ArtifactHeaderBytes);
    private const int ControlQueueCapacity = 256;

    // What may still reach a fenced device: the calls that stop work it was already given, and none that
    // show its output. An inspection refused here leaves that work's outcome honestly unknown.
    private static readonly IReadOnlySet<string> AllowedWhileFenced = new HashSet<string>(StringComparer.Ordinal)
    {
        CompanionProtocol.Methods.ProcessCancel, CompanionProtocol.Methods.DesktopRelease, CompanionProtocol.Methods.RecordingStop
    };

    private readonly WebSocket _socket;
    private readonly DateTimeOffset _credentialNotAfter;
    private readonly ICompanionRouterPersistence _persistence;
    private readonly CompanionDeviceRouter _router;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CompanionRouterOptions _options;
    private readonly bool _notifies;
    private readonly long? _lastNotificationId;
    // Until the missed events are counted: those already sent live. After: those the count holds, which the live path may still bring.
    private readonly HashSet<long> _notified = [];
    private bool _missedCounted;
    private bool _welcomed;
    private readonly Channel<byte[]> _control = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(ControlQueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<OutboundChunk> _chunks = Channel.CreateBounded<OutboundChunk>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<DeviceStateUpdate> _stateWrites = Channel.CreateBounded<DeviceStateUpdate>(
        new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly ConcurrentDictionary<string, PendingCall> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, InboundTransfer> _inbound = new();
    private readonly ConcurrentDictionary<Guid, OutboundTransfer> _outbound = new();
    private readonly CancellationTokenSource _ended = new();
    private readonly object _creditLock = new();
    private TaskCompletionSource _creditChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _probe;
    private CompanionDevicePresence _presence;
    private long _heartbeatSequence;
    private long _lastInboundTicks;
    private long _lastSeenWrittenTicks;
    private long _outboundUnacknowledged;
    private long _inboundBuffered;
    private int _closeRequested;
    private int _fenced;
    private WebSocketCloseStatus _closeStatus = WebSocketCloseStatus.NormalClosure;
    private string _closeReason = "closed";

    private sealed record PendingCall(string Method, TaskCompletionSource<CompanionResultFrame?> Result);

    private sealed record OutboundChunk(OutboundTransfer Transfer, byte[] Message, int Length, TaskCompletionSource Sent);

    private sealed class InboundTransfer(long offset, long end)
    {
        internal long Next = offset;
        internal readonly long End = end;
        internal readonly Channel<(byte[] Buffer, int Length, long NextOffset)> Chunks =
            Channel.CreateUnbounded<(byte[], int, long)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    }

    private sealed class OutboundTransfer
    {
        internal long Sent;
        internal long Acknowledged;
        // Set before the transfer's abort is queued. Control frames go first, so a chunk still queued then would
        // reach the device after it forgot the transfer, and it ends the connection over a chunk of none it knows.
        internal volatile bool Abandoned;
    }

    internal CompanionDeviceSession(
        WebSocket socket, CompanionDevicePresence presence, DateTimeOffset credentialNotAfter, long? lastNotificationId, ICompanionRouterPersistence persistence,
        CompanionDeviceRouter router, TimeProvider time, ILogger logger, CompanionRouterOptions options)
    {
        _socket = socket;
        _presence = presence;
        _credentialNotAfter = credentialNotAfter;
        _notifies = presence.Capabilities.Contains(CompanionProtocol.NotificationsCapability, StringComparer.Ordinal);
        _lastNotificationId = lastNotificationId;
        _persistence = persistence;
        _router = router;
        _time = time;
        _logger = logger;
        _options = options;
        _lastInboundTicks = time.GetTimestamp();
        _lastSeenWrittenTicks = _lastInboundTicks;
    }

    internal CompanionDevicePresence Presence => Volatile.Read(ref _presence);

    private Guid DeviceId => Presence.DeviceId;

    internal void SendWelcome(CompanionWelcomeFrame welcome)
    {
        TryQueueControl(CompanionFrames.Encode("welcome", welcome));
        Volatile.Write(ref _welcomed, true);
    }

    // Only a companion that announced the capability knows the frame. One published before the welcome is among the missed.
    internal void Notify(UserNotification notification)
    {
        if (!_notifies || Fenced || !Volatile.Read(ref _welcomed)) return;
        lock (_notified)
            if (_missedCounted ? _notified.Remove(notification.Id) : !_notified.Add(notification.Id)) return;
        SendNotification(notification);
    }

    private void SendNotification(UserNotification notification) =>
        TryQueueControl(CompanionFrames.Encode("notification", new CompanionNotificationFrame(
            notification.Id, notification.Kind, notification.ConversationId.ToString("D"),
            CompanionFrames.ShownText(notification.ConversationTitle), CompanionFrames.ShownText(notification.AgentName),
            notification.CreatedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            notification.Heartbeat ? true : null, notification.DeviceConfirmationId is null ? null : true)));

    // Once after the welcome: at most one summary of what happened while the companion was away, and a single event as itself.
    private async Task SendMissedNotificationsAsync(CancellationToken token)
    {
        if (!_notifies) return;
        try
        {
            if (Fenced) return;
            var missed = await _persistence.ReadMissedNotificationsAsync(Presence.OwnerUserId, _lastNotificationId, token);
            List<MissedNotification> events;
            lock (_notified)
            {
                // A question and its reminder are one thing to answer.
                events = [.. missed.Events.Where(item => !_notified.Contains(item.Id))
                    .DistinctBy(item => (item.QuestionExecutionId, item.QuestionExecutionId is null ? item.Id : 0))];
                _notified.Clear();
                _notified.UnionWith(missed.Events.Select(item => item.Id));
                _missedCounted = true;
            }
            if (events.Count == 1 && await _persistence.ReadNotificationAsync(Presence.OwnerUserId, events[0].Id, token) is { } single)
            {
                SendNotification(single);
                events.Clear();
            }
            TryQueueControl(CompanionFrames.Encode("missed_notifications", new CompanionMissedNotificationsFrame(missed.LastEventId,
                events.Count(item => item.Kind.StartsWith("needs_input", StringComparison.Ordinal)),
                events.Count(item => item.Kind == "turn_completed"),
                events.Count(item => item.Kind is "turn_failed" or "turn_cancelled"))));
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
        {
            // The companion keeps its last event, so its next connection asks again.
            if (_logger.IsEnabled(LogLevel.Warning)) _logger.LogWarning(exception, "Could not read missed notifications for {Device}", DeviceId);
        }
        finally
        {
            lock (_notified)
                if (!_missedCounted)
                {
                    _notified.Clear();
                    _missedCounted = true;
                }
        }
    }

    private bool TryQueueControl(byte[] message) => _control.Writer.TryWrite(message);

    internal bool Fenced => Volatile.Read(ref _fenced) == 1;

    internal void Fence(bool closeSession)
    {
        if (Interlocked.Exchange(ref _fenced, 1) == 0 && closeSession)
            RequestClose(null, WebSocketCloseStatus.PolicyViolation, NodeErrors.AccountDisabled);
    }

    internal void Unfence() => Volatile.Write(ref _fenced, 0);

    internal void RequestClose(CompanionRefusedFrame? refused, WebSocketCloseStatus status, string reason)
    {
        if (Interlocked.Exchange(ref _closeRequested, 1) == 1) return;
        _closeStatus = status;
        _closeReason = reason;
        if (refused is not null) TryQueueControl(CompanionFrames.Encode("refused", refused));
        _control.Writer.TryComplete();
    }

    // Immediately pings the old session: any inbound frame before the deadline proves it is alive.
    internal async Task<bool> ProbeAsync(TimeSpan deadline, CancellationToken cancellationToken)
    {
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _probe, probe);
        try
        {
            var sequence = Interlocked.Increment(ref _heartbeatSequence);
            if (!TryQueueControl(CompanionFrames.Encode("heartbeat", new CompanionHeartbeatFrame(sequence)))) return false;
            await probe.Task.WaitAsync(deadline, _time, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _probe, null);
        }
    }

    // Runs until the connection ends and returns why. Every pending call is settled before returning.
    internal async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        var token = linked.Token;
        var reader = ReadLoopAsync(token);
        var writer = WriteLoopAsync(token);
        var liveness = LivenessLoopAsync(token);
        var stateWrites = StateWriteLoopAsync(token);
        var missed = SendMissedNotificationsAsync(token);
        var first = await Task.WhenAny(reader, writer, liveness);
        var reason = first == reader ? await ObserveAsync(reader, "read_ended")
            : first == writer ? await ObserveAsync(writer, _closeReason)
            : await ObserveAsync(liveness, "liveness");

        // Lets a queued refusal and the close frame go out, within a bound, then ends everything.
        RequestClose(null, WebSocketCloseStatus.NormalClosure, reason);
        await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(2), _time, CancellationToken.None));
        _ended.Cancel();
        _chunks.Writer.TryComplete();
        _stateWrites.Writer.TryComplete();
        _socket.Abort();
        foreach (var task in new[] { reader, writer, liveness, stateWrites, missed })
            await ObserveAsync(task, string.Empty);

        foreach (var pending in _pending.Values) pending.Result.TrySetResult(null);
        // The range that owns each transfer returns what is left: its channel has a single reader.
        foreach (var transfer in _inbound.Values) transfer.Chunks.Writer.TryComplete();
        while (_chunks.Reader.TryRead(out var abandoned)) abandoned.Sent.TrySetCanceled();
        PulseCredit();
        return reason;
    }

    private static async Task<string> ObserveAsync(Task task, string normal)
    {
        try
        {
            await task;
            return normal;
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            return exception.GetType().Name;
        }
    }

    private async Task LivenessLoopAsync(CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(_options.HeartbeatInterval.TotalMilliseconds, _options.Liveness.TotalMilliseconds / 3)), _time, token);
            if (_time.GetElapsedTime(Interlocked.Read(ref _lastInboundTicks)) >= _options.Liveness)
            {
                _closeReason = "liveness";
                return;
            }
            if (_time.GetUtcNow() >= _credentialNotAfter)
            {
                // A required validity deadline takes precedence over draining (section 8.6).
                RequestClose(new CompanionRefusedFrame(CompanionProtocol.Errors.CertificateExpired, "This session's device certificate expired.", true),
                    WebSocketCloseStatus.PolicyViolation, CompanionProtocol.Errors.CertificateExpired);
                return;
            }
            TryQueueControl(CompanionFrames.Encode("heartbeat", new CompanionHeartbeatFrame(Interlocked.Increment(ref _heartbeatSequence))));
            if (_time.GetElapsedTime(Interlocked.Read(ref _lastSeenWrittenTicks)) >= _options.LastSeenInterval)
            {
                Interlocked.Exchange(ref _lastSeenWrittenTicks, _time.GetTimestamp());
                _stateWrites.Writer.TryWrite(new DeviceStateUpdate(null, null, null, null, null, null, null, null, null, null, null, null, null, null));
            }
        }
    }

    private async Task StateWriteLoopAsync(CancellationToken token)
    {
        await foreach (var update in _stateWrites.Reader.ReadAllAsync(token))
            try
            {
                await _persistence.ApplyDeviceStateAsync(Presence.OwnerUserId, DeviceId, update, _time.GetUtcNow(), token);
            }
            catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
            {
                // Device reports are repeated at each hello; a database outage must not end the session.
                if (_logger.IsEnabled(LogLevel.Warning)) _logger.LogWarning(exception, "Could not persist device state for {Device}", DeviceId);
            }
    }

    private async Task WriteLoopAsync(CancellationToken token)
    {
        var control = _control.Reader;
        var chunks = _chunks.Reader;
        // Kept across wakes: a new wait on an idle channel each time would queue another waiter on it
        // until it next carried something, which for chunks may be never on a long-lived session.
        Task<bool>? controlWait = null, chunkWait = null;
        while (true)
        {
            if (control.TryRead(out var message))
            {
                await SendAsync(message, message.Length, WebSocketMessageType.Text, token);
                continue;
            }
            if (control.Completion.IsCompleted)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(_options.WriteTimeout);
                await _socket.CloseOutputAsync(_closeStatus, _closeReason, deadline.Token);
                return;
            }
            if (chunks.TryRead(out var chunk))
            {
                if (chunk.Transfer.Abandoned)
                {
                    chunk.Sent.TrySetCanceled(CancellationToken.None);
                    continue;
                }
                try
                {
                    await SendAsync(chunk.Message, chunk.Length, WebSocketMessageType.Binary, token);
                    chunk.Sent.TrySetResult();
                }
                catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException)
                {
                    chunk.Sent.TrySetException(exception);
                    throw;
                }
                continue;
            }
            controlWait ??= control.WaitToReadAsync(token).AsTask();
            chunkWait ??= chunks.WaitToReadAsync(token).AsTask();
            await Task.WhenAny(controlWait, chunkWait);
            if (controlWait.IsCompleted) controlWait = null;
            if (chunkWait.IsCompleted) chunkWait = null;
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task SendAsync(byte[] message, int length, WebSocketMessageType type, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_options.WriteTimeout);
        await _socket.SendAsync(message.AsMemory(0, length), type, true, deadline.Token);
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        var buffer = new byte[ReceiveBufferBytes];
        while (true)
        {
            var count = 0;
            ValueWebSocketReceiveResult received;
            do
            {
                if (count == buffer.Length)
                {
                    RequestClose(null, WebSocketCloseStatus.MessageTooBig, CompanionProtocol.Errors.RequestTooLarge);
                    return;
                }
                received = await _socket.ReceiveAsync(buffer.AsMemory(count), token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    RequestClose(null, WebSocketCloseStatus.NormalClosure, "peer_closed");
                    return;
                }
                count += received.Count;
            }
            while (!received.EndOfMessage);

            Interlocked.Exchange(ref _lastInboundTicks, _time.GetTimestamp());
            Volatile.Read(ref _probe)?.TrySetResult();
            string? violation;
            if (received.MessageType == WebSocketMessageType.Binary) violation = HandleChunk(buffer.AsSpan(0, count));
            else if (count > CompanionProtocol.ControlMessageBytes) violation = CompanionProtocol.Errors.RequestTooLarge;
            else violation = HandleControl(buffer.AsMemory(0, count));
            if (violation is not null)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning("Closing device {Device} session {Session}: {Violation}", DeviceId, Presence.SessionId, violation);
                RequestClose(null, violation == CompanionProtocol.Errors.RequestTooLarge ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.PolicyViolation, "protocol_violation");
                return;
            }
        }
    }

    // Returns a bounded description of a protocol violation, which ends the connection.
    private string? HandleControl(ReadOnlyMemory<byte> message)
    {
        try
        {
            using var document = JsonDocument.Parse(message, CompanionFrames.DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeValue)
                || typeValue.ValueKind != JsonValueKind.String)
                return "frame without a type";
            switch (typeValue.GetString())
            {
                case "heartbeat":
                    var heartbeat = root.Deserialize<CompanionHeartbeatFrame>(CompanionFrames.ReadOptions)!;
                    TryQueueControl(CompanionFrames.Encode("heartbeat_ack", new CompanionHeartbeatAckFrame(heartbeat.Seq)));
                    return null;
                case "heartbeat_ack":
                    return null;
                case "result":
                    return HandleResult(root.Deserialize<CompanionResultFrame>(CompanionFrames.ReadOptions)!);
                case "job_state":
                    var job = root.Deserialize<CompanionJobStateFrame>(CompanionFrames.ReadOptions)!;
                    if (!CompanionDeviceRouter.IsReportText(job.JobId, 128, false) || !CompanionDeviceRouter.IsReportText(job.State, 64, false)
                        || !CompanionDeviceRouter.IsOptionalReportText(job.Reason, 2000))
                        return "invalid job_state";
                    _router.Publish(new CompanionJobStateChanged(DeviceId, Presence.SessionId, job));
                    return null;
                case "desktop_lost":
                    var lost = root.Deserialize<CompanionDesktopLostFrame>(CompanionFrames.ReadOptions)!;
                    if (!CompanionDeviceRouter.IsReportText(lost.DesktopSessionId, 128, false) || !CompanionDeviceRouter.IsReportText(lost.Reason, 2000, true))
                        return "invalid desktop_lost";
                    _router.Publish(new CompanionDesktopLost(DeviceId, Presence.SessionId, lost));
                    return null;
                case "device_state":
                    return HandleDeviceState(root.Deserialize<CompanionDeviceStateFrame>(CompanionFrames.ReadOptions)!);
                case "artifact_ack":
                    return HandleAcknowledgment(root.Deserialize<CompanionArtifactAckFrame>(CompanionFrames.ReadOptions)!);
                default:
                    return "unexpected frame type";
            }
        }
        catch (JsonException)
        {
            return "malformed frame";
        }
    }

    private string? HandleResult(CompanionResultFrame result)
    {
        if (result.Status is not ("ok" or "error" or "cancelled" or "unknown")) return "invalid result status";
        if (result.Error is { } error && (!CompanionDeviceRouter.IsReportText(error.Code, 64, false) || error.Message.Length > 16 * 1024))
            return "invalid result error";
        if (_pending.TryGetValue(result.CallId, out var pending)) pending.Result.TrySetResult(result);
        return null;
    }

    private string? HandleDeviceState(CompanionDeviceStateFrame state)
    {
        if (!CompanionDeviceRouter.IsOptionalReportText(state.Hostname, 255) || state.Hostname?.Length == 0
            || !CompanionDeviceRouter.IsOptionalReportText(state.CompanionUrlAck, 300)
            || !CompanionDeviceRouter.IsOptionalReportText(state.CompanionUrlError, 2000)
            || !CompanionDeviceRouter.IsOptionalReportText(state.ServerCert?.Serial, 128)
            || !CompanionDeviceRouter.IsOptionalReportText(state.Update?.State, 64)
            || !CompanionDeviceRouter.IsOptionalReportText(state.Update?.Version, 128)
            || !CompanionDeviceRouter.IsOptionalReportText(state.Update?.Error, 2000)
            || !CompanionDeviceRouter.IsOptionalReportText(state.Trust?.Error, 2000)
            || !CompanionDeviceRouter.IsOptionalReportText(state.Desktop?.Backend, 64)
            || !CompanionDeviceRouter.IsOptionalReportText(state.Desktop?.Reason, 2000)
            || state.Trust is { Generation: < 0 or > int.MaxValue }
            || state.Trust?.SuccessorRootInstalled is < 0 or > int.MaxValue
            || state.Trust?.SuccessorCredentialInUse is < 0 or > int.MaxValue)
            return "invalid device_state";

        var presence = Presence;
        var changed = presence with
        {
            Hostname = state.Hostname ?? presence.Hostname,
            Desktop = state.Desktop ?? presence.Desktop,
            AgentStopped = state.AgentStopped ?? presence.AgentStopped
        };
        Volatile.Write(ref _presence, changed);
        var summary = state.Desktop is null ? null
            : CompanionFrames.CapabilitySummary(changed.Capabilities, changed.Desktop, changed.Shells, changed.Home);
        _stateWrites.Writer.TryWrite(new DeviceStateUpdate(
            state.Hostname, state.AgentStopped, state.Update?.State, state.Update?.Version, state.Update?.Error,
            state.Trust is null ? null : (int)state.Trust.Generation,
            CompanionDeviceRouter.ToInt(state.Trust?.SuccessorRootInstalled),
            CompanionDeviceRouter.ToInt(state.Trust?.SuccessorCredentialInUse),
            state.Trust?.Error, state.CompanionUrlAck, state.CompanionUrlError, state.ServerCert?.Serial,
            CompanionFrames.ParseTime(state.ServerCert?.NotAfter), summary));
        _router.Publish(new CompanionDevicePresenceChanged(DeviceId, changed.SessionId, changed));
        return null;
    }

    // Acknowledgments name a transfer and advance contiguously; one beyond the bytes sent is a
    // violation, and a duplicate never returns credit twice (section 16.2).
    private string? HandleAcknowledgment(CompanionArtifactAckFrame ack)
    {
        if (!Guid.TryParse(ack.TransferId, out var id)) return "invalid artifact_ack";
        if (!_outbound.TryGetValue(id, out var transfer)) return null;
        lock (_creditLock)
        {
            if (ack.NextOffset > transfer.Sent) return "acknowledgment beyond bytes sent";
            if (ack.NextOffset > transfer.Acknowledged)
            {
                _outboundUnacknowledged -= ack.NextOffset - transfer.Acknowledged;
                transfer.Acknowledged = ack.NextOffset;
            }
        }
        PulseCredit();
        return null;
    }

    private void PulseCredit()
    {
        TaskCompletionSource previous;
        lock (_creditLock)
        {
            previous = _creditChanged;
            _creditChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult();
    }

    // Validates the fixed 29-byte header against the message and its accepted read range before
    // any allocation (section 16.2). A chunk for an abandoned transfer is dropped; nothing waits on it.
    private string? HandleChunk(ReadOnlySpan<byte> message)
    {
        var headerBytes = (int)CompanionProtocol.ArtifactHeaderBytes;
        if (message.Length < headerBytes) return "binary message shorter than its header";
        if (message[0] != Presence.Protocol) return "binary frame with the wrong protocol revision";
        var id = new Guid(message.Slice(1, 16), bigEndian: true);
        var offset = BinaryPrimitives.ReadUInt64BigEndian(message.Slice(17, 8));
        var length = BinaryPrimitives.ReadUInt32BigEndian(message.Slice(25, 4));
        if (length > CompanionProtocol.ArtifactChunkBytes || length != message.Length - headerBytes)
            return "binary frame length mismatch";
        if (!_inbound.TryGetValue(id, out var transfer)) return null;
        if (length == 0 || offset > long.MaxValue || (long)offset != transfer.Next
            || transfer.Next + length > transfer.End) return "artifact chunk outside its accepted range";
        if (Interlocked.Add(ref _inboundBuffered, length) > CompanionProtocol.ArtifactOutstandingBytes)
            return "artifact chunks beyond the outstanding limit";
        var copy = ArrayPool<byte>.Shared.Rent((int)length);
        message.Slice(headerBytes).CopyTo(copy);
        transfer.Next += length;
        if (!transfer.Chunks.Writer.TryWrite((copy, (int)length, transfer.Next)))
        {
            ArrayPool<byte>.Shared.Return(copy);
            Interlocked.Add(ref _inboundBuffered, -length);
        }
        return null;
    }

    internal async Task<CompanionCallOutcome> CallAsync(CompanionCall call, CancellationToken cancellationToken)
    {
        var callId = call.CallId ?? Guid.NewGuid();
        if (Fenced && !AllowedWhileFenced.Contains(call.Method))
            return Refused(callId, NodeErrors.AccountDisabled, "The account that owns this device is disabled.", retryable: false);
        var effectful = CompanionProtocol.EffectfulMethods.Contains(call.Method);
        var timeout = call.Timeout ?? TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutDefaultMs);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutMaxMs))
            return Refused(callId, CompanionProtocol.Errors.InvalidParams, "The call's timeout is outside the RPC bounds.", retryable: false);
        var presence = Presence;
        var parameters = call.Params is JsonElement element ? element : JsonSerializer.SerializeToElement(call.Params, CompanionFrames.ReadOptions);
        var frame = CompanionFrames.Encode("call", new CompanionCallFrame(
            presence.Protocol, presence.SessionId.ToString("D"), callId.ToString("D"), call.RunId?.ToString("D"), call.Origin, call.Method,
            (_time.GetUtcNow() + timeout).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
            (long)timeout.TotalMilliseconds, parameters));
        // Before any effect: JSON escaping makes the encoded size larger than the argument bytes.
        if (frame.Length > CompanionProtocol.ControlMessageBytes)
            return Refused(callId, CompanionProtocol.Errors.RequestTooLarge,
                $"The encoded call is {frame.Length} bytes, over the {CompanionProtocol.ControlMessageBytes}-byte control limit.", retryable: false);

        var pending = new PendingCall(call.Method, new TaskCompletionSource<CompanionResultFrame?>(TaskCreationOptions.RunContinuationsAsynchronously));
        var key = callId.ToString("D");
        if (_pending.Count >= CompanionProtocol.PendingCalls || !_pending.TryAdd(key, pending))
            return Refused(callId, CompanionProtocol.Errors.Overload, $"This device already has {CompanionProtocol.PendingCalls} pending calls.", retryable: true);
        try
        {
            if (Volatile.Read(ref _closeRequested) == 1 || !TryQueueControl(frame))
                return Refused(callId, CompanionProtocol.Errors.Overload, "The connection to this device is not accepting calls.", retryable: true);

            CompanionResultFrame? result;
            try
            {
                result = await pending.Result.Task.WaitAsync(timeout + _options.DeadlineGrace, _time, cancellationToken);
            }
            catch (TimeoutException)
            {
                TryQueueControl(CompanionFrames.Encode("cancel", new CompanionCancelFrame(key)));
                return Unknown(callId, effectful, "The device did not finish the call by its deadline.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryQueueControl(CompanionFrames.Encode("cancel", new CompanionCancelFrame(key)));
                try
                {
                    result = await pending.Result.Task.WaitAsync(_options.CancelGrace, _time, CancellationToken.None);
                }
                catch (TimeoutException)
                {
                    return Unknown(callId, effectful, "The device did not confirm the cancellation in time.");
                }
            }
            if (result is null)
                return Unknown(callId, effectful, "The connection to the device ended before the call finished.");
            return new CompanionCallOutcome(callId, result.Status, result.Result, result.Error, true);
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    private static CompanionCallOutcome Refused(Guid callId, string code, string message, bool retryable) =>
        new(callId, "error", null, new CompanionErrorBody(code, message, false, retryable), false);

    private static CompanionCallOutcome Unknown(Guid callId, bool mayHaveExecuted, string message) =>
        new(callId, "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown, message, mayHaveExecuted, false), true);

    // Only write_end publishes, so an upload that never reached it has a certain outcome: the file is as it was.
    private static CompanionCallOutcome NotPublished(Guid transferId, string message) =>
        Refused(transferId, CompanionProtocol.Errors.MediaIncomplete, $"{message} Nothing was written.", retryable: true);

    internal async Task<CompanionArtifactRead> ReadArtifactRangeAsync(
        string artifactId, long offset, int length, Stream destination, CancellationToken cancellationToken)
    {
        var transferId = Guid.NewGuid();
        if (offset < 0 || length <= 0 || length > CompanionProtocol.ArtifactChunkBytes)
            return new CompanionArtifactRead(Refused(transferId, CompanionProtocol.Errors.InvalidParams, "A range is at most one artifact chunk.", false), null, 0);
        var transfer = new InboundTransfer(offset, offset + length);
        _inbound[transferId] = transfer;
        var written = 0L;
        // A consumer failure cancels the range, so its call does not hold a pending slot to its deadline.
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var call = CallAsync(new CompanionCall(
                CompanionProtocol.Methods.ArtifactRead,
                new CompanionArtifactReadParams(artifactId, offset, length, transferId.ToString("D"))), abandon.Token);
            var reader = transfer.Chunks.Reader;
            while (true)
            {
                while (reader.TryRead(out var chunk))
                {
                    try
                    {
                        await destination.WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length), cancellationToken);
                    }
                    finally
                    {
                        Interlocked.Add(ref _inboundBuffered, -chunk.Length);
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    }
                    written += chunk.Length;
                    // Acknowledged only after the consumer took the bytes.
                    TryQueueControl(CompanionFrames.Encode("artifact_ack", new CompanionArtifactAckFrame(transferId.ToString("D"), chunk.NextOffset)));
                }
                if (call.IsCompleted) break;
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var more = reader.WaitToReadAsync(wake.Token).AsTask();
                await Task.WhenAny(more, call);
                wake.Cancel();
                try { await more; }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            var outcome = await call;
            if (!outcome.IsOk) return new CompanionArtifactRead(outcome, null, written);
            CompanionArtifactReadResult? range;
            try { range = outcome.ResultAs<CompanionArtifactReadResult>(); }
            catch (JsonException) { range = null; }
            if (range is null || range.TransferId != transferId.ToString("D") || range.Offset != offset || range.Length != written)
                return new CompanionArtifactRead(Refused(transferId, CompanionProtocol.Errors.MediaIncomplete, "The device's range result does not match the bytes received.", true), range, written);
            return new CompanionArtifactRead(outcome, range, written);
        }
        finally
        {
            abandon.Cancel();
            _inbound.TryRemove(transferId, out _);
            transfer.Chunks.Writer.TryComplete();
            while (transfer.Chunks.Reader.TryRead(out var abandoned))
            {
                Interlocked.Add(ref _inboundBuffered, -abandoned.Length);
                ArrayPool<byte>.Shared.Return(abandoned.Buffer);
            }
        }
    }

    internal async Task<CompanionArtifactRead> DownloadArtifactAsync(string artifactId, Stream destination, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var hashing = new HashingWriteStream(destination, hash);
        var offset = 0L;
        while (true)
        {
            var read = await ReadArtifactRangeAsync(artifactId, offset, (int)CompanionProtocol.ArtifactChunkBytes, hashing, cancellationToken);
            if (!read.Outcome.IsOk || read.Range is null) return read with { BytesWritten = offset + read.BytesWritten };
            offset += read.BytesWritten;
            // The total is the device's word, and these bytes land on Harness's disk. No artifact can
            // properly be larger than the device's whole store.
            if (read.Range.Total > CompanionProtocol.ArtifactStorageBytes || offset > CompanionProtocol.ArtifactStorageBytes)
                return new CompanionArtifactRead(Refused(read.Outcome.CallId, CompanionProtocol.Errors.StorageLimit,
                    $"The device announced an artifact over the {CompanionProtocol.ArtifactStorageBytes}-byte limit.", true), read.Range, offset);
            // Complete says the artifact is final, not that this range reached its end.
            if (offset >= read.Range.Total)
            {
                if (offset != read.Range.Total || !string.Equals(Convert.ToHexStringLower(hash.GetCurrentHash()), read.Range.Sha256, StringComparison.OrdinalIgnoreCase))
                    return new CompanionArtifactRead(Refused(read.Outcome.CallId, CompanionProtocol.Errors.DigestMismatch,
                        "The artifact's bytes do not match its announced digest.", true), read.Range, offset);
                return read with { BytesWritten = offset };
            }
            if (read.BytesWritten == 0)
                return new CompanionArtifactRead(Refused(read.Outcome.CallId, CompanionProtocol.Errors.MediaIncomplete,
                    "The device returned no bytes for an incomplete artifact.", true), read.Range, offset);
        }
    }

    internal async Task<CompanionCallOutcome> UploadArtifactAsync(
        string path, Stream content, long size, string sha256, string? expectedSha256, string? createUnder, CancellationToken cancellationToken)
    {
        var transferId = Guid.NewGuid();
        if (size < 0) return Refused(transferId, CompanionProtocol.Errors.InvalidParams, "The artifact size is invalid.", false);
        var key = transferId.ToString("D");
        var begin = await CallAsync(new CompanionCall(
            CompanionProtocol.Methods.ArtifactWriteBegin,
            new CompanionArtifactWriteBeginParams(key, path, size, sha256, expectedSha256, createUnder)), cancellationToken);
        if (!begin.IsOk)
        {
            // It may have opened all the same.
            if (begin.Status is "unknown" or "cancelled") AbortUpload(key);
            return begin.Status == "unknown" ? NotPublished(transferId, begin.Error!.Message) : begin;
        }

        var transfer = new OutboundTransfer();
        _outbound[transferId] = transfer;
        var headerBytes = (int)CompanionProtocol.ArtifactHeaderBytes;
        var chunkBytes = (int)CompanionProtocol.ArtifactChunkBytes;
        var completed = false;
        try
        {
            var offset = 0L;
            while (offset < size)
            {
                var message = new byte[headerBytes + chunkBytes];
                var want = (int)Math.Min(size - offset, chunkBytes);
                await content.ReadExactlyAsync(message.AsMemory(headerBytes, want), cancellationToken);
                await WaitForCreditAsync(want, cancellationToken);
                message[0] = (byte)Presence.Protocol;
                transferId.TryWriteBytes(message.AsSpan(1, 16), bigEndian: true, out _);
                BinaryPrimitives.WriteUInt64BigEndian(message.AsSpan(17, 8), (ulong)offset);
                BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(25, 4), (uint)want);
                lock (_creditLock)
                {
                    _outboundUnacknowledged += want;
                    transfer.Sent = offset + want;
                }
                var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _chunks.Writer.WriteAsync(new OutboundChunk(transfer, message, headerBytes + want, sent), cancellationToken);
                // Transport progress before the next chunk, so pending control always goes first.
                await sent.Task.WaitAsync(cancellationToken);
                offset += want;
            }
            await WaitForAcknowledgmentAsync(transfer, size, cancellationToken);
            completed = true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is ChannelClosedException or WebSocketException or OperationCanceledException or TimeoutException or IOException)
        {
            return NotPublished(transferId, "The connection to the device ended during the transfer.");
        }
        finally
        {
            _outbound.TryRemove(transferId, out _);
            lock (_creditLock)
            {
                _outboundUnacknowledged -= transfer.Sent - transfer.Acknowledged;
                // An acknowledgment already past the lookup must not return this credit again.
                transfer.Acknowledged = transfer.Sent;
            }
            PulseCredit();
            // Otherwise the device holds the transfer's temporary file, quota and slot until this
            // connection ends, and enough of these refuse every later upload.
            if (!completed)
            {
                transfer.Abandoned = true;
                AbortUpload(key);
            }
        }
        var endId = Guid.NewGuid();
        var ended = await CallAsync(new CompanionCall(
            CompanionProtocol.Methods.ArtifactWriteEnd, new CompanionArtifactWriteEndParams(key), CallId: endId), cancellationToken);
        // Asked about once: the device journals this call, and a repeat would find the transfer gone.
        if (ended.Status != "unknown" || !IsConnectionOpen) return ended;
        using var bound = new CancellationTokenSource(TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutDefaultMs));
        var inspected = await CallAsync(new CompanionCall(CompanionProtocol.Methods.CallInspect, new CompanionCallInspectParams(endId.ToString("D"))), bound.Token);
        if (!inspected.IsOk || inspected.ResultAs<CompanionCallInspectResult>() is not { } state) return ended;
        return state.State switch
        {
            "completed" => new CompanionCallOutcome(endId, "ok", state.Result, null, true),
            "error" => new CompanionCallOutcome(endId, "error", state.Result, state.Error ?? ended.Error, true),
            "cancelled" => new CompanionCallOutcome(endId, "cancelled", state.Result, state.Error, true),
            _ => ended
        };
    }

    private bool IsConnectionOpen => Volatile.Read(ref _closeRequested) == 0 && !_ended.IsCancellationRequested;

    // Best effort and unawaited: the caller's outcome stands either way, and a lost abort is cleaned up
    // when the connection ends. Observed, so a failure here is not an unobserved task exception.
    private void AbortUpload(string key)
    {
        if (!IsConnectionOpen) return;
        _ = Task.Run(async () =>
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutDefaultMs));
            try
            {
                await CallAsync(new CompanionCall(CompanionProtocol.Methods.ArtifactWriteAbort, new CompanionArtifactWriteEndParams(key)), bound.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException or WebSocketException or IOException or TimeoutException)
            {
                if (_logger.IsEnabled(LogLevel.Debug)) _logger.LogDebug(exception, "Could not abort an upload on device {DeviceId}", Presence.DeviceId);
            }
        }, CancellationToken.None);
    }

    private async Task WaitForCreditAsync(int bytes, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_creditLock)
            {
                if (_outboundUnacknowledged + bytes <= CompanionProtocol.ArtifactOutstandingBytes) return;
                changed = _creditChanged.Task;
            }
            _ended.Token.ThrowIfCancellationRequested();
            await WaitOrEndStalledAsync(changed, cancellationToken);
        }
    }

    // An upload stalled with unacknowledged payload ends the connection through ordinary loss
    // handling, so stale credit cannot accumulate (section 16.2).
    private async Task WaitOrEndStalledAsync(Task changed, CancellationToken cancellationToken)
    {
        try
        {
            await changed.WaitAsync(_options.UploadStall, _time, cancellationToken);
        }
        catch (TimeoutException)
        {
            RequestClose(null, WebSocketCloseStatus.PolicyViolation, "artifact_stalled");
            throw;
        }
    }

    private async Task WaitForAcknowledgmentAsync(OutboundTransfer transfer, long size, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_creditLock)
            {
                if (transfer.Acknowledged >= size) return;
                changed = _creditChanged.Task;
            }
            _ended.Token.ThrowIfCancellationRequested();
            await WaitOrEndStalledAsync(changed, cancellationToken);
        }
    }

    private sealed class HashingWriteStream(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hash.AppendData(buffer.Span);
            await inner.WriteAsync(buffer, cancellationToken);
        }
        // The destination belongs to the caller; only this wrapper ends here.
        protected override void Dispose(bool disposing) { }
    }
}
