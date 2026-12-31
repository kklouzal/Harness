using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

// One call to a device's methods. The router generates the call UUID unless the caller already
// journaled one; Params is any JSON-serializable value, usually a generated Companion*Params record.
internal sealed record CompanionCall(
    string Method,
    object? Params = null,
    TimeSpan? Timeout = null,
    Guid? RunId = null,
    CompanionOrigin? Origin = null,
    Guid? CallId = null);

// A call's terminal outcome. Status is the wire's ok, error, cancelled or unknown. The router adds
// device_offline (never sent), overload and request_too_large (refused before any effect) and
// outcome_unknown (sent, with no terminal result). Sent says whether the frame reached the queue at
// all; Error.MayHaveExecuted is the fact a receipt must report.
internal sealed record CompanionCallOutcome(Guid CallId, string Status, JsonElement? Result, CompanionErrorBody? Error, bool Sent)
{
    internal bool IsOk => Status == "ok";

    internal T? ResultAs<T>() => Result is { } result
        ? result.Deserialize<T>(CompanionFrames.ReadOptions)
        : default;
}

internal sealed record CompanionDevicePresence(
    Guid DeviceId,
    Guid OwnerUserId,
    Guid SessionId,
    long Generation,
    int Protocol,
    string Hostname,
    string Os,
    string Architecture,
    string Version,
    IReadOnlyList<string> Capabilities,
    CompanionDesktopReadiness Desktop,
    IReadOnlyList<CompanionShell> Shells,
    string Home,
    bool AgentStopped,
    DateTimeOffset ConnectedAt,
    DateTimeOffset CredentialNotAfter);

internal abstract record CompanionDeviceEvent(Guid DeviceId, Guid SessionId);
internal sealed record CompanionDeviceConnected(Guid DeviceId, Guid SessionId, CompanionDevicePresence Presence) : CompanionDeviceEvent(DeviceId, SessionId);
internal sealed record CompanionDeviceDisconnected(Guid DeviceId, Guid SessionId, string Reason) : CompanionDeviceEvent(DeviceId, SessionId);
internal sealed record CompanionDevicePresenceChanged(Guid DeviceId, Guid SessionId, CompanionDevicePresence Presence) : CompanionDeviceEvent(DeviceId, SessionId);
internal sealed record CompanionJobStateChanged(Guid DeviceId, Guid SessionId, CompanionJobStateFrame Job) : CompanionDeviceEvent(DeviceId, SessionId);
internal sealed record CompanionDesktopLost(Guid DeviceId, Guid SessionId, CompanionDesktopLostFrame Lost) : CompanionDeviceEvent(DeviceId, SessionId);

// A bounded subscription. Events beyond its capacity drop the oldest and count in Dropped, so a
// slow subscriber never stalls a device; the authoritative job state stays process.inspect.
internal sealed class CompanionEventSubscription : IDisposable
{
    private readonly Action<CompanionEventSubscription> _dispose;
    private readonly Channel<CompanionDeviceEvent> _channel;
    private long _dropped;

    internal CompanionEventSubscription(int capacity, Action<CompanionEventSubscription> dispose)
    {
        _dispose = dispose;
        _channel = Channel.CreateBounded<CompanionDeviceEvent>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false, SingleWriter = false },
            _ => Interlocked.Increment(ref _dropped));
    }

    internal ChannelReader<CompanionDeviceEvent> Events => _channel.Reader;
    internal long Dropped => Interlocked.Read(ref _dropped);
    internal void Publish(CompanionDeviceEvent item) => _channel.Writer.TryWrite(item);

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _dispose(this);
    }
}

// The internal service the tool layer uses to reach enrolled devices. Everything goes over the one
// authenticated connection of each device; nothing here retries an effect.
internal interface ICompanionDeviceRouter
{
    bool IsOnline(Guid deviceId);
    CompanionDevicePresence? GetPresence(Guid deviceId);
    IReadOnlyList<CompanionDevicePresence> ListOnline();
    bool HasCapability(Guid deviceId, string capability);

    // A fenced device's session stays for maintenance, and every call that is not stopping work is refused
    // here (multi-user specification 15.4). Fencing a live session can also close it, because a device
    // cancels all it owns on losing the connection, and its reconnection is then fenced from the start.
    bool IsFenced(Guid deviceId);
    void FenceOwner(Guid ownerUserId, bool closeSessions);
    void UnfenceOwner(Guid ownerUserId);

