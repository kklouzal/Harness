using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UserNotificationsTests
{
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
            new string('c', 200), new string('a', 100), DateTime.UtcNow);

        var clientJson = JsonSerializer.Serialize(notification,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(owner.ToString(), clientJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ownerUserId", clientJson, StringComparison.Ordinal);

        var pushJson = JsonSerializer.Serialize(notification.PushPayload(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(owner.ToString(), pushJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(conversation.ToString(), pushJson, StringComparison.OrdinalIgnoreCase);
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
