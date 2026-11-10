using System.Security.Cryptography;
using System.Net;
using System.Text.Json;
using Lib.Net.Http.WebPush;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UserNotificationsTests
{
    [Fact]
    public async Task DefaultPushTransportDoesNotFollowAnActualLoopbackRedirect()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var redirected = 0;
        app.MapPost("/start", async context =>
        {
            await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
            context.Response.StatusCode = 307;
            context.Response.Headers.Location = "/destination";
        });
        app.MapPost("/destination", context =>
        {
            Interlocked.Increment(ref redirected);
            context.Response.StatusCode = 201;
            return Task.CompletedTask;
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        var origin = Assert.Single(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses);
        var keys = P256Keys();
        using var transport = new WebPushTransport(new(true, keys.Public, keys.Private, "mailto:operator@example.test"));
        var subscription = new PushSubscription { Endpoint = origin + "/start" };
        subscription.SetKey(PushEncryptionKeyName.P256DH, keys.Public);
        subscription.SetKey(PushEncryptionKeyName.Auth, Key(16));
        var error = await Assert.ThrowsAsync<PushServiceClientException>(() =>
            transport.Client.RequestPushMessageDeliveryAsync(subscription, new PushMessage("isolated fixture"),
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(HttpStatusCode.TemporaryRedirect, error.StatusCode);
        Assert.Equal(0, Volatile.Read(ref redirected));
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Created, true)]
    [InlineData(HttpStatusCode.Accepted, true)]
    [InlineData(HttpStatusCode.TemporaryRedirect, false)]
    [InlineData(HttpStatusCode.Gone, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task PushTransportPreservesStatusWithoutReadingOrReplayingUntrustedBody(HttpStatusCode status, bool accepted)
    {
        var keys = P256Keys();
        var body = new UnreadablePushBody();
        var handler = new PushReplyHandler(() => new(status)
        {
            Content = body,
            Headers = { Location = new Uri("https://127.0.0.1/private"), RetryAfter = new(TimeSpan.FromHours(1)) }
        });
        using var transport = new WebPushTransport(new(true, keys.Public, keys.Private, "mailto:operator@example.test"), handler);
        var subscription = new PushSubscription { Endpoint = "https://fcm.googleapis.com/fcm/send/isolated" };
        subscription.SetKey(PushEncryptionKeyName.P256DH, keys.Public);
        subscription.SetKey(PushEncryptionKeyName.Auth, Key(16));
        var send = transport.Client.RequestPushMessageDeliveryAsync(subscription, new PushMessage("fixture"),
            TestContext.Current.CancellationToken);
        if (accepted) await send.WaitAsync(TimeSpan.FromSeconds(2));
        else
        {
            var error = await Assert.ThrowsAsync<PushServiceClientException>(() => send.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(status, error.StatusCode);
            Assert.Equal(string.Empty, error.Body);
        }
        Assert.Equal(1, handler.Calls);
        Assert.True(body.Disposed);
        Assert.Equal(0, body.Reads);
        transport.Dispose();
        Assert.True(handler.Disposed);
        Assert.Throws<ObjectDisposedException>(() => transport.Client);
    }

    [Fact]
    public async Task NotificationWorkerReleasesOwnedPushResourcesAfterCancellationJoinsReadinessWait()
    {
        var keys = P256Keys();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Postgres"] = "Host=unused;Database=unused" }).Build();
        using var broadcaster = new UserNotificationBroadcaster();
        using var worker = new UserNotificationWorker(configuration, new DatabaseInitializationReadiness(), broadcaster,
            new(true, keys.Public, keys.Private, "mailto:operator@example.test"), NullLogger<UserNotificationWorker>.Instance);
        var transport = Assert.IsType<WebPushTransport>(typeof(UserNotificationWorker)
            .GetField("_push", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(worker));
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var execution = worker.ExecuteTask!;
        worker.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Throws<ObjectDisposedException>(() => transport.Client);
    }

    // Dispose claims the transport when the loop has not entered, releasing it before Dispose returns, and a loop that
    // starts afterwards ends canceled without using it. (Before: the release waited on ExecuteTask, and a loop that
    // started later ran on with a transport it no longer owned.)
    [Fact]
    public async Task ALoopThatStartsAfterDisposeNeverUsesTheReleasedTransport()
    {
        var keys = P256Keys();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Postgres"] = "Host=unused;Database=unused" }).Build();
        using var broadcaster = new UserNotificationBroadcaster();
        using var worker = new UserNotificationWorker(configuration, new DatabaseInitializationReadiness(), broadcaster,
            new(true, keys.Public, keys.Private, "mailto:operator@example.test"), NullLogger<UserNotificationWorker>.Instance);
        var transport = Assert.IsType<WebPushTransport>(typeof(UserNotificationWorker)
            .GetField("_push", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(worker));
        worker.Dispose();
        Assert.Throws<ObjectDisposedException>(() => transport.Client);
        try { await worker.StartAsync(TestContext.Current.CancellationToken); }
        catch (OperationCanceledException) { /* The loop already ended. */ }
        // The readiness this loop would wait on never comes: only a loop that refused to start completes.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class PushReplyHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        internal int Calls;
        internal bool Disposed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(response());
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    private sealed class UnreadablePushBody : HttpContent
    {
        internal int Reads;
        internal bool Disposed;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Reads++;
            throw new InvalidOperationException("An untrusted error body must never be read.");
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    [Fact]
    public void WebPushConfigurationIsOptionalButNeverPartiallyEnabled()
    {
        var keys = P256Keys();
        var disabled = WebPushSettings.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.False(disabled.Enabled);
        Assert.False(WebPushSettings.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebPush:PublicKey"] = " ",
                ["WebPush:PrivateKey"] = "",
                ["WebPush:Subject"] = "\t"
            }).Build()).Enabled);

        var partial = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["WebPush:PublicKey"] = keys.Public }).Build();
        Assert.Throws<InvalidOperationException>(() =>
            WebPushSettings.FromConfiguration(partial));

        var enabled = WebPushSettings.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebPush:PublicKey"] = keys.Public,
                ["WebPush:PrivateKey"] = keys.Private,
                ["WebPush:Subject"] = "https://harness.example.test"
            }).Build());
        Assert.True(enabled.Enabled);
        Assert.Equal(65, WebPushSettings.DecodeBase64Url(enabled.PublicKey!)!.Length);

        var mismatched = P256Keys();
        Assert.Throws<InvalidOperationException>(() =>
            WebPushSettings.FromConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WebPush:PublicKey"] = keys.Public,
                    ["WebPush:PrivateKey"] = mismatched.Private,
                    ["WebPush:Subject"] = "mailto:operator@example.test"
                }).Build()));
    }

    [Fact]
    public void PushSubscriptionsAcceptOnlyKnownHttpsServicesAndExactKeyMaterial()
    {
        var publicKey = P256Keys().Public;
        Assert.True(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/fcm/send/example", publicKey, Key(16)),
            out var endpoint, out var error), error);
        Assert.Equal("fcm.googleapis.com", endpoint!.Host);

        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "http://fcm.googleapis.com/fcm/send/example", publicKey, Key(16)),
            out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://127.0.0.1/push", publicKey, Key(16)), out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com:8443/push", publicKey, Key(16)), out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/fcm/send/example", Key(64), Key(16)),
            out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/fcm/send/example", $" {publicKey}", Key(16)),
            out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/fcm/send/example",
            Encode([4, .. new byte[64]]), Key(16)),
            out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/fcm/send/example", null!, Key(16)),
            out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/" + new string('x', 4096), publicKey, Key(16)),
            out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            null!, publicKey, Key(16)), out _, out _));
        Assert.False(UserNotificationEndpoints.TryValidateSubscription(new(
            "https://fcm.googleapis.com/fcm/send/example", new string('A', 100_000), Key(16)),
            out _, out _));
    }

    [Fact]
    public void PushKeyDecodeRejectsOversizedInputBeforeAllocatingDecodedBytes()
    {
        Assert.Equal(65, WebPushSettings.DecodeBase64Url(Convert.ToBase64String(new byte[65]))!.Length);
        Assert.Null(WebPushSettings.DecodeBase64Url(new string('A', 89)));
        var oversized = new string('A', 1_000_000);
        // Warm the guard; the input allocation is deliberately outside the
        // measurement. This is a resource-bound assertion, not a speedup claim.
        Assert.Null(WebPushSettings.DecodeBase64Url(oversized));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(WebPushSettings.DecodeBase64Url(oversized));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1024);
    }

    [Fact]
    public async Task OwnerBroadcasterScopesEventsAndAttentionSignals()
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        using var a = broadcaster.Subscribe(ownerA);
        using var b = broadcaster.Subscribe(ownerB);
        Assert.NotNull(a);
        Assert.NotNull(b);

        broadcaster.NotifyAttentionChanged(ownerA);
        var item = await a!.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(item.AttentionChanged);
        Assert.False(b!.Reader.TryRead(out _));
    }

    [Fact]
    public async Task OwnerBroadcasterEnforcesItsConnectionCapUnderConcurrency()
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var owner = Guid.NewGuid();
        var subscriptions = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() => broadcaster.Subscribe(owner))));

        var accepted = subscriptions.Where(subscription => subscription is not null).ToArray();
        Assert.Equal(UserNotificationBroadcaster.MaxSubscribersPerOwner, accepted.Length);
        Assert.Null(broadcaster.Subscribe(owner));

        accepted[0]!.Dispose();
        using var replacement = broadcaster.Subscribe(owner);
        Assert.NotNull(replacement);
        foreach (var subscription in accepted.Skip(1)) subscription!.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DroppedAttentionInvalidationRefreshesOnNextOrdinaryNotification(bool needsInput)
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var owner = Guid.NewGuid();
        using var subscription = broadcaster.Subscribe(owner)!;
        var notification = new UserNotification(
            1, owner, "turn_complete", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            null, "Conversation", "Agent", DateTime.UtcNow);

        // Repeat after consuming the dirty bit: a drop during a snapshot read
        // must require another refresh, not get cleared by the earlier refresh.
        for (var pass = 0; pass < 2; pass++)
        {
            for (var invalidation = 0; invalidation < 2; invalidation++)
            {
                if (needsInput)
                    broadcaster.Publish(owner, notification with { Kind = "needs_input" });
                else
                    broadcaster.NotifyAttentionChanged(owner);
            }
            for (var index = 0; index < 64; index++)
                broadcaster.Publish(owner, notification);

            Assert.True(subscription.Reader.TryRead(out var item));
            Assert.False(item!.InvalidatesAttention);
            Assert.True(subscription.ShouldRefreshAttention(item));
            while (subscription.Reader.TryRead(out item))
                Assert.False(subscription.ShouldRefreshAttention(item));
        }
    }

    [Fact]
    public void OrdinaryNotificationOverflowDoesNotRequireAttentionQuery()
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var owner = Guid.NewGuid();
        using var subscription = broadcaster.Subscribe(owner)!;
        var notification = new UserNotification(
            1, owner, "turn_complete", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            null, "Conversation", "Agent", DateTime.UtcNow);
        for (var index = 0; index < 128; index++)
            broadcaster.Publish(owner, notification);

        var count = 0;
        while (subscription.Reader.TryRead(out var item))
        {
            Assert.False(subscription.ShouldRefreshAttention(item));
            count++;
        }
        Assert.Equal(64, count);
        Assert.False(subscription.ConsumeDroppedAttention());
    }

    [Fact]
    public void HeartbeatCanRecoverDroppedAttentionAfterQueueIsDrained()
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var owner = Guid.NewGuid();
        using var subscription = broadcaster.Subscribe(owner)!;
        var notification = new UserNotification(
            1, owner, "turn_complete", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            null, "Conversation", "Agent", DateTime.UtcNow);
        broadcaster.NotifyAttentionChanged(owner);
        for (var index = 0; index < 64; index++)
            broadcaster.Publish(owner, notification);
        while (subscription.Reader.TryRead(out _)) { }

        Assert.True(subscription.ConsumeDroppedAttention());
        Assert.False(subscription.ConsumeDroppedAttention());
    }

    // A device confirmation's needs_input expires with its card (at most 15 minutes), so its push lives no longer; an
    // ask_user question's keeps 24 hours. The page event names the card, the push payload does not.
    [Fact]
    public void ADeviceConfirmationsPushLivesNoLongerThanItsCard()
    {
        var question = new UserNotification(1, Guid.NewGuid(), "needs_input", Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(),
            "Conversation", "Agent", DateTime.UtcNow);
        var confirmation = question with { DeviceConfirmationId = Guid.NewGuid() };
        Assert.InRange(UserNotificationWorker.RemainingTimeToLive(question), 86_000, 86_400);
        Assert.InRange(UserNotificationWorker.RemainingTimeToLive(confirmation), 800, DeviceConfirmationService.MaxTimeoutSeconds);
        Assert.Equal(confirmation.DeviceConfirmationId, JsonSerializer.SerializeToElement(confirmation, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetProperty("deviceConfirmationId").GetGuid());
        Assert.DoesNotContain("deviceConfirmation", JsonSerializer.Serialize(confirmation.PushPayload()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ClientNotificationJsonOmitsServerOwnershipAndPushPayloadIsBounded()
    {
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var question = Guid.NewGuid();
        var notification = new UserNotification(
            12, owner, "needs_input_reminder", conversation, agent, run, question,
            new string('x', 200), new string('y', 100), DateTime.UtcNow);

        var clientJson = JsonSerializer.Serialize(notification,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(owner.ToString(), clientJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ownerUserId", clientJson, StringComparison.Ordinal);

        var pushJson = JsonSerializer.Serialize(notification.PushPayload(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(owner.ToString(), pushJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(conversation.ToString(), pushJson, StringComparison.OrdinalIgnoreCase);
        // Identifiers only: the conversation title and agent name never reach the push service.
        // Letters no hexadecimal identifier in the payload can contain.
        Assert.DoesNotContain("xxx", pushJson, StringComparison.Ordinal);
        Assert.DoesNotContain("yyy", pushJson, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(pushJson) < 4_096);
    }

    private static string Key(int bytes) => Convert.ToBase64String(
            Enumerable.Range(0, bytes).Select(value => (byte)value).ToArray())
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (string Public, string Private) P256Keys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(true);
        return (Encode([4, .. parameters.Q.X!, .. parameters.Q.Y!]), Encode(parameters.D!));
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
