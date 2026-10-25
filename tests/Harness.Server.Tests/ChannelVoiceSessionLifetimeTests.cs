using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceSessionLifetimeTests
{
    private static readonly DateTime Now = new(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
    private static ChannelAccountContext Account() => new(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
    private static ChannelVoiceContextStore Store() => new(new ConfigurationBuilder().Build());
    private static ChannelVoiceSession Session() => new("connected", "scope", "room", Now,
        [new("speaker", false, false, false, false, false)], true, "duplexReady", true, true);
    private static ChannelVoiceContextToken Capture(ChannelVoiceContextStore store, ChannelAccountContext account, Guid session)
    {
        var utterance = new CloakVoiceUtterance("event", "event", "scope", "room", "speaker", null,
            "/unused.wav", "audio/wav", Now, session, Now.AddSeconds(-1), Now);
        Assert.True(store.TryCapture(account, utterance, out var token));
        return token!;
    }

    [Fact]
    public async Task RetirementDoesNotRunProviderCallbacksInsideControlOperationAndCleanupJoinsThem()
    {
        using var store = Store();
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session());
        var token = Capture(store, account, session);
        using var request = new CancellationTokenSource();
        var registration = Assert.IsType<ChannelVoiceSessionRegistration>(store.RegisterSessionCancellation(account, token, request));
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = request.Token.Register(() =>
        {
            callbackStarted.TrySetResult();
            releaseCallback.Task.GetAwaiter().GetResult();
        });
        Task? retirement = null;
        Task? disposal = null;
        try
        {
            retirement = Task.Run(() => store.RemoveAccount(account.Id));
            await retirement.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(request.IsCancellationRequested);
            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            disposal = registration.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            // The private context source remains alive through its active
            // request registration, even though its context is unindexed.
            Assert.True(PrivateSource(token).IsCancellationRequested);
            _ = PrivateSource(token).Token;
            releaseCallback.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Throws<ObjectDisposedException>(() => PrivateSource(token).Token);
        }
        finally
        {
            releaseCallback.TrySetResult();
            if (retirement is not null) await retirement.WaitAsync(TimeSpan.FromSeconds(5));
            if (disposal is not null) await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            await registration.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptedOriginalInputDetachesOnlyRoomRetirementCancellation()
    {
        using var store = Store();
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session());
        var token = Capture(store, account, session);
        using var shutdown = new CancellationTokenSource();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        await using var registration = Assert.IsType<ChannelVoiceSessionRegistration>(
            store.RegisterSessionCancellation(account, token, request));
        Assert.True(store.TryAcceptSession(account, token, registration));
        Assert.False(store.TryAcceptSession(account, token, registration));
        store.RemoveAccount(account.Id);
        Assert.False(request.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => PrivateSource(token).Token);
        shutdown.Cancel();
        Assert.True(request.IsCancellationRequested);
    }

    [Fact]
    public async Task ReobservedNativeSessionCannotAcceptAnOldServerLifetime()
    {
        using var store = Store();
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session());
        var old = Capture(store, account, session);
        using var oldRequest = new CancellationTokenSource();
        await using var oldRegistration = Assert.IsType<ChannelVoiceSessionRegistration>(
            store.RegisterSessionCancellation(account, old, oldRequest));
        store.RemoveScope(account.Id, "scope", 1);
        store.Observe(account, 1, session, Session());
        var current = Capture(store, account, session);
        Assert.True(oldRequest.IsCancellationRequested);
        Assert.False(store.IsSessionCurrent(account, old));
        Assert.True(store.IsSessionCurrent(account, current));
        Assert.False(store.TryAcceptSession(account, old, oldRegistration));
        Assert.False(store.TryAcceptSession(account, current, oldRegistration));
        using var staleRequest = new CancellationTokenSource();
        Assert.Null(store.RegisterSessionCancellation(account, old, staleRequest));
        Assert.True(staleRequest.IsCancellationRequested);
        using var currentRequest = new CancellationTokenSource();
        await using var currentRegistration = Assert.IsType<ChannelVoiceSessionRegistration>(
            store.RegisterSessionCancellation(account, current, currentRequest));
        Assert.True(store.TryAcceptSession(account, current, currentRegistration));
    }

    [Fact]
    public async Task CallbackFailuresAreObservedAndDoNotPreventOtherSessionRetirement()
    {
        using var store = Store();
        var first = Account();
        var second = Account();
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        store.Observe(first, 1, firstSession, Session());
        store.Observe(second, 1, secondSession, Session());
        var firstToken = Capture(store, first, firstSession);
        var secondToken = Capture(store, second, secondSession);
        using var firstRequest = new CancellationTokenSource();
        using var secondRequest = new CancellationTokenSource();
        var firstRegistration = Assert.IsType<ChannelVoiceSessionRegistration>(
            store.RegisterSessionCancellation(first, firstToken, firstRequest));
        var secondRegistration = Assert.IsType<ChannelVoiceSessionRegistration>(
            store.RegisterSessionCancellation(second, secondToken, secondRequest));
        using var failedCallback = firstRequest.Token.Register(() => throw new InvalidOperationException("Owned callback failed."));
        try
        {
            store.Dispose();
            Assert.True(firstRequest.IsCancellationRequested);
            Assert.True(secondRequest.IsCancellationRequested);
            var failure = await Assert.ThrowsAsync<AggregateException>(() => firstRegistration.DisposeAsync().AsTask());
            Assert.Contains(failure.InnerExceptions, exception => exception is InvalidOperationException);
            await secondRegistration.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => PrivateSource(firstToken).Token);
            Assert.Throws<ObjectDisposedException>(() => PrivateSource(secondToken).Token);
        }
        finally
        {
            await firstRegistration.DisposeAsync();
            await secondRegistration.DisposeAsync();
        }
    }

    private static CancellationTokenSource PrivateSource(ChannelVoiceContextToken token) =>
        Assert.IsType<CancellationTokenSource>(typeof(ChannelVoiceSessionLifetime)
            .GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(token.Lifetime));
}
