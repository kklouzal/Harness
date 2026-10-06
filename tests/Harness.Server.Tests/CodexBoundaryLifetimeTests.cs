using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Fact]
    public async Task TypedNativeResponseRejectsNumericStringsWithoutCorruptingConnection()
    {
        var factory = InitializedFactory(async process =>
        {
            using var invalid = await process.ReadClientMessageAsync();
            await ReplyAsync(process, invalid, new { value = "123" });
            using var valid = await process.ReadClientMessageAsync();
            await ReplyAsync(process, valid, new { value = 123 });
            await process.ServerLifetime;
        });
        var client = new CodexAppServerClient(factory);
        await using var connection = await client.ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<NumericBoundaryResult>("invalid-number", timeout: TimeSpan.FromSeconds(5)));
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
        Assert.Equal(123, (await connection.RequestAsync<NumericBoundaryResult>(
            "valid-number", timeout: TimeSpan.FromSeconds(5))).Value);
    }

    [Fact]
    public async Task NativePropertyNamesAreCaseSensitiveAndCannotBeOverriddenByCaseVariants()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            var id = request.RootElement.GetProperty("id").GetInt64();
            await process.WriteRawServerLineAsync("{\"id\":" + id + ",\"result\":{\"value\":1,\"Value\":2}}");
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        Assert.Equal(1, (await connection.RequestAsync<NumericBoundaryResult>(
            "case-sensitive", timeout: TimeSpan.FromSeconds(5))).Value);
    }

    [Theory]
    [InlineData("duplicate_id")]
    [InlineData("duplicate_result")]
    [InlineData("duplicate_nested")]
    [InlineData("mixed_response")]
    [InlineData("mixed_request")]
    [InlineData("oversized_method")]
    public async Task AmbiguousNativeRpcFramesFailClosedBeforeCorrelationOrObserverDispatch(string kind)
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            var id = request.RootElement.GetProperty("id").GetInt64();
            var json = kind switch
            {
                "duplicate_id" => "{\"id\":" + id + ",\"id\":" + id + ",\"result\":{}}",
                "duplicate_result" => "{\"id\":" + id + ",\"result\":{},\"result\":{}}",
                "duplicate_nested" => "{\"id\":" + id + ",\"result\":{\"value\":1,\"value\":2}}",
                "mixed_response" => "{\"id\":" + id + ",\"result\":{},\"error\":{\"code\":-32600,\"message\":\"private remote diagnostic\"}}",
                "mixed_request" => "{\"method\":\"invalid/request\",\"params\":{},\"result\":{}}",
                _ => "{\"method\":\"" + new string('x', CodexAppServerClient.MaxErrorLength + 1) + "\",\"params\":{}}"
            };
            await process.WriteRawServerLineAsync(json);
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        var notifications = 0;
        connection.NotificationReceived += _ => notifications++;
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => connection.RequestAsync<JsonElement>(
            "invalid-rpc", timeout: TimeSpan.FromSeconds(5)));
        Assert.Equal(0, notifications);
        Assert.DoesNotContain("private remote diagnostic", failure.Message, StringComparison.Ordinal);
        // Correlated failure is published before the owner finishes cancelling
        // callbacks/killing the process. Join its coalesced cleanup before
        // asserting physical fake-process lifecycle state; never race that signal.
        await connection.DisposeAsync();
        Assert.True(factory.Process!.KillCalled);
    }

    [Fact]
    public async Task ConnectionCancellationCallbacksCanAcquireStateGateAndKeepProcessAlive()
    {
        var factory = InitializedFactory(process => process.ServerLifetime);
        var client = new CodexAppServerClient(factory);
        var connection = await client.ConnectAsync(CodexAppServerLaunchOptions.Default, ClientInfo);
        var signal = PrivateField<OwnedCancellationSignal>(connection, "_lifetime");
        var gate = PrivateField<object>(connection, "_stateLock");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = signal.Token.Register(() =>
        {
            Task.Run(() => { lock (gate) entered.TrySetResult(); }).GetAwaiter().GetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test callback was not released.");
            Assert.False(factory.Process!.Disposed);
        });
        Task? disposal = null;
        try
        {
            disposal = connection.DisposeAsync().AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(factory.Process!.Disposed);
            Assert.Same(disposal, connection.DisposeAsync().AsTask());
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            release.Set();
            await (disposal ?? connection.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task ConnectionCancellationCallbackFailureStillCleansUpAndSurfacesFailure()
    {
        var factory = InitializedFactory(process => process.ServerLifetime);
        var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        var signal = PrivateField<OwnedCancellationSignal>(connection, "_lifetime");
        using var registration = signal.Token.Register(() => throw new InvalidOperationException("owned callback failed"));
        var failure = await Assert.ThrowsAsync<AggregateException>(() => connection.DisposeAsync().AsTask());
        Assert.Contains(failure.InnerExceptions, exception => exception.Message == "owned callback failed");
        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task HostCancellationCallbacksCanAcquireDisposalGate()
    {
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(
            InitializedFactory(process => process.ServerLifetime)));
        var signal = PrivateField<OwnedCancellationSignal>(host, "_lifetime");
        var gate = PrivateField<object>(host, "_disposeGate");
        using var registration = signal.Token.Register(() =>
            Task.Run(() => { lock (gate) { } }).GetAwaiter().GetResult());
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task HostCoalescesCurrentGenerationRevocationAndJoinsItDuringAuthenticationCancellation()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            readStarted.TrySetResult();
            await process.ServerLifetime;
        });
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var initial = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo);
        var authentication = host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            requireAuthentication: true);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var handler = CaptureAuthenticationNotification(initial.Connection);
        using var payload = JsonDocument.Parse("{\"authMode\":null}");
        for (var index = 0; index < 32; index++)
            handler(new(CodexAppServerProtocol.AccountUpdatedMethod, payload.RootElement));
        // The account/read holds the connection semaphore, so retirement is
        // definitely pending. Repeated notifications for its identity coalesce.
        var revocations = SnapshotRevocations(host);
        _ = Assert.Single(revocations); // Owned by the snapshot and joined below.
        Assert.False(revocations[0].IsCompleted);
        var lifetime = PrivateField<OwnedCancellationSignal>(host, "_lifetime");
        var disposeGate = PrivateField<object>(host, "_disposeGate");
        using var registration = lifetime.Token.Register(() =>
            Task.Run(() => { lock (disposeGate) { } }).GetAwaiter().GetResult());
        var disposal = host.DisposeAsync().AsTask();
        Assert.Same(disposal, host.DisposeAsync().AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await authentication);
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(revocations[0].IsCompletedSuccessfully);
        Assert.Empty(SnapshotRevocations(host));
        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task RevocationCleanupFailureIsObservedAndRetiredRatherThanDetachedOrReplayed()
    {
        var inner = InitializedFactory(process => process.ServerLifetime);
        var failing = new DisposalFailureFactory(inner);
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(failing));
        await using var lease = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo);
        using var payload = JsonDocument.Parse("{\"authMode\":null}");
        var handler = CaptureAuthenticationNotification(lease.Connection);
        handler(new(CodexAppServerProtocol.AccountUpdatedMethod, payload.RootElement));
        await failing.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var revocation = Assert.Single(SnapshotRevocations(host));
        handler(new(CodexAppServerProtocol.AccountUpdatedMethod, payload.RootElement));
        Assert.Same(revocation, Assert.Single(SnapshotRevocations(host)));
        // This acquisition links while cleanup is still pending, before the
        // host has a failure to reject at initial admission.
        var waitingAcquisition = host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo);
        Assert.False(waitingAcquisition.IsCompleted);
        failing.ReleaseDisposal.TrySetResult();
        await revocation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(SnapshotRevocations(host));
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => waitingAcquisition);
        Assert.Same(failure, await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo)));
        Assert.DoesNotContain("private fixture cleanup detail", failure.Message, StringComparison.Ordinal);
        Assert.Same(failure, await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            host.DisposeAsync().AsTask()));
        Assert.Equal(1, failing.DisposeCalls);
        Assert.Equal(1, failing.StartCalls);
        Assert.True(inner.Process!.Disposed);
    }

    private static Task[] SnapshotRevocations(CodexAppServerConnectionHost host)
    {
        lock (PrivateField<object>(host, "_disposeGate"))
            return PrivateField<HashSet<Task>>(host, "_pendingRevocations").ToArray();
    }

    private sealed class DisposalFailureFactory(ICodexAppServerProcessFactory inner) : ICodexAppServerProcessFactory
    {
        internal TaskCompletionSource DisposalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls;
        internal int StartCalls;
        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
        {
            Interlocked.Increment(ref StartCalls);
            return new DisposalFailureProcess(inner.Start(options), this);
        }

        private sealed class DisposalFailureProcess(ICodexAppServerProcess process, DisposalFailureFactory owner) : ICodexAppServerProcess
        {
            public Stream StandardInput => process.StandardInput;
            public Stream StandardOutput => process.StandardOutput;
            public Stream StandardError => process.StandardError;
            public bool HasExited => process.HasExited;
            public int? ExitCode => process.ExitCode;
            public void Kill() => process.Kill();
            public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);
            public async ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner.DisposeCalls);
                owner.DisposalStarted.TrySetResult();
                await owner.ReleaseDisposal.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await process.DisposeAsync();
                throw new IOException("private fixture cleanup detail");
            }
        }
    }

    [Fact]
    public async Task LoginExpiresAutomaticallyWithoutPollingOrNotifications()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "automatic-expiry",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.ServerLifetime;
        });
        var clock = new ManualLoginClock();
        await using var service = CreateAccountService(factory, clock);
        var login = await service.StartDeviceCodeLoginAsync();
        await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(clock.DueTime, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        var sessions = PrivateField<object>(service, "_loginSessions");
        var session = sessions.GetType().GetProperty("Item")!.GetValue(sessions, [login.LoginId])!;
        var observer = (Task)session.GetType().GetProperty("ObserverTask",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var signal = (OwnedCancellationSignal)session.GetType().GetProperty("Lifetime",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var gate = PrivateField<object>(service, "_loginAdmissionGate");
        using var registration = signal.Token.Register(() =>
            Task.Run(() => { lock (gate) { } }).GetAwaiter().GetResult());
        clock.AdvanceToExpiry();
        await observer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(factory.Process!.Disposed);
        Assert.Equal(1, PrivateField<SemaphoreSlim>(service, "_activeLoginSlots").CurrentCount);
        Assert.Equal(32, PrivateField<SemaphoreSlim>(service, "_retainedLoginSlots").CurrentCount);
        Assert.Equal(CodexLoginCompletionState.Expired,
            (await service.PollLoginCompletionAsync(login.LoginId, TimeSpan.Zero)).State);
    }

    private sealed record NumericBoundaryResult(long Value);

    [Fact]
    public async Task RuntimeCancellationCallbackFailureJoinsSteeringAndPreservesCollectionFailure()
    {
        var steering = new ThrowingCancellationSteering();
        var interrupts = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "joined-thread" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "joined-turn", status = "inProgress", items = Array.Empty<object>() }
            });
            await steering.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new { threadId = "joined-thread", turnId = "joined-turn", item = new { id = "invalid", type = 123 } }
            });
            // Failed cleanup does not abandon the own-turn interrupt boundary.
            while (true)
            {
                using var interrupt = await process.ReadClientMessageAsync();
                Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
                Assert.Equal("joined-thread", interrupt.RootElement.GetProperty("params").GetProperty("threadId").GetString());
                Assert.Equal("joined-turn", interrupt.RootElement.GetProperty("params").GetProperty("turnId").GetString());
                Interlocked.Increment(ref interrupts);
                await ReplyAsync(process, interrupt, new { });
            }
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var execution = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new("hello", Steering: steering), timeout: TimeSpan.FromSeconds(5));
        try
        {
            await steering.CancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(execution.IsCompleted);
            Assert.False(steering.Joined.Task.IsCompleted);
            Assert.False(factory.Process!.Disposed);
        }
        finally { steering.Release.TrySetResult(); }
        var failure = await Assert.ThrowsAsync<AggregateException>(() => execution.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsAssignableFrom<CodexAppServerProtocolException>(failure.InnerExceptions[0]);
        Assert.Contains(steering.Failure, failure.Flatten().InnerExceptions);
        Assert.True(steering.Joined.Task.IsCompletedSuccessfully);
        Assert.True(Volatile.Read(ref interrupts) > 0);
        Assert.False(factory.Process.KillCalled);
    }

    private sealed class ThrowingCancellationSteering : IRunSteeringSource
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Joined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IOException Failure { get; } = new("owned steering cancellation failed");

        public async IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() =>
            {
                CancellationEntered.TrySetResult();
                throw Failure;
            });
            Started.TrySetResult();
            try { await Release.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { Joined.TrySetResult(); }
            yield break;
        }
    }

    [Theory]
    [InlineData("item/agentMessage/delta", "{}")]
    [InlineData("item/reasoning/textDelta", "{\"threadId\":null}")]
    [InlineData("item/reasoning/summaryTextDelta", "{\"threadId\":123}")]
    [InlineData("item/started", "{\"threadId\":\"\"}")]
    [InlineData("item/completed", "{\"threadId\":\" \"}")]
    [InlineData("thread/tokenUsage/updated", "{\"threadId\":\"\\u0000\"}")]
    [InlineData("turn/completed", "null")]
    public async Task RequiredTurnNotificationIdentityCannotBeSilentlyDroppedBeforeALaterValidResponse(
        string method, string parameters)
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await process.WriteRawServerLineAsync("{\"method\":\"" + method + "\",\"params\":" + parameters + "}");
            await ReplyAsync(process, request, new { value = 1 });
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        using var scoped = connection.CollectProtocolNotifications("actual-thread");
        var notifications = 0;
        connection.NotificationReceived += _ => notifications++;
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => connection.RequestAsync<NumericBoundaryResult>(
            "notification-scope", timeout: TimeSpan.FromSeconds(5)));
        Assert.Equal(0, notifications);
        await connection.DisposeAsync();
        Assert.True(factory.Process!.KillCalled);
    }

    [Fact]
    public async Task MissingRequiredAuthenticationFlagNeverBecomesAnAuthenticatedAccount()
    {
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new { account = (object?)null });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.ReadAccountAsync());
        Assert.True(factory.Process!.Disposed);
    }

    [Theory]
    [InlineData("chatgptAuthTokens")]
    [InlineData("agentIdentity")]
    [InlineData("personalAccessToken")]
    public async Task PinnedAccountSchemaRejectsUnsupportedHistoricalVariants(string accountType)
    {
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            await ReplyAsync(process, account, new
            {
                account = new { type = accountType, email = "test@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.ReadAccountAsync());
        Assert.True(factory.Process!.Disposed);
    }

    [Theory]
    [InlineData("thread/tokenUsage/updated", "{\"tokenUsage\":null}")]
    [InlineData("thread/tokenUsage/updated", "{\"tokenUsage\":{\"total\":{},\"last\":{}}}")]
    [InlineData("turn/completed", "{\"turn\":null}")]
    [InlineData("item/started", "{\"item\":null}")]
    [InlineData("item/started", "{\"item\":[]}")]
    [InlineData("item/completed", "{\"item\":null}")]
    [InlineData("item/completed", "{\"item\":{\"id\":\"item\",\"type\":123}}")]
    [InlineData("item/completed", "{\"item\":{\"id\":\"item\",\"type\":\"\\uD800\"}}")]
    public async Task MalformedNativeTurnMetadataIsContainedAndInterruptsOnlyItsOwnTurn(string method, string fields)
    {
        var interruptions = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "malformed-thread" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "malformed-turn", status = "inProgress", items = Array.Empty<object>() }
            });
            var parameters = "{\"threadId\":\"malformed-thread\",\"turnId\":\"malformed-turn\"," + fields[1..];
            await process.WriteRawServerLineAsync("{\"method\":\"" + method + "\",\"params\":" + parameters + "}");
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            Assert.Equal("malformed-thread", interrupt.RootElement.GetProperty("params").GetProperty("threadId").GetString());
            Assert.Equal("malformed-turn", interrupt.RootElement.GetProperty("params").GetProperty("turnId").GetString());
            interruptions++;
            await ReplyAsync(process, interrupt, new { });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await Assert.ThrowsAnyAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new("hello"), timeout: TimeSpan.FromSeconds(5)));
        Assert.Equal(1, interruptions);
        Assert.False(factory.Process!.KillCalled);
    }

    [Theory]
    [InlineData("inputTokens")]
    [InlineData("cachedInputTokens")]
    [InlineData("outputTokens")]
    [InlineData("reasoningOutputTokens")]
    [InlineData("totalTokens")]
    public void MissingPinnedUsageCounterIsUnknownInvalidRatherThanInventedZero(string missing)
    {
        var usage = new Dictionary<string, int>
        {
            ["inputTokens"] = 0,
            ["cachedInputTokens"] = 0,
            ["outputTokens"] = 0,
            ["reasoningOutputTokens"] = 0,
            ["totalTokens"] = 0
        };
        usage.Remove(missing);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CodexAppServerProtocol.TokenUsageBreakdown>(
            JsonSerializer.Serialize(usage)));
        usage[missing] = 0;
        // The pinned cache-write field deliberately has a zero default.
        Assert.Equal(0, JsonSerializer.Deserialize<CodexAppServerProtocol.TokenUsageBreakdown>(
            JsonSerializer.Serialize(usage))!.CacheWriteInputTokens);
    }

    [Theory]
    [InlineData("inputTokens")]
    [InlineData("cachedInputTokens")]
    [InlineData("outputTokens")]
    [InlineData("reasoningOutputTokens")]
    [InlineData("totalTokens")]
    [InlineData("modelContextWindow")]
    public async Task RuntimeUsageRejectsNumericStringsAtTheNativeBoundary(string field)
    {
        var observed = new List<HarnessTurnUsage>();
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "strict-usage" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "strict-turn", status = "inProgress", items = Array.Empty<object>() }
            });
            var usage = new Dictionary<string, object>
            {
                ["inputTokens"] = 100,
                ["cachedInputTokens"] = 20,
                ["outputTokens"] = 5,
                ["reasoningOutputTokens"] = 0,
                ["totalTokens"] = 105
            };
            if (field != "modelContextWindow") usage[field] = "100";
            await process.WriteServerMessageAsync(new
            {
                method = "thread/tokenUsage/updated",
                @params = new
                {
                    threadId = "strict-usage",
                    turnId = "strict-turn",
                    tokenUsage = new
                    {
                        total = usage,
                        last = usage,
                        modelContextWindow = field == "modelContextWindow" ? (object)"258400" : 258400
                    }
                }
            });
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, interrupt, new { });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await Assert.ThrowsAnyAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", UsageUpdatedCallback: observed.Add),
            timeout: TimeSpan.FromSeconds(5)));
        Assert.Empty(observed);
    }

    private static T PrivateField<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private sealed class ManualLoginClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private TimerCallback? _callback;
        private object? _state;
        internal TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan DueTime { get; private set; }
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            DueTime = dueTime;
            Created.TrySetResult();
            return new Timer();
        }
        internal void AdvanceToExpiry()
        {
            _now += TimeSpan.FromMinutes(15);
            _callback!(_state);
        }
        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