    // Sends one call with a deadline and awaits its terminal outcome. Cancelling the token sends a
    // cancel frame and waits briefly for the device's own terminal result.
    Task<CompanionCallOutcome> CallAsync(Guid deviceId, CompanionCall call, CancellationToken cancellationToken);

    // call.inspect on the current session, for a call with no terminal result after a reconnect.
    Task<CompanionCallOutcome> InspectCallAsync(Guid deviceId, Guid callId, CancellationToken cancellationToken);

    // One bounded artifact.read range written to destination, acknowledged only after the write,
    // so a slow destination slows the device instead of growing memory.
    Task<CompanionArtifactRead> ReadArtifactRangeAsync(
        Guid deviceId, string artifactId, long offset, int length, Stream destination, CancellationToken cancellationToken);

    // The whole artifact by repeated ranges, verifying the announced SHA-256 at the end.
    Task<CompanionArtifactRead> DownloadArtifactAsync(
        Guid deviceId, string artifactId, Stream destination, CancellationToken cancellationToken);

    // artifact.write_begin, binary chunks under the connection's 4 MiB credit, artifact.write_end.
    // Missing folders are created only inside createUnder.
    Task<CompanionCallOutcome> UploadArtifactAsync(
        Guid deviceId, string path, Stream content, long size, string sha256, string? expectedSha256, string? createUnder,
        CancellationToken cancellationToken);

    CompanionEventSubscription SubscribeEvents(int capacity = 1024);

    // Revocation: refuses and closes the device's session. Its pending calls end as outcome_unknown.
    void CloseDevice(Guid deviceId, string code, string message);
}

internal sealed record CompanionArtifactRead(CompanionCallOutcome Outcome, CompanionArtifactReadResult? Range, long BytesWritten);

// What the router persists and reads. A narrow seam: the store owns the transactions.
internal interface ICompanionRouterPersistence
{
    Task<CompanionWelcomeContext> GetWelcomeContextAsync(string os, string architecture, string version, CancellationToken cancellationToken);
    /// <summary>False when the device is no longer active: it was revoked after this connection authenticated.</summary>
    Task<bool> ApplyHelloAsync(Guid ownerUserId, Guid deviceId, DeviceHelloUpdate update, DateTimeOffset now, CancellationToken cancellationToken);
    Task ApplyDeviceStateAsync(Guid ownerUserId, Guid deviceId, DeviceStateUpdate update, DateTimeOffset now, CancellationToken cancellationToken);
    Task TouchLastSeenAsync(Guid ownerUserId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken);
    /// <summary>The owner's notification events after <paramref name="lastEventId"/>; from now on when it is null.</summary>
    Task<MissedNotifications> ReadMissedNotificationsAsync(Guid ownerUserId, long? lastEventId, CancellationToken cancellationToken);
    /// <summary>One of the owner's notifications as it is shown, or null when it no longer exists.</summary>
    Task<UserNotification?> ReadNotificationAsync(Guid ownerUserId, long eventId, CancellationToken cancellationToken);
}

internal sealed record CompanionWelcomeContext(string? CompanionUrl, string? HarnessUrl, long TrustGeneration, string TrustPhase, CompanionUpdateOffer? Update);

