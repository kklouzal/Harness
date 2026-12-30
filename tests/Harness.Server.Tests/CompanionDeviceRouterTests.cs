using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// The device router over real RFC 6455 framing on an in-memory duplex stream: the server side is the
// production code and the device side is this test.
public sealed class CompanionDeviceRouterTests
{
    private static readonly CompanionRouterOptions FastOptions = new()
    {
        HelloDeadline = TimeSpan.FromSeconds(5),
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        Liveness = TimeSpan.FromSeconds(10),
        ProbeDeadline = TimeSpan.FromMilliseconds(300),
        WriteTimeout = TimeSpan.FromSeconds(5),
        CancelGrace = TimeSpan.FromMilliseconds(300),
        DeadlineGrace = TimeSpan.FromMilliseconds(100),
        LastSeenInterval = TimeSpan.FromHours(1),
        UploadStall = TimeSpan.FromSeconds(5)
    };

    private sealed class FakePersistence : ICompanionRouterPersistence
    {
        internal readonly List<DeviceHelloUpdate> Hellos = [];
        internal readonly List<DeviceStateUpdate> States = [];
        internal readonly System.Collections.Concurrent.ConcurrentQueue<Guid> Owners = [];
        internal int LastSeenWrites;
        internal bool DeviceActive = true;
        internal Func<long?, Task<MissedNotifications>> Missed = _ => Task.FromResult(new MissedNotifications(0, []));
        internal readonly Dictionary<long, UserNotification> Notifications = [];

        public Task<MissedNotifications> ReadMissedNotificationsAsync(Guid ownerUserId, long? lastEventId, CancellationToken cancellationToken) =>
            ownerUserId == DeviceOwner ? Missed(lastEventId) : throw new InvalidOperationException("Not the device's owner.");

        public Task<UserNotification?> ReadNotificationAsync(Guid ownerUserId, long eventId, CancellationToken cancellationToken) =>
            Task.FromResult(ownerUserId == DeviceOwner ? Notifications.GetValueOrDefault(eventId) : null);

        public Task<CompanionWelcomeContext> GetWelcomeContextAsync(string os, string architecture, string version, CancellationToken cancellationToken) =>
            Task.FromResult(new CompanionWelcomeContext("https://companion.example.test", "https://harness.example.test", 1, "stable",
                new CompanionUpdateOffer("9.9.9+abc", new string('a', 64), 123, "executable")));

        public Task<bool> ApplyHelloAsync(Guid ownerUserId, Guid deviceId, DeviceHelloUpdate update, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Owners.Enqueue(ownerUserId);
            lock (Hellos) Hellos.Add(update);
            return Task.FromResult(DeviceActive);
        }

        public Task ApplyDeviceStateAsync(Guid ownerUserId, Guid deviceId, DeviceStateUpdate update, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Owners.Enqueue(ownerUserId);
            lock (States) States.Add(update);
            return Task.CompletedTask;
        }

        public Task TouchLastSeenAsync(Guid ownerUserId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Owners.Enqueue(ownerUserId);
            Interlocked.Increment(ref LastSeenWrites);
            return Task.CompletedTask;
        }
    }

    private static readonly Guid DeviceOwner = Guid.Parse("66666666-6666-4666-8666-666666666666");

