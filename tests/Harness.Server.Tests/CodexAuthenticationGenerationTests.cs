using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Fact]
    public async Task AnOldLeaseCannotAuthenticateANewUnauthenticatedProcess()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var started = 0;
        var reads = 0;
        var oldReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            if (Interlocked.Increment(ref started) == 1)
            {
                oldReady.TrySetResult();
                await process.ServerLifetime;
                return;
            }
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            Interlocked.Increment(ref reads);
            await ReplyAsync(process, account, new { account = (object?)null, requiresOpenaiAuth = true });
            await process.ServerLifetime;
        });
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var old = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        await oldReady.Task.WaitAsync(deadline.Token);
        factory.Process!.Kill();
        await using var current = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        Assert.NotSame(old.Connection, current.Connection);

        // Models the real account-read/login completion arriving after replacement.
        old.SetAuthenticationState(true);
        await Assert.ThrowsAsync<CodexAuthenticationRequiredException>(async () =>
        {
            await using var unexpected = await host.AcquireAsync(CodexAppServerLaunchOptions.Default,
                ClientInfo, requireAuthentication: true, cancellationToken: deadline.Token);
        });
        Assert.Equal(1, Volatile.Read(ref reads));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateOldLeaseResultsDoNotChangeCurrentCachedAuthentication(bool oldResult)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var started = 0;
        var reads = 0;
        var oldReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            if (Interlocked.Increment(ref started) == 1)
            {
                oldReady.TrySetResult();
                await process.ServerLifetime;
                return;
            }
            while (true)
            {
                using var account = await process.ReadClientMessageAsync();
                Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
                Interlocked.Increment(ref reads);
                await ReplyAsync(process, account, new
                {
                    account = new { type = "chatgpt", email = "current@example.test", planType = "plus" },
                    requiresOpenaiAuth = true
                });
            }
        });
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var old = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        await oldReady.Task.WaitAsync(deadline.Token);
        factory.Process!.Kill();
        await using var current = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            requireAuthentication: true, cancellationToken: deadline.Token);
        var currentProcess = factory.Process;
        old.SetAuthenticationState(oldResult);
        await old.DisposeAsync();
        await using var sibling = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            requireAuthentication: true, cancellationToken: deadline.Token);
        Assert.Same(current.Connection, sibling.Connection);
        Assert.Same(currentProcess, factory.Process);
        Assert.Equal(1, Volatile.Read(ref reads));
    }

    [Fact]
    public async Task CapturedLogoutFromReplacedProcessCannotCloseTheCurrentProcess()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var factory = InitializedFactory(process => process.ServerLifetime);
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var old = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        var oldHandler = CaptureAuthenticationNotification(old.Connection);
        factory.Process!.Kill();
        await using var current = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        current.SetAuthenticationState(true);
        var process = factory.Process!;
        using var payload = JsonDocument.Parse("{\"authMode\":null}");
        // CodexAppServerConnection snapshots an event's invocation list. Simulate
        // that already captured callback running after unsubscription/replacement.
        oldHandler(new(CodexAppServerProtocol.AccountUpdatedMethod, payload.RootElement));
        await using var sibling = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            requireAuthentication: true, cancellationToken: deadline.Token);
        Assert.Same(current.Connection, sibling.Connection);
        Assert.Same(process, factory.Process);
        Assert.False(process.Disposed);
    }

    [Fact]
    public async Task CurrentLogoutStillRetiresTheCurrentProcessDespiteActiveLeases()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var factory = InitializedFactory(process => process.ServerLifetime);
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var current = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        current.SetAuthenticationState(true);
        var process = factory.Process!;
        var handler = CaptureAuthenticationNotification(current.Connection);
        using var payload = JsonDocument.Parse("{\"authMode\":null}");
        handler(new(CodexAppServerProtocol.AccountUpdatedMethod, payload.RootElement));
        await using var replacement = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        Assert.NotSame(current.Connection, replacement.Connection);
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task LogoutDuringAccountReadCannotBeOverwrittenByItsStaleSuccess()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            readStarted.TrySetResult();
            await returnRead.Task.WaitAsync(deadline.Token);
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "stale@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            await process.ServerLifetime;
        });
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var initial = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        var process = factory.Process!;
        var authentication = host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            requireAuthentication: true, cancellationToken: deadline.Token);
        await readStarted.Task.WaitAsync(deadline.Token);
        using var payload = JsonDocument.Parse("{\"authMode\":null}");
        CaptureAuthenticationNotification(initial.Connection)(new(CodexAppServerProtocol.AccountUpdatedMethod, payload.RootElement));
        // A late login observer is subject to the same revocation fence.
        initial.SetAuthenticationState(true);
        returnRead.TrySetResult();
        await Assert.ThrowsAsync<CodexAuthenticationRequiredException>(async () =>
        {
            await using var unexpected = await authentication;
        });
        await using var replacement = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            cancellationToken: deadline.Token);
        Assert.NotSame(initial.Connection, replacement.Connection);
        Assert.True(process.Disposed);
        replacement.SetAuthenticationState(true);
        await using var authenticatedReplacement = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            requireAuthentication: true, cancellationToken: deadline.Token);
        Assert.Same(replacement.Connection, authenticatedReplacement.Connection);
    }

    private static Action<CodexAppServerNotification> CaptureAuthenticationNotification(CodexAppServerConnection connection) =>
        Assert.IsType<Action<CodexAppServerNotification>>(
            typeof(CodexAppServerConnection).GetField("NotificationReceived", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(connection));
}