internal sealed class CompanionRouterOptions
{
    internal TimeSpan HelloDeadline { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(CompanionProtocol.HeartbeatSeconds);
    internal TimeSpan Liveness { get; init; } = TimeSpan.FromSeconds(CompanionProtocol.LivenessSeconds);
    internal TimeSpan ProbeDeadline { get; init; } = TimeSpan.FromSeconds(CompanionProtocol.IdentityProbeSeconds);
    internal TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(CompanionProtocol.CancelGraceSeconds);
    internal TimeSpan DeadlineGrace { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan LastSeenInterval { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan UploadStall { get; init; } = TimeSpan.FromSeconds(60);
}

// The session registry, one for the instance: at most one live session per device, with generations so
// that a delayed close from a replaced connection can never mark the device offline. Device IDs are
// globally unique, and each session's presence carries the owner its authentication established.
internal sealed class CompanionDeviceRouter(
    ICompanionRouterPersistence persistence,
    TimeProvider time,
    ILogger<CompanionDeviceRouter> logger,
    CompanionRouterOptions? options = null) : ICompanionDeviceRouter
{
    internal const string DeviceOfflineCode = "device_offline";
    private const int MaxCapabilities = 128;
    private const int MaxShells = 32;
    private readonly CompanionRouterOptions _options = options ?? new CompanionRouterOptions();
    private readonly ConcurrentDictionary<Guid, CompanionDeviceSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _admissionGates = new();
    private readonly ConcurrentDictionary<Guid, byte> _fencedOwners = new();
    private readonly List<CompanionEventSubscription> _subscriptions = [];
    private long _generation;

    public bool IsOnline(Guid deviceId) => _sessions.ContainsKey(deviceId);

    public CompanionDevicePresence? GetPresence(Guid deviceId) =>
        _sessions.TryGetValue(deviceId, out var session) ? session.Presence : null;

    public IReadOnlyList<CompanionDevicePresence> ListOnline() => _sessions.Values.Select(session => session.Presence).ToArray();

    public bool HasCapability(Guid deviceId, string capability) =>
        GetPresence(deviceId)?.Capabilities.Contains(capability, StringComparer.Ordinal) == true;

    public bool IsFenced(Guid deviceId) => _sessions.TryGetValue(deviceId, out var session) && session.Fenced;

    public void FenceOwner(Guid ownerUserId, bool closeSessions)
    {
        _fencedOwners[ownerUserId] = 0;
        foreach (var session in _sessions.Values)
            if (session.Presence.OwnerUserId == ownerUserId) session.Fence(closeSessions);
    }

    public void UnfenceOwner(Guid ownerUserId)
    {
        if (!_fencedOwners.TryRemove(ownerUserId, out _)) return;
        foreach (var session in _sessions.Values)
            if (session.Presence.OwnerUserId == ownerUserId) session.Unfence();
    }

    /// <summary>
    /// Tells the owner's connected companions that can show notifications. It asks nothing of a device and never waits on
    /// one: what a full or closing connection does not take, the companion hears about as missed when it is back.
    /// </summary>
    internal void Notify(UserNotification notification)
    {
        foreach (var session in _sessions.Values)
            if (session.Presence.OwnerUserId == notification.OwnerUserId) session.Notify(notification);
    }

    public Task<CompanionCallOutcome> CallAsync(Guid deviceId, CompanionCall call, CancellationToken cancellationToken) =>
        _sessions.TryGetValue(deviceId, out var session)
            ? session.CallAsync(call, cancellationToken)
            : Task.FromResult(Offline(call.CallId ?? Guid.NewGuid()));

    public Task<CompanionCallOutcome> InspectCallAsync(Guid deviceId, Guid callId, CancellationToken cancellationToken) =>
        CallAsync(deviceId, new CompanionCall(
            CompanionProtocol.Methods.CallInspect, new CompanionCallInspectParams(callId.ToString("D"))), cancellationToken);

    public Task<CompanionArtifactRead> ReadArtifactRangeAsync(
        Guid deviceId, string artifactId, long offset, int length, Stream destination, CancellationToken cancellationToken) =>
        _sessions.TryGetValue(deviceId, out var session)
            ? session.ReadArtifactRangeAsync(artifactId, offset, length, destination, cancellationToken)
            : Task.FromResult(new CompanionArtifactRead(Offline(Guid.NewGuid()), null, 0));

    public Task<CompanionArtifactRead> DownloadArtifactAsync(
        Guid deviceId, string artifactId, Stream destination, CancellationToken cancellationToken) =>
        _sessions.TryGetValue(deviceId, out var session)
            ? session.DownloadArtifactAsync(artifactId, destination, cancellationToken)
            : Task.FromResult(new CompanionArtifactRead(Offline(Guid.NewGuid()), null, 0));

    public Task<CompanionCallOutcome> UploadArtifactAsync(
        Guid deviceId, string path, Stream content, long size, string sha256, string? expectedSha256, string? createUnder,
        CancellationToken cancellationToken) =>
        _sessions.TryGetValue(deviceId, out var session)
            ? session.UploadArtifactAsync(path, content, size, sha256, expectedSha256, createUnder, cancellationToken)
            : Task.FromResult(Offline(Guid.NewGuid()));

    public CompanionEventSubscription SubscribeEvents(int capacity = 1024)
    {
        var subscription = new CompanionEventSubscription(Math.Clamp(capacity, 1, 65_536), RemoveSubscription);
        lock (_subscriptions) _subscriptions.Add(subscription);
        return subscription;
    }

    public void CloseDevice(Guid deviceId, string code, string message)
    {
        if (_sessions.TryGetValue(deviceId, out var session))
            session.RequestClose(new CompanionRefusedFrame(code, message, false), WebSocketCloseStatus.PolicyViolation, code);
    }

    private void RemoveSubscription(CompanionEventSubscription subscription)
    {
        lock (_subscriptions) _subscriptions.Remove(subscription);
    }

    internal void Publish(CompanionDeviceEvent item)
    {
        lock (_subscriptions)
            foreach (var subscription in _subscriptions) subscription.Publish(item);
    }

    private static CompanionCallOutcome Offline(Guid callId) => new(callId, "error",
        null, new CompanionErrorBody(DeviceOfflineCode, "The device is not connected.", false, true), false);

    // Reads hello, negotiates, runs the identity probe and owns the connection until it ends. Nothing
    // reaches tool dispatch before this admits the session.
    internal async Task RunConnectionAsync(WebSocket socket, AuthenticatedDevice device, CancellationToken cancellationToken)
    {
        CompanionHelloFrame hello;
        try
        {
            hello = await ReadHelloAsync(socket, cancellationToken);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or InvalidDataException or JsonException)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Device {Device} sent no valid hello: {Reason}", device.Device.Id, exception.GetType().Name);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "hello_required");
            return;
        }

        var protocol = Math.Min(hello.ProtocolMax, CompanionProtocol.Revision);
        if (protocol < hello.ProtocolMin || protocol < CompanionProtocol.MinimumRevision)
        {
            await RefuseAsync(socket, new CompanionRefusedFrame(
                CompanionProtocol.Errors.ProtocolUnsupported,
                $"Harness speaks protocol revisions {CompanionProtocol.MinimumRevision} to {CompanionProtocol.Revision}.",
                false));
            return;
        }

        var gate = _admissionGates.GetOrAdd(device.Device.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        CompanionDeviceSession session;
        CompanionWelcomeContext context;
        try
        {
            if (_sessions.TryGetValue(device.Device.Id, out var existing))
            {
                if (await existing.ProbeAsync(_options.ProbeDeadline, cancellationToken))
                {
                    await RefuseAsync(socket, new CompanionRefusedFrame(
                        CompanionProtocol.Errors.IdentityConflict, "Another live session is using this device identity.", true));
                    return;
                }
                existing.RequestClose(null, WebSocketCloseStatus.PolicyViolation, "replaced");
                _sessions.TryRemove(new KeyValuePair<Guid, CompanionDeviceSession>(device.Device.Id, existing));
            }

            var generation = Interlocked.Increment(ref _generation);
            var sessionId = Guid.NewGuid();
            var now = time.GetUtcNow();
            context = await persistence.GetWelcomeContextAsync(hello.Os, hello.Arch, hello.Version, cancellationToken);
            if (!await persistence.ApplyHelloAsync(device.Owner, device.Device.Id, ToUpdate(hello, device, generation), now, cancellationToken))
            {
                await RefuseAsync(socket, new CompanionRefusedFrame(
                    CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.", false));
                return;
            }
            var presence = new CompanionDevicePresence(
                device.Device.Id, device.Owner, sessionId, generation, protocol, hello.Hostname, hello.Os, hello.Arch, hello.Version,
                hello.Capabilities, hello.Desktop, hello.Shells, hello.Home, hello.AgentStopped, now, device.NotAfter);
            session = new CompanionDeviceSession(socket, presence, device.NotAfter, hello.LastNotificationId, persistence, this, time, logger, _options);
            if (device.WorkFenced) _fencedOwners[device.Owner] = 0;
            if (_fencedOwners.ContainsKey(device.Owner)) session.Fence(closeSession: false);
            _sessions[device.Device.Id] = session;
            // Again now it can be found: FenceOwner either saw this session or set what this reads.
            if (_fencedOwners.ContainsKey(device.Owner)) session.Fence(closeSession: false);
            session.SendWelcome(new CompanionWelcomeFrame(
                sessionId.ToString("D"), protocol,
                (int)_options.HeartbeatInterval.TotalSeconds, (int)_options.Liveness.TotalSeconds,
                context.CompanionUrl ?? hello.CompanionUrl, context.TrustGeneration, context.TrustPhase, context.Update, context.HarnessUrl));
            Publish(new CompanionDeviceConnected(device.Device.Id, sessionId, presence));
        }
        finally
        {
            gate.Release();
        }

        string reason;
        try
        {
            reason = await session.RunAsync(cancellationToken);
        }
        finally
        {
            // Generation-compared: a replaced session's delayed close never touches its successor.
            var removed = _sessions.TryRemove(new KeyValuePair<Guid, CompanionDeviceSession>(device.Device.Id, session));
            if (removed)
                try
                {
                    await persistence.TouchLastSeenAsync(device.Owner, device.Device.Id, time.GetUtcNow(), CancellationToken.None);
                }
                catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not record device last-seen on disconnect");
                }
        }
        Publish(new CompanionDeviceDisconnected(device.Device.Id, session.Presence.SessionId, reason));
    }

    private async Task<CompanionHelloFrame> ReadHelloAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.HelloDeadline);
        var buffer = new byte[CompanionProtocol.ControlMessageBytes];
        var count = 0;
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(count), deadline.Token);
            if (received.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("The first frame must be a text hello.");
            count += received.Count;
            if (received.EndOfMessage) break;
            if (count == buffer.Length) throw new InvalidDataException("The hello frame exceeds the control message limit.");
        }
        using var document = JsonDocument.Parse(buffer.AsMemory(0, count), CompanionFrames.DocumentOptions);
        if (!document.RootElement.TryGetProperty("type", out var type) || type.GetString() != "hello")
            throw new InvalidDataException("The first frame must be hello.");
        var hello = document.RootElement.Deserialize<CompanionHelloFrame>(CompanionFrames.ReadOptions)
            ?? throw new InvalidDataException("The hello frame is empty.");
        ValidateHello(hello);
        return hello;
    }

    private static void ValidateHello(CompanionHelloFrame hello)
    {
        if (!IsReportText(hello.Hostname, 255, false) || !IsReportText(hello.Os, 32, false)
            || !IsReportText(hello.OsVersion, 128, true) || !IsReportText(hello.Arch, 32, false)
            || !IsReportText(hello.Version, 128, false) || !IsReportText(hello.CredentialSerial, 128, true)
            || !IsReportText(hello.Home, 4096, true) || !IsReportText(hello.CompanionUrl, 300, true)
            || !IsReportText(hello.ServerCert.Serial, 128, true) || !IsReportText(hello.Update.State, 64, false)
            || !IsOptionalReportText(hello.Update.Version, 128) || !IsOptionalReportText(hello.Update.Error, 2000)
            || !IsOptionalReportText(hello.Trust.Error, 2000)
            || !IsOptionalReportText(hello.Desktop.Backend, 64) || !IsOptionalReportText(hello.Desktop.Reason, 2000)
            || hello.Capabilities.Count > MaxCapabilities || hello.Shells.Count > MaxShells
            || hello.Capabilities.Any(capability => !IsReportText(capability, 64, false))
            || hello.Shells.Any(shell => !IsReportText(shell.Name, 64, false) || !IsReportText(shell.Path, 4096, false))
            || hello.LastNotificationId < 0
            || hello.Trust.Generation is < 0 or > int.MaxValue
            || hello.Trust.SuccessorRootInstalled is < 0 or > int.MaxValue
            || hello.Trust.SuccessorCredentialInUse is < 0 or > int.MaxValue)
            throw new InvalidDataException("The hello frame has an invalid or oversized field.");
    }

    internal static bool IsReportText(string? value, int maximumLength, bool allowEmpty) =>
        value is not null && (allowEmpty || value.Length > 0) && value.Length <= maximumLength && !value.Any(char.IsControl);

    internal static bool IsOptionalReportText(string? value, int maximumLength) =>
        value is null || IsReportText(value, maximumLength, true);

    private static DeviceHelloUpdate ToUpdate(CompanionHelloFrame hello, AuthenticatedDevice device, long generation) => new(
        hello.Hostname, hello.Os, hello.OsVersion, hello.Arch, hello.Version, device.Serial,
        (int)hello.Trust.Generation, ToInt(hello.Trust.SuccessorRootInstalled), ToInt(hello.Trust.SuccessorCredentialInUse), hello.Trust.Error,
        hello.ServerCert.Serial, CompanionFrames.ParseTime(hello.ServerCert.NotAfter), hello.CompanionUrl.Length == 0 ? null : hello.CompanionUrl,
        hello.Update.State, hello.Update.Version, hello.Update.Error, hello.AgentStopped,
        CompanionFrames.CapabilitySummary(hello.Capabilities, hello.Desktop, hello.Shells, hello.Home), generation, hello.Home);

    internal static int? ToInt(long? value) => value is { } number ? checked((int)number) : null;

    private static async Task RefuseAsync(WebSocket socket, CompanionRefusedFrame refused)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.SendAsync(CompanionFrames.Encode("refused", refused), WebSocketMessageType.Text, true, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
            return;
        }
        await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, refused.Code);
    }

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.CloseOutputAsync(status, reason, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer is already gone; there is nothing further to tell it.
        }
    }
}