    private static CompanionDevice DeviceRow(Guid id) => new(
        id, DeviceOwner, "active", "dev-01", "linux", null, "x86_64", null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null,
        null, null, null, null, null, null, null, null, null, null, null, null, null, null, false, null);

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                read.Dispose();
                write.Dispose();
            }
        }
    }

    internal sealed class FakeDevice : IAsyncDisposable
    {
        private readonly Pipe _toServer = new(new PipeOptions(pauseWriterThreshold: 0));
        private readonly Pipe _toDevice;
        internal readonly WebSocket Client;
        internal readonly WebSocket Server;

        // A slow link holds the server's send until the device reads; the other takes everything at once.
        internal FakeDevice(bool slowLink = false)
        {
            _toDevice = new(slowLink ? new PipeOptions(pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 1) : new PipeOptions(pauseWriterThreshold: 0));
            Client = WebSocket.CreateFromStream(new Duplex(_toDevice.Reader.AsStream(), _toServer.Writer.AsStream()), new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero });
            Server = WebSocket.CreateFromStream(new Duplex(_toServer.Reader.AsStream(), _toDevice.Writer.AsStream()), new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
        }

        internal Task SendAsync(string type, object frame)
        {
            var body = JsonSerializer.SerializeToNode(frame, CompanionFrames.ReadOptions)!.AsObject();
            body["type"] = type;
            return Client.SendAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        internal Task SendRawAsync(string text) =>
            Client.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

        internal Task SendHelloAsync(int min = 1, int max = 1, string hostname = "dev-01") => SendAsync("hello", Hello(min, max, hostname));

        internal static CompanionHelloFrame Hello(int min, int max, string hostname) => new(
            min, max, hostname, "linux", "Ubuntu 26.04", "x86_64", "0.1.0+abc", ["desktop.capture", "process.start"],
            new CompanionDesktopReadiness(true, "x11", null), [new CompanionShell("bash", "/bin/bash")],
            "aabb", new CompanionTrustState(1, null, null, null),
            new CompanionServerCertSeen("cc", "2027-01-01T00:00:00Z"), false,
            new CompanionUpdateState("idle", null, null), "/home/u", "https://companion.example.test");

        // The next text frame of one type, answering the server's heartbeats like a live device.
        internal async Task<JsonDocument> ReceiveAsync(string type, TimeSpan? timeout = null)
        {
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            var buffer = new byte[512 * 1024];
            while (true)
            {
                var count = 0;
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await Client.ReceiveAsync(buffer.AsMemory(count), deadline.Token);
                    if (received.MessageType == WebSocketMessageType.Close) throw new WebSocketException("closed: " + Client.CloseStatusDescription);
                    count += received.Count;
                }
                while (!received.EndOfMessage);
                if (received.MessageType == WebSocketMessageType.Binary)
                {
                    Chunks.Add(buffer.AsSpan(0, count).ToArray());
                    continue;
                }
                var document = JsonDocument.Parse(buffer.AsMemory(0, count));
                var got = document.RootElement.GetProperty("type").GetString();
                if (got == "heartbeat" && type != "heartbeat")
                {
                    await SendAsync("heartbeat_ack", new CompanionHeartbeatAckFrame(document.RootElement.GetProperty("seq").GetInt64()));
                    document.Dispose();
                    continue;
                }
                if (got == type) return document;
                Skipped.Add(got!);
                document.Dispose();
            }
        }

        // Everything the server had queued before it answered this heartbeat.
        internal async Task<IReadOnlyList<string>> DrainAsync()
        {
            Skipped.Clear();
            await SendAsync("heartbeat", new CompanionHeartbeatFrame(7));
            using var ack = await ReceiveAsync("heartbeat_ack");
            return Skipped;
        }

        internal readonly List<string> Skipped = [];

        internal readonly List<byte[]> Chunks = [];

        internal async Task WaitForCloseAsync(TimeSpan? timeout = null)
        {
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var received = await Client.ReceiveAsync(buffer.AsMemory(), deadline.Token);
                if (received.MessageType == WebSocketMessageType.Close) return;
            }
        }

        public ValueTask DisposeAsync()
        {
            Client.Abort();
            Server.Abort();
            _toServer.Writer.Complete();
            _toDevice.Writer.Complete();
            return ValueTask.CompletedTask;
        }
    }

    private static (CompanionDeviceRouter Router, FakePersistence Persistence) NewRouter(CompanionRouterOptions? options = null)
    {
        var persistence = new FakePersistence();
        return (new CompanionDeviceRouter(persistence, TimeProvider.System, NullLogger<CompanionDeviceRouter>.Instance, options ?? FastOptions), persistence);
    }

    internal static AuthenticatedDevice Authenticated(Guid id, DateTimeOffset? notAfter = null, Guid? owner = null) =>
        new(DeviceRow(id) with { OwnerUserId = owner ?? DeviceOwner }, "aabb", notAfter ?? DateTimeOffset.UtcNow.AddDays(30), 1, WorkFenced: false);

    private static async Task<(FakeDevice Device, Task Connection, Guid Session)> ConnectAsync(CompanionDeviceRouter router, Guid id, DateTimeOffset? notAfter = null, bool slowLink = false)
    {
        var device = new FakeDevice(slowLink);
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id, notAfter), CancellationToken.None);
        await device.SendHelloAsync();
        using var welcome = await device.ReceiveAsync("welcome");
        return (device, connection, Guid.Parse(welcome.RootElement.GetProperty("session_id").GetString()!));
    }

    [Fact]
    public async Task HelloIsAnsweredWithWelcomeAndPresenceReflectsTheDevice()
    {
        var (router, persistence) = NewRouter();
        var id = Guid.NewGuid();
        using var events = router.SubscribeEvents();
        var device = new FakeDevice();
        await using (device)
        {
            var connection = router.RunConnectionAsync(device.Server, Authenticated(id), CancellationToken.None);
            Assert.False(router.IsOnline(id));
            await device.SendHelloAsync();
            using var welcome = await device.ReceiveAsync("welcome");
            var root = welcome.RootElement;
            Assert.Equal(1, root.GetProperty("protocol").GetInt32());
            Assert.Equal("https://companion.example.test", root.GetProperty("companion_url").GetString());
            Assert.Equal("9.9.9+abc", root.GetProperty("update").GetProperty("version").GetString());
            Assert.True(router.IsOnline(id));
            Assert.True(router.HasCapability(id, "process.start"));
            Assert.False(router.HasCapability(id, "recording.start"));
            var presence = router.GetPresence(id)!;
            Assert.Equal("dev-01", presence.Hostname);
            Assert.Equal(DeviceOwner, presence.OwnerUserId);
            Assert.Equal("aabb", Assert.Single(persistence.Hellos).CredentialSerial);
            Assert.IsType<CompanionDeviceConnected>(await events.Events.ReadAsync(TestContext.Current.CancellationToken));

            await device.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
            Assert.Equal(1, persistence.LastSeenWrites);
            Assert.Equal([DeviceOwner, DeviceOwner], persistence.Owners);
            Assert.IsType<CompanionDeviceDisconnected>(await events.Events.ReadAsync(TestContext.Current.CancellationToken));
        }
    }

    // Multi-user 15.4: a fence refuses every call that is not stopping work, on any path, and closes the session so
    // the device cancels what it owns. Its reconnection starts fenced, and lifting the fence restores new work only.
    [Fact]
    public async Task AFencedSessionRefusesWorkClosesAndItsReconnectionStartsFenced()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            Assert.False(router.IsFenced(id));
            router.FenceOwner(Guid.NewGuid(), closeSessions: true);
            Assert.False(router.IsFenced(id));
            router.FenceOwner(DeviceOwner, closeSessions: true);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
        }

        var (back, reconnected, _) = await ConnectAsync(router, id);
        await using (back)
        {
            Assert.True(router.IsFenced(id));
            foreach (var method in new[] { CompanionProtocol.Methods.ProcessStart, CompanionProtocol.Methods.ProcessInspect, CompanionProtocol.Methods.CallInspect,
                CompanionProtocol.Methods.FileStat, CompanionProtocol.Methods.FileWrite, CompanionProtocol.Methods.DesktopCapture, CompanionProtocol.Methods.DesktopPerform,
                CompanionProtocol.Methods.RecordingStart, CompanionProtocol.Methods.ArtifactFromPath })
            {
                var refused = await router.CallAsync(id, new CompanionCall(method), TestContext.Current.CancellationToken);
                Assert.Equal(NodeErrors.AccountDisabled, refused.Error!.Code);
                Assert.False(refused.Sent);
                Assert.False(refused.Error.MayHaveExecuted);
            }
            using var content = new MemoryStream([1]);
            var upload = await router.UploadArtifactAsync(id, "/x", content, 1, new string('a', 64), null, null, TestContext.Current.CancellationToken);
            Assert.Equal(NodeErrors.AccountDisabled, upload.Error!.Code);
            using var sink = new MemoryStream();
            var read = await router.ReadArtifactRangeAsync(id, "artifact", 0, 16, sink, TestContext.Current.CancellationToken);
            Assert.Equal(NodeErrors.AccountDisabled, read.Outcome.Error!.Code);

            // Stopping what it was already given still reaches it.
            var cancel = router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.ProcessCancel, new CompanionJobParams("job"), TimeSpan.FromMilliseconds(50)), TestContext.Current.CancellationToken);
            using (var frame = await back.ReceiveAsync("call"))
                Assert.Equal(CompanionProtocol.Methods.ProcessCancel, frame.RootElement.GetProperty("method").GetString());
            Assert.True((await cancel).Sent);

            router.UnfenceOwner(DeviceOwner);
            Assert.False(router.IsFenced(id));
            var stat = router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.FileStat, new CompanionStatParams("/x"), TimeSpan.FromMilliseconds(50)), TestContext.Current.CancellationToken);
            using (var frame = await back.ReceiveAsync("call"))
                Assert.Equal(CompanionProtocol.Methods.FileStat, frame.RootElement.GetProperty("method").GetString());
            Assert.True((await stat).Sent);
        }
        await reconnected.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static async Task<(FakeDevice Device, Task Connection)> ConnectNotifiedAsync(CompanionDeviceRouter router, Guid id, long? lastEventId, Guid? owner = null)
    {
        var device = new FakeDevice();
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id, owner: owner), CancellationToken.None);
        var hello = FakeDevice.Hello(1, 1, "dev-01");
        await device.SendAsync("hello", hello with { Capabilities = [.. hello.Capabilities, CompanionProtocol.NotificationsCapability], LastNotificationId = lastEventId });
        using var welcome = await device.ReceiveAsync("welcome");
        Assert.Equal("https://harness.example.test", welcome.RootElement.GetProperty("harness_url").GetString());
        return (device, connection);
    }

    private static UserNotification Notification(long id, string kind = "turn_completed", Guid? owner = null, string title = "Fix the build") =>
        new(id, owner ?? DeviceOwner, kind, Guid.Parse("77777777-7777-4777-8777-777777777777"), Guid.NewGuid(), Guid.NewGuid(), null, title, "Claudia", DateTime.UtcNow);

    [Fact]
    public async Task ANotificationReachesOnlyTheOwnersCompanionsThatShowThem()
    {
        var (router, persistence) = NewRouter();
        var asked = new List<long?>();
        persistence.Missed = last => { asked.Add(last); return Task.FromResult(new MissedNotifications(40, [])); };
        var (older, _, _) = await ConnectAsync(router, Guid.NewGuid());
        var id = Guid.NewGuid();
        var (device, _) = await ConnectNotifiedAsync(router, id, 40);
        await using (older)
        await using (device)
        {
            using (var missed = await device.ReceiveAsync("missed_notifications"))
            {
                Assert.Equal(40, missed.RootElement.GetProperty("last_event_id").GetInt64());
                Assert.Equal(0, missed.RootElement.GetProperty("turn_completed").GetInt32());
            }
            Assert.Equal([40L], asked);

            router.Notify(Notification(41, owner: Guid.NewGuid()));
            router.Notify(Notification(42, title: "Line\none " + new string('x', 300)) with { Heartbeat = true });
            using (var shown = await device.ReceiveAsync("notification"))
            {
                var root = shown.RootElement;
                Assert.Equal(42, root.GetProperty("event_id").GetInt64());
                Assert.Equal("turn_completed", root.GetProperty("kind").GetString());
                Assert.Equal("77777777-7777-4777-8777-777777777777", root.GetProperty("conversation_id").GetString());
                Assert.Equal("Claudia", root.GetProperty("agent_name").GetString());
                Assert.True(root.GetProperty("heartbeat").GetBoolean());
                Assert.False(root.TryGetProperty("approval", out _));
                var title = root.GetProperty("conversation_title").GetString()!;
                Assert.StartsWith("Line one xxx", title, StringComparison.Ordinal);
                Assert.Equal(200, title.Length);
            }
            Assert.DoesNotContain("notification", await device.DrainAsync());
            // The companion without the capability would end its connection over a frame it cannot read.
            Assert.DoesNotContain("notification", await older.DrainAsync());

            router.FenceOwner(DeviceOwner, closeSessions: false);
            router.Notify(Notification(43));
            Assert.DoesNotContain("notification", await device.DrainAsync());
            router.UnfenceOwner(DeviceOwner);
            router.Notify(Notification(44));
            using (var back = await device.ReceiveAsync("notification")) Assert.Equal(44, back.RootElement.GetProperty("event_id").GetInt64());
            router.CloseDevice(id, "registration_removed", "This device's registration was removed.");
            router.Notify(Notification(45));
            using (await device.ReceiveAsync("refused")) Assert.DoesNotContain("notification", device.Skipped);
        }
    }

    [Fact]
    public async Task MissedNotificationsBecomeOneSummaryAndASingleOneIsShownAsItself()
    {
        var (router, persistence) = NewRouter();
        var question = Guid.NewGuid();
        persistence.Missed = _ => Task.FromResult(new MissedNotifications(9, [
            new(9, "turn_cancelled", null), new(8, "needs_input_reminder", question), new(7, "turn_completed", null), new(6, "needs_input", question), new(5, "turn_completed", null)]));
        var (device, _) = await ConnectNotifiedAsync(router, Guid.NewGuid(), 4);
        await using (device)
        {
            using var missed = await device.ReceiveAsync("missed_notifications");
            Assert.DoesNotContain("notification", device.Skipped);
            var root = missed.RootElement;
            Assert.Equal((9L, 1, 2, 1), (root.GetProperty("last_event_id").GetInt64(), root.GetProperty("needs_input").GetInt32(),
                root.GetProperty("turn_completed").GetInt32(), root.GetProperty("turn_failed").GetInt32()));
        }

        persistence.Missed = _ => Task.FromResult(new MissedNotifications(12, [new(12, "turn_completed", null)]));
        persistence.Notifications[12] = Notification(12);
        var (single, _) = await ConnectNotifiedAsync(router, Guid.NewGuid(), 9);
        await using (single)
        {
            using (var shown = await single.ReceiveAsync("notification")) Assert.Equal(12, shown.RootElement.GetProperty("event_id").GetInt64());
            using var missed = await single.ReceiveAsync("missed_notifications");
            Assert.Equal(0, missed.RootElement.GetProperty("turn_completed").GetInt32());
        }
    }

    // An event published while the missed ones are read can be in both: it is told once, whichever way it came first.
    [Fact]
    public async Task AnEventIsNotToldBothLiveAndAsMissed()
    {
        var (router, persistence) = NewRouter();
        var read = new TaskCompletionSource<MissedNotifications>(TaskCreationOptions.RunContinuationsAsynchronously);
        persistence.Missed = _ => read.Task;
        var (device, _) = await ConnectNotifiedAsync(router, Guid.NewGuid(), 0);
        await using (device)
        {
            router.Notify(Notification(3));
            using (var live = await device.ReceiveAsync("notification")) Assert.Equal(3, live.RootElement.GetProperty("event_id").GetInt64());
            read.SetResult(new(5, [new(5, "turn_failed", null), new(4, "turn_completed", null), new(3, "turn_completed", null)]));
            using (var missed = await device.ReceiveAsync("missed_notifications"))
                Assert.Equal((1, 1), (missed.RootElement.GetProperty("turn_completed").GetInt32(), missed.RootElement.GetProperty("turn_failed").GetInt32()));
            router.Notify(Notification(5));
            Assert.DoesNotContain("notification", await device.DrainAsync());
            router.Notify(Notification(6));
            using var next = await device.ReceiveAsync("notification");
            Assert.Equal(6, next.RootElement.GetProperty("event_id").GetInt64());
        }
    }

    // A connection admitted with its account already not active needs no callback to be fenced.
    [Fact]
    public async Task AConnectionAuthenticatedForAnInactiveAccountStartsFenced()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        await using var device = new FakeDevice();
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id) with { WorkFenced = true }, CancellationToken.None);
        await device.SendHelloAsync();
        using (await device.ReceiveAsync("welcome"))
            Assert.True(router.IsFenced(id));
        await device.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    // A55: outside the window, an explicit refusal and no session.
    [Theory]
    [InlineData(2, 5)]
    [InlineData(0, 0)]
    public async Task AnUnsupportedProtocolIsRefused(int min, int max)
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        await using var device = new FakeDevice();
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id), CancellationToken.None);
        await device.SendHelloAsync(min, max);
        using var refused = await device.ReceiveAsync("refused");
        Assert.Equal("protocol_unsupported", refused.RootElement.GetProperty("code").GetString());
        Assert.False(refused.RootElement.GetProperty("retryable").GetBoolean());
        await connection.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(router.IsOnline(id));
    }

    // A47: malformed, oversized or out-of-profile first frames get a bounded rejection and no session.
    [Theory]
    [InlineData("not json")]
    [InlineData("{\"type\":\"heartbeat\",\"seq\":1}")]
    [InlineData("{\"type\":\"hello\"}")]
    [InlineData("{\"type\":\"hello\",\"protocol_min\":\"one\"}")]
    public async Task AnInvalidHelloEndsTheConnectionWithoutASession(string frame)
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        await using var device = new FakeDevice();
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id), CancellationToken.None);
        await device.SendRawAsync(frame);
        await connection.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(router.IsOnline(id));
    }

    [Fact]
    public async Task AnOversizedHelloFieldIsRefused()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        await using var device = new FakeDevice();
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id), CancellationToken.None);
        await device.SendHelloAsync(hostname: new string('h', 256));
        await connection.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(router.IsOnline(id));
    }

    [Fact]
    public async Task NoHelloWithinTheDeadlineEndsTheConnection()
    {
        var (router, _) = NewRouter(new CompanionRouterOptions { HelloDeadline = TimeSpan.FromMilliseconds(100) });
        await using var device = new FakeDevice();
        await router.RunConnectionAsync(device.Server, Authenticated(Guid.NewGuid()), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    // A14: a live session answers the probe and survives; the new one gets a temporary refusal.
    [Fact]
    public async Task ALiveSessionSurvivesAndTheNewConnectionGetsIdentityConflict()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (first, firstConnection, firstSession) = await ConnectAsync(router, id);
        await using (first)
        {
            var answering = AnswerHeartbeatsAsync(first);
            await using var second = new FakeDevice();
            var secondConnection = router.RunConnectionAsync(second.Server, Authenticated(id), CancellationToken.None);
            await second.SendHelloAsync();
            using var refused = await second.ReceiveAsync("refused");
            Assert.Equal("identity_conflict", refused.RootElement.GetProperty("code").GetString());
            Assert.True(refused.RootElement.GetProperty("retryable").GetBoolean());
            await secondConnection.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(firstSession, router.GetPresence(id)!.SessionId);
            first.Client.Abort();
            await answering;
            await firstConnection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    private static async Task AnswerHeartbeatsAsync(FakeDevice device)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var received = await device.Client.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                if (received.MessageType != WebSocketMessageType.Text) return;
                using var document = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
                if (document.RootElement.GetProperty("type").GetString() == "heartbeat")
                    await device.SendAsync("heartbeat_ack", new CompanionHeartbeatAckFrame(document.RootElement.GetProperty("seq").GetInt64()));
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    // A12/A13: a dead session is replaced within the probe, and its delayed close leaves the successor online.
    [Fact]
    public async Task ADeadSessionIsReplacedAndItsDelayedCloseCannotTakeTheNewOneOffline()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        using var events = router.SubscribeEvents();
        var (first, firstConnection, firstSession) = await ConnectAsync(router, id);
        await using (first)
        {
            // The old device has gone silent: nothing reads the socket, so nothing answers the probe.
            await using var second = new FakeDevice();
            var started = System.Diagnostics.Stopwatch.StartNew();
            var secondConnection = router.RunConnectionAsync(second.Server, Authenticated(id), CancellationToken.None);
            await second.SendHelloAsync();
            using var welcome = await second.ReceiveAsync("welcome");
            var secondSession = Guid.Parse(welcome.RootElement.GetProperty("session_id").GetString()!);
            Assert.NotEqual(firstSession, secondSession);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Equal(secondSession, router.GetPresence(id)!.SessionId);

            await firstConnection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(secondSession, router.GetPresence(id)!.SessionId);
            Assert.True(router.IsOnline(id));

            second.Client.Abort();
            await secondConnection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
        }
    }

    [Fact]
    public async Task LivenessEndsASilentSession()
    {
        var (router, _) = NewRouter(new CompanionRouterOptions
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            Liveness = TimeSpan.FromMilliseconds(300),
            LastSeenInterval = TimeSpan.FromHours(1)
        });
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
        }
    }

    [Fact]
    public async Task HeartbeatsAreAcknowledgedAndCountAsLiveness()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            await device.SendAsync("heartbeat", new CompanionHeartbeatFrame(41));
            using var ack = await device.ReceiveAsync("heartbeat_ack");
            Assert.Equal(41, ack.RootElement.GetProperty("seq").GetInt64());
        }
    }

    [Fact]
    public async Task ASessionEndsWhenItsCertificateExpires()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id, DateTimeOffset.UtcNow.AddMilliseconds(500));
        await using (device)
        {
            using var refused = await device.ReceiveAsync("refused");
            Assert.Equal("certificate_expired", refused.RootElement.GetProperty("code").GetString());
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    // Section 18.2 step 4: the device hears why, and the pending call ends unknown rather than hanging.
    [Fact]
    public async Task RevocationClosesTheSessionAndSettlesPendingCalls()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var call = router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.ProcessStart, new { }, TimeSpan.FromSeconds(30)), CancellationToken.None);
            using (await device.ReceiveAsync("call")) { }
            router.CloseDevice(id, "registration_removed", "This device's registration was removed.");
            using var refused = await device.ReceiveAsync("refused");
            Assert.Equal("registration_removed", refused.RootElement.GetProperty("code").GetString());
            var outcome = await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("unknown", outcome.Status);
            Assert.Equal("outcome_unknown", outcome.Error!.Code);
            Assert.True(outcome.Error.MayHaveExecuted);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
        }
    }

    [Fact]
    public async Task ACallToAnOfflineDeviceReportsThatNothingRan()
    {
        var (router, _) = NewRouter();
        var outcome = await router.CallAsync(Guid.NewGuid(), new CompanionCall(CompanionProtocol.Methods.ProcessStart), CancellationToken.None);
        Assert.False(outcome.Sent);
        Assert.Equal("device_offline", outcome.Error!.Code);
        Assert.False(outcome.Error.MayHaveExecuted);
    }

    [Fact]
    public async Task ACallCorrelatesWithItsResultAndCarriesTheWireFields()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, session) = await ConnectAsync(router, id);
        await using (device)
        {
            var runId = Guid.NewGuid();
            var call = router.CallAsync(id, new CompanionCall(
                CompanionProtocol.Methods.DesktopDescribe, new { }, TimeSpan.FromSeconds(5), runId, new CompanionOrigin("Claudia", "Fix")), CancellationToken.None);
            using var frame = await device.ReceiveAsync("call");
            var root = frame.RootElement;
            Assert.Equal(1, root.GetProperty("protocol").GetInt32());
            Assert.Equal(session.ToString("D"), root.GetProperty("session_id").GetString());
            Assert.Equal(runId.ToString("D"), root.GetProperty("run_id").GetString());
            Assert.Equal("desktop.describe", root.GetProperty("method").GetString());
            Assert.Equal(5000, root.GetProperty("timeout_ms").GetInt64());
            var expires = DateTimeOffset.Parse(root.GetProperty("expires_at").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(expires <= DateTimeOffset.UtcNow.AddSeconds(5));
            var callId = root.GetProperty("call_id").GetString()!;

            // A result for nothing is harmless; only the matching one completes the call.
            await device.SendAsync("result", new CompanionResultFrame(Guid.NewGuid().ToString("D"), "ok", null, null));
            Assert.False(call.IsCompleted);
            using var payload = JsonDocument.Parse("{\"value\":7}");
            await device.SendAsync("result", new CompanionResultFrame(callId, "ok", payload.RootElement.Clone(), null));
            var outcome = await call.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(outcome.IsOk);
            Assert.Equal(7, outcome.Result!.Value.GetProperty("value").GetInt32());
        }
    }

    [Fact]
    public async Task CancellationSendsCancelAndReportsTheDevicesTerminalResult()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            using var cancel = new CancellationTokenSource();
            var call = router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.ProcessStart, new { }, TimeSpan.FromSeconds(30)), cancel.Token);
            using var frame = await device.ReceiveAsync("call");
            var callId = frame.RootElement.GetProperty("call_id").GetString()!;
            cancel.Cancel();
            using var cancelFrame = await device.ReceiveAsync("cancel");
            Assert.Equal(callId, cancelFrame.RootElement.GetProperty("call_id").GetString());
            await device.SendAsync("result", new CompanionResultFrame(callId, "cancelled", null, null));
            Assert.Equal("cancelled", (await call.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Status);
        }
    }

    [Fact]
    public async Task ADeadlineWithNoResultIsAnUnknownOutcomeForEffectsOnly()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var effect = await router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.ProcessStart, new { }, TimeSpan.FromMilliseconds(100)), CancellationToken.None);
            Assert.Equal("unknown", effect.Status);
            Assert.True(effect.Error!.MayHaveExecuted);
            var read = await router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.FileStat, new { }, TimeSpan.FromMilliseconds(100)), CancellationToken.None);
            Assert.Equal("unknown", read.Status);
            Assert.False(read.Error!.MayHaveExecuted);
        }
    }

    [Fact]
    public async Task AnOversizedCallIsRefusedBeforeAnyEffect()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            // JSON escaping makes the encoded size larger than the argument bytes.
            var quotes = new string('"', (int)CompanionProtocol.ControlMessageBytes / 2 + 16);
            var outcome = await router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.ProcessStart, new { text = quotes }), CancellationToken.None);
            Assert.False(outcome.Sent);
            Assert.Equal("request_too_large", outcome.Error!.Code);
            Assert.False(outcome.Error.MayHaveExecuted);
        }
    }

    [Fact]
    public async Task PendingCallsAreBoundedWithOverload()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            using var cancel = new CancellationTokenSource();
            var calls = Enumerable.Range(0, (int)CompanionProtocol.PendingCalls)
                .Select(_ => router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.FileStat, new { }, TimeSpan.FromSeconds(30)), cancel.Token))
                .ToArray();
            var over = await router.CallAsync(id, new CompanionCall(CompanionProtocol.Methods.FileStat, new { }, TimeSpan.FromSeconds(30)), CancellationToken.None);
            Assert.Equal("overload", over.Error!.Code);
            Assert.True(over.Error.Retryable);
            cancel.Cancel();
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"seq\":1}")]
    [InlineData("{\"type\":\"unknown_frame\"}")]
    [InlineData("{\"type\":\"hello\",\"protocol_min\":1}")]
    [InlineData("{\"type\":\"result\",\"call_id\":\"x\",\"status\":\"weird\"}")]
    [InlineData("{\"type\":\"artifact_ack\",\"transfer_id\":\"not-a-uuid\",\"next_offset\":1}")]
    public async Task AMalformedFrameEndsTheSession(string frame)
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            await device.SendRawAsync(frame);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
        }
    }

    [Fact]
    public async Task AnOversizedMessageEndsTheSessionWithoutUnboundedBuffering()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var huge = new byte[(int)CompanionProtocol.ArtifactChunkBytes + (int)CompanionProtocol.ArtifactHeaderBytes + 1];
            await device.Client.SendAsync(huge, WebSocketMessageType.Binary, true, CancellationToken.None);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(router.IsOnline(id));
        }
    }

    [Fact]
    public async Task DeviceStateUpdatesPresenceAndIsPersisted()
    {
        var (router, persistence) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            await device.SendAsync("device_state", new CompanionDeviceStateFrame(
                "renamed", new CompanionDesktopReadiness(false, "x11", "locked"), true, new CompanionUpdateState("downloading", "2.0.0", null),
                new CompanionTrustState(1, 2, null, null), "https://companion.example.test", null, new CompanionServerCertSeen("dd", "2027-02-01T00:00:00Z")));
            await WaitUntilAsync(() => { lock (persistence.States) return persistence.States.Count == 1; });
            var state = persistence.States[0];
            Assert.Equal("renamed", state.Hostname);
            Assert.True(state.AgentStopped);
            Assert.Equal(2, state.SuccessorRootAck);
            Assert.Equal("https://companion.example.test", state.CompanionUrlAck);
            Assert.Equal("dd", state.ServerCertSerial);
            var presence = router.GetPresence(id)!;
            Assert.Equal("renamed", presence.Hostname);
            Assert.True(presence.AgentStopped);
            Assert.False(presence.Desktop.Ready);
        }
    }

    [Fact]
    public async Task JobStateAndDesktopLostReachSubscribers()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        using var events = router.SubscribeEvents();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            Assert.IsType<CompanionDeviceConnected>(await events.Events.ReadAsync(TestContext.Current.CancellationToken));
            await device.SendAsync("job_state", new CompanionJobStateFrame("job-1", "exited", 0, null, null));
            var job = Assert.IsType<CompanionJobStateChanged>(await events.Events.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal("job-1", job.Job.JobId);
            await device.SendAsync("desktop_lost", new CompanionDesktopLostFrame("d-1", "lease_expired"));
            Assert.Equal("lease_expired", Assert.IsType<CompanionDesktopLost>(await events.Events.ReadAsync(TestContext.Current.CancellationToken)).Lost.Reason);
        }
    }

    [Fact]
    public async Task EventSubscriptionsDropTheOldestWhenFullAndCountIt()
    {
        var (router, _) = NewRouter();
        using var events = router.SubscribeEvents(1);
        router.Publish(new CompanionJobStateChanged(Guid.NewGuid(), Guid.NewGuid(), new CompanionJobStateFrame("a", "running", null, null, null)));
        router.Publish(new CompanionJobStateChanged(Guid.NewGuid(), Guid.NewGuid(), new CompanionJobStateFrame("b", "running", null, null, null)));
        Assert.Equal(1, events.Dropped);
        Assert.Equal("b", Assert.IsType<CompanionJobStateChanged>(await events.Events.ReadAsync(TestContext.Current.CancellationToken)).Job.JobId);
    }

    private static byte[] ChunkFrame(Guid transfer, long offset, byte[] payload, byte version = 1)
    {
        var message = new byte[29 + payload.Length];
        message[0] = version;
        transfer.TryWriteBytes(message.AsSpan(1, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(message.AsSpan(17, 8), (ulong)offset);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(25, 4), (uint)payload.Length);
        payload.CopyTo(message.AsSpan(29));
        return message;
    }

    // Section 16.2's download direction: bytes, then an acknowledgment only after the consumer wrote
    // them, then the result; absolute offsets; final digest over repeated ranges.
    [Fact]
    public async Task AnArtifactDownloadsByAcknowledgedRangesAndVerifiesItsDigest()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var content = RandomNumberGenerator.GetBytes((int)CompanionProtocol.ArtifactChunkBytes + 1000);
            var digest = Convert.ToHexStringLower(SHA256.HashData(content));
            using var destination = new MemoryStream();
            var download = router.DownloadArtifactAsync(id, "artifact-1", destination, CancellationToken.None);
            var offset = 0;
            while (offset < content.Length)
            {
                using var call = await device.ReceiveAsync("call");
                var parameters = call.RootElement.GetProperty("params");
                Assert.Equal("artifact.read", call.RootElement.GetProperty("method").GetString());
                Assert.Equal(offset, parameters.GetProperty("offset").GetInt64());
                var length = parameters.GetProperty("length").GetInt32();
                Assert.True(length <= CompanionProtocol.ArtifactChunkBytes);
                var transfer = Guid.Parse(parameters.GetProperty("transfer_id").GetString()!);
                var slice = content.AsSpan(offset, Math.Min(length, content.Length - offset)).ToArray();
                await device.Client.SendAsync(ChunkFrame(transfer, offset, slice), WebSocketMessageType.Binary, true, CancellationToken.None);
                using var ack = await device.ReceiveAsync("artifact_ack");
                Assert.Equal(transfer.ToString("D"), ack.RootElement.GetProperty("transfer_id").GetString());
                Assert.Equal(offset + slice.Length, ack.RootElement.GetProperty("next_offset").GetInt64());
                offset += slice.Length;
                var result = JsonSerializer.SerializeToElement(new CompanionArtifactReadResult(
                    transfer.ToString("D"), offset - slice.Length, slice.Length, content.Length, digest, "video/mp4", true));
                await device.SendAsync("result", new CompanionResultFrame(call.RootElement.GetProperty("call_id").GetString()!, "ok", result, null));
            }
            var read = await download.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(read.Outcome.IsOk);
            Assert.Equal(content.Length, read.BytesWritten);
            Assert.Equal(content, destination.ToArray());
        }
    }

    // Removed after this connection authenticated, and before admission: CloseDevice had no session to close.
    [Fact]
    public async Task ADeviceRevokedDuringAdmissionIsToldSoAndGetsNoSession()
    {
        var (router, persistence) = NewRouter();
        persistence.DeviceActive = false;
        var id = Guid.NewGuid();
        await using var device = new FakeDevice();
        var connection = router.RunConnectionAsync(device.Server, Authenticated(id, DateTimeOffset.UtcNow.AddHours(1)), CancellationToken.None);
        await device.SendHelloAsync();
        using var refused = await device.ReceiveAsync("refused");
        Assert.Equal("registration_removed", refused.RootElement.GetProperty("code").GetString());
        await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(router.IsOnline(id));
    }

    // An enrolled device's word for a size it then writes to Harness's disk.
    [Fact]
    public async Task AnArtifactAnnouncedOverTheDeviceStoreIsRefused()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var slice = new byte[100];
            using var destination = new MemoryStream();
            var download = router.DownloadArtifactAsync(id, "artifact-1", destination, CancellationToken.None);
            using var call = await device.ReceiveAsync("call");
            var transfer = Guid.Parse(call.RootElement.GetProperty("params").GetProperty("transfer_id").GetString()!);
            await device.Client.SendAsync(ChunkFrame(transfer, 0, slice), WebSocketMessageType.Binary, true, CancellationToken.None);
            using var ack = await device.ReceiveAsync("artifact_ack");
            var result = JsonSerializer.SerializeToElement(new CompanionArtifactReadResult(
                transfer.ToString("D"), 0, slice.Length, CompanionProtocol.ArtifactStorageBytes + 1, new string('a', 64), "video/mp4", true));
            await device.SendAsync("result", new CompanionResultFrame(call.RootElement.GetProperty("call_id").GetString()!, "ok", result, null));
            var read = await download.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(read.Outcome.IsOk);
            Assert.Equal(CompanionProtocol.Errors.StorageLimit, read.Outcome.Error?.Code);
        }
    }

    [Fact]
    public async Task AWrongFinalDigestIsReported()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var content = new byte[100];
            using var destination = new MemoryStream();
            var download = router.DownloadArtifactAsync(id, "artifact-1", destination, CancellationToken.None);
            using var call = await device.ReceiveAsync("call");
            var transfer = Guid.Parse(call.RootElement.GetProperty("params").GetProperty("transfer_id").GetString()!);
            await device.Client.SendAsync(ChunkFrame(transfer, 0, content), WebSocketMessageType.Binary, true, CancellationToken.None);
            using (await device.ReceiveAsync("artifact_ack")) { }
            var result = JsonSerializer.SerializeToElement(new CompanionArtifactReadResult(
                transfer.ToString("D"), 0, content.Length, content.Length, new string('0', 64), "video/mp4", true));
            await device.SendAsync("result", new CompanionResultFrame(call.RootElement.GetProperty("call_id").GetString()!, "ok", result, null));
            var read = await download.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("digest_mismatch", read.Outcome.Error!.Code);
        }
    }

    [Theory]
    [InlineData(1, 0, 16)] // Skips ahead of the next expected offset.
    [InlineData(0, 0, 200)] // Runs past the accepted range.
    public async Task AChunkOutsideItsRangeEndsTheConnection(long offset, int unused, int length)
    {
        _ = unused;
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            using var destination = new MemoryStream();
            var read = router.ReadArtifactRangeAsync(id, "artifact-1", 0, 100, destination, CancellationToken.None);
            using var call = await device.ReceiveAsync("call");
            var transfer = Guid.Parse(call.RootElement.GetProperty("params").GetProperty("transfer_id").GetString()!);
            await device.Client.SendAsync(ChunkFrame(transfer, offset, new byte[length]), WebSocketMessageType.Binary, true, CancellationToken.None);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var outcome = await read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(outcome.Outcome.IsOk);
        }
    }

    [Fact]
    public async Task ADeclaredLengthThatDisagreesWithTheMessageEndsTheConnection()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var frame = ChunkFrame(Guid.NewGuid(), 0, new byte[10]);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(25, 4), 11);
            await device.Client.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    // Section 16.2's upload direction: at most 4 MiB unacknowledged, a duplicate acknowledgment
    // returns no extra credit, and control frames keep flowing between chunks.
    [Fact]
    public async Task AnUploadStopsAtTheCreditLimitAndResumesOnAcknowledgment()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            var total = (int)CompanionProtocol.ArtifactOutstandingBytes + (int)CompanionProtocol.ArtifactChunkBytes * 2;
            var content = RandomNumberGenerator.GetBytes(total);
            var digest = Convert.ToHexStringLower(SHA256.HashData(content));
            using var source = new MemoryStream(content);
            var upload = router.UploadArtifactAsync(id, "/tmp/file", source, total, digest, null, null, CancellationToken.None);

            using var begin = await device.ReceiveAsync("call");
            Assert.Equal("artifact.write_begin", begin.RootElement.GetProperty("method").GetString());
            Assert.Equal(total, begin.RootElement.GetProperty("params").GetProperty("size").GetInt64());
            var transfer = begin.RootElement.GetProperty("params").GetProperty("transfer_id").GetString()!;
            await device.SendAsync("result", new CompanionResultFrame(begin.RootElement.GetProperty("call_id").GetString()!, "ok", null, null));

            var received = new List<byte>();
            var limit = (int)(CompanionProtocol.ArtifactOutstandingBytes / CompanionProtocol.ArtifactChunkBytes);
            for (var index = 0; index < limit; index++)
                received.AddRange(await ReceiveChunkAsync(device, transfer, received.Count));
            // The credit window is full: no chunk may arrive until an acknowledgment returns credit.
            // A cancelled WebSocket read would abort the socket, so the read stays pending instead.
            var pending = ReceiveChunkAsync(device, transfer, received.Count);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);

            await device.SendAsync("artifact_ack", new CompanionArtifactAckFrame(transfer, CompanionProtocol.ArtifactChunkBytes));
            await device.SendAsync("artifact_ack", new CompanionArtifactAckFrame(transfer, CompanionProtocol.ArtifactChunkBytes));
            received.AddRange(await pending);
            pending = ReceiveChunkAsync(device, transfer, received.Count);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);

            await device.SendAsync("artifact_ack", new CompanionArtifactAckFrame(transfer, received.Count));
            received.AddRange(await pending);
            await device.SendAsync("artifact_ack", new CompanionArtifactAckFrame(transfer, total));
            Assert.Equal(content, received.ToArray());

            using var end = await device.ReceiveAsync("call");
            Assert.Equal("artifact.write_end", end.RootElement.GetProperty("method").GetString());
            var result = JsonSerializer.SerializeToElement(new CompanionWriteResult("/tmp/file", total, digest));
            await device.SendAsync("result", new CompanionResultFrame(end.RootElement.GetProperty("call_id").GetString()!, "ok", result, null));
            Assert.True((await upload.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).IsOk);
        }
    }

    [Fact]
    public async Task AnAcknowledgmentBeyondTheBytesSentEndsTheConnection()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, connection, _) = await ConnectAsync(router, id);
        await using (device)
        {
            using var source = new MemoryStream(new byte[100]);
            var upload = router.UploadArtifactAsync(id, "/tmp/file", source, 100, new string('0', 64), null, null, CancellationToken.None);
            using var begin = await device.ReceiveAsync("call");
            var transfer = begin.RootElement.GetProperty("params").GetProperty("transfer_id").GetString()!;
            await device.SendAsync("result", new CompanionResultFrame(begin.RootElement.GetProperty("call_id").GetString()!, "ok", null, null));
            await ReceiveChunkAsync(device, transfer, 0);
            await device.SendAsync("artifact_ack", new CompanionArtifactAckFrame(transfer, 101));
            await connection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var outcome = await upload.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(outcome.IsOk);
        }
    }

    // Control frames go before chunks, so a chunk still queued when its upload is cancelled would follow the abort,
    // and a device ends the connection over a chunk of a transfer it does not know.
    [Fact]
    public async Task ACancelledUploadsQueuedChunkIsNotSentAfterItsAbort()
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id, slowLink: true);
        await using (device)
        {
            var content = new byte[(int)CompanionProtocol.ArtifactChunkBytes];
            using var cancel = new CancellationTokenSource();
            async Task<(Task<CompanionCallOutcome> Upload, string Transfer, string Call)> BeginAsync(string path, CancellationToken token)
            {
                var upload = router.UploadArtifactAsync(id, path, new MemoryStream(content), content.Length, new string('0', 64), null, null, token);
                using var begin = await device.ReceiveAsync("call");
                return (upload, begin.RootElement.GetProperty("params").GetProperty("transfer_id").GetString()!, begin.RootElement.GetProperty("call_id").GetString()!);
            }
            var (first, firstTransfer, firstCall) = await BeginAsync("/tmp/first", CancellationToken.None);
            var (second, secondTransfer, secondCall) = await BeginAsync("/tmp/second", cancel.Token);
            // The first one's chunk holds the link, so the second one's waits behind it.
            foreach (var call in new[] { firstCall, secondCall })
            {
                await device.SendAsync("result", new CompanionResultFrame(call, "ok", null, null));
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

            using var abort = await device.ReceiveAsync("call");
            Assert.Equal(CompanionProtocol.Methods.ArtifactWriteAbort, abort.RootElement.GetProperty("method").GetString());
            Assert.Equal(secondTransfer, abort.RootElement.GetProperty("params").GetProperty("transfer_id").GetString());
            await device.SendAsync("artifact_ack", new CompanionArtifactAckFrame(firstTransfer, content.Length));
            using var end = await device.ReceiveAsync("call");
            Assert.Equal(CompanionProtocol.Methods.ArtifactWriteEnd, end.RootElement.GetProperty("method").GetString());
            await device.SendAsync("result", new CompanionResultFrame(end.RootElement.GetProperty("call_id").GetString()!, "ok", null, null));
            Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).IsOk);
            Assert.Equal(Guid.Parse(firstTransfer), new Guid(Assert.Single(device.Chunks).AsSpan(1, 16), bigEndian: true));
        }
    }

    // Only write_end publishes. An upload that ends before it has a certain outcome, and the device is told to drop
    // whatever its unanswered write_begin may have opened.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUploadThatNeverReachedItsEndWroteNothing(bool connectionLost)
    {
        var (router, _) = NewRouter();
        var id = Guid.NewGuid();
        var (device, _, _) = await ConnectAsync(router, id);
        await using (device)
        {
            using var cancel = new CancellationTokenSource();
            var upload = router.UploadArtifactAsync(id, "/tmp/file", new MemoryStream(new byte[10]), 10, new string('0', 64), null, null, cancel.Token);
            using var begin = await device.ReceiveAsync("call");
            if (connectionLost) device.Client.Abort();
            else
            {
                cancel.Cancel();
                using var abort = await device.ReceiveAsync("call");
                Assert.Equal(CompanionProtocol.Methods.ArtifactWriteAbort, abort.RootElement.GetProperty("method").GetString());
                Assert.Equal(begin.RootElement.GetProperty("params").GetProperty("transfer_id").GetString(), abort.RootElement.GetProperty("params").GetProperty("transfer_id").GetString());
            }
            var outcome = await upload.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("error", outcome.Status);
            Assert.False(outcome.Error!.MayHaveExecuted);
            Assert.EndsWith("Nothing was written.", outcome.Error.Message);
        }
    }

    private static async Task<byte[]> ReceiveChunkAsync(FakeDevice device, string transfer, long expectedOffset)
    {
        var message = await ReceiveAnyAsync(device, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, message[0]);
        Assert.Equal(Guid.Parse(transfer), new Guid(message.AsSpan(1, 16), bigEndian: true));
        Assert.Equal((ulong)expectedOffset, BinaryPrimitives.ReadUInt64BigEndian(message.AsSpan(17, 8)));
        Assert.Equal((uint)(message.Length - 29), BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(25, 4)));
        return message[29..];
    }

    private static async Task<byte[]> ReceiveAnyAsync(FakeDevice device, CancellationToken token)
    {
        var buffer = new byte[(int)CompanionProtocol.ArtifactChunkBytes + 64];
        while (true)
        {
            var count = 0;
            ValueWebSocketReceiveResult received;
            do
            {
                received = await device.Client.ReceiveAsync(buffer.AsMemory(count), token);
                count += received.Count;
            }
            while (!received.EndOfMessage);
            if (received.MessageType == WebSocketMessageType.Binary) return buffer[..count];
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (document.RootElement.GetProperty("type").GetString() == "heartbeat")
                await device.SendAsync("heartbeat_ack", new CompanionHeartbeatAckFrame(document.RootElement.GetProperty("seq").GetInt64()));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition()) return;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        Assert.True(condition());
    }
}
