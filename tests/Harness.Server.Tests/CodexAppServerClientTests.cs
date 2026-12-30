using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    private static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "test", "Harness tests");

    [Fact]
    public async Task ConnectPerformsProtocolCompatibleInitializeHandshake()
    {
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeProcessFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            Assert.Equal(1, request.RootElement.GetProperty("id").GetInt64());
            Assert.Equal("initialize", request.RootElement.GetProperty("method").GetString());
            var parameters = request.RootElement.GetProperty("params");
            Assert.Equal("harness", parameters.GetProperty("clientInfo").GetProperty("name").GetString());
            Assert.Equal("test", parameters.GetProperty("clientInfo").GetProperty("version").GetString());
            Assert.False(parameters.TryGetProperty("capabilities", out _));

            await process.WriteServerMessageAsync(new
            {
                id = 1,
                result = new
                {
                    userAgent = "codex-cli/0.180.0",
                    platformFamily = "unix",
                    platformOs = "linux",
                    codexHome = "/tmp/codex-home"
                }
            });
            using var notification = await process.ReadClientMessageAsync();
            Assert.Equal("initialized", notification.RootElement.GetProperty("method").GetString());
            Assert.Equal(JsonValueKind.Null, notification.RootElement.GetProperty("params").ValueKind);
            initialized.SetResult();
        });

        var client = new CodexAppServerClient(factory);
        await using var connection = await client.ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        await initialized.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("codex-cli/0.180.0", connection.InitializeResponse!.UserAgent);
        Assert.Equal("/tmp/codex-home", connection.InitializeResponse.CodexHome);
        Assert.Equal("codex", factory.Options!.FileName);
        Assert.Equal(["app-server", "--stdio"], factory.Options.Arguments);
    }

    [Fact]
    public async Task CorrelatesConcurrentResponsesSurfacesNotificationsAndRefusesUnownedServerRequests()
    {
        var allowResponses = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = new TaskCompletionSource<(string Id, long Code)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var first = await process.ReadClientMessageAsync();
            using var second = await process.ReadClientMessageAsync();
            await allowResponses.Task;
            await process.WriteServerMessageAsync(new { method = "thread/started", @params = new { threadId = "t1" } });
            await process.WriteServerMessageAsync(new { id = "server-1", method = "item/tool/call", @params = new { name = "read" } });
            await process.WriteServerMessageAsync(new { id = second.RootElement.GetProperty("id").GetInt64(), result = new { value = "second" } });
            await process.WriteServerMessageAsync(new { id = first.RootElement.GetProperty("id").GetInt64(), result = new { value = "first" } });
            using var refusal = await process.ReadClientMessageAsync();
            refused.SetResult((refusal.RootElement.GetProperty("id").GetString()!,
                refusal.RootElement.GetProperty("error").GetProperty("code").GetInt64()));
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        var notification = new TaskCompletionSource<CodexAppServerNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.NotificationReceived += value => notification.TrySetResult(value);

        var firstTask = connection.RequestAsync<ValueResult>("first", timeout: TimeSpan.FromSeconds(5));
        var secondTask = connection.RequestAsync<ValueResult>("second", timeout: TimeSpan.FromSeconds(5));
        allowResponses.SetResult();

        Assert.Equal("first", (await firstTask).Value);
        Assert.Equal("second", (await secondTask).Value);
        Assert.Equal("thread/started", (await notification.Task.WaitAsync(TimeSpan.FromSeconds(5))).Method);
        // No turn owns the request: it is answered, never left for native to wait on.
        Assert.Equal(("server-1", CodexAppServerConnection.UncollectedRequestErrorCode),
            await refused.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task EarlyUnownedServerRequestIsRefusedWithItsExactId()
    {
        var responseReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeProcessFactory(async process =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = initialize.RootElement.GetProperty("id").GetInt64(),
                result = new
                {
                    userAgent = "codex-test",
                    platformFamily = "unix",
                    platformOs = "linux",
                    codexHome = "/tmp/codex-home"
                }
            });
            await process.WriteServerMessageAsync(new
            {
                id = "tool-early",
                method = "item/tool/call",
                @params = new { threadId = "nobody", name = "read" }
            });
            var seen = new List<string>();
            while (seen.Count < 2)
            {
                using var message = await process.ReadClientMessageAsync();
                if (message.RootElement.TryGetProperty("method", out var method)) { seen.Add(method.GetString()!); continue; }
                Assert.Equal("tool-early", message.RootElement.GetProperty("id").GetString());
                var error = message.RootElement.GetProperty("error");
                Assert.Equal(CodexAppServerConnection.UncollectedRequestErrorCode, error.GetProperty("code").GetInt64());
                Assert.Equal(CodexAppServerConnection.UncollectedRequestError, error.GetProperty("message").GetString());
                seen.Add("refusal");
            }
            Assert.Contains("refusal", seen);
            responseReceived.SetResult();
            await process.ServerLifetime;
        });

        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        await responseReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CollectedServerRequestCanReceiveCorrelatedResultAndError()
    {
        var factory = InitializedFactory(async process =>
        {
            using var ready = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new { id = 41, method = "item/tool/call", @params = new { threadId = "t1", name = "write" } });
            await process.WriteServerMessageAsync(new { id = "42", method = "item/tool/call", @params = new { threadId = "t1", name = "read" } });
            using var error = await process.ReadClientMessageAsync();
            Assert.Equal(41, error.RootElement.GetProperty("id").GetInt64());
            Assert.Equal(-32001, error.RootElement.GetProperty("error").GetProperty("code").GetInt64());
            Assert.Equal("denied", error.RootElement.GetProperty("error").GetProperty("message").GetString());
            using var result = await process.ReadClientMessageAsync();
            Assert.Equal("42", result.RootElement.GetProperty("id").GetString());
            Assert.True(result.RootElement.GetProperty("result").GetProperty("approved").GetBoolean());
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        using var collector = connection.CollectProtocolNotifications("t1");
        await connection.NotifyAsync("ready", parameters: null, TimeSpan.FromSeconds(5), CancellationToken.None);

        var first = await collector.ReadServerRequestAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        collector.AcknowledgeRequest(first.Sequence);
        await connection.RespondErrorAsync(first.Value, -32001, "denied");
        var second = await collector.ReadServerRequestAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        collector.AcknowledgeRequest(second.Sequence);
        await connection.RespondAsync(second.Value, new { approved = true });
    }

    [Fact]
    public async Task RequestsStillQueuedWhenATurnStopsCollectingAreRefused()
    {
        var refusals = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var ready = await process.ReadClientMessageAsync();
            for (var index = 0; index < 3; index++)
                await process.WriteServerMessageAsync(new { id = $"queued-{index}", method = "item/tool/call", @params = new { threadId = "t1" } });
            await process.WriteServerMessageAsync(new { method = "marker", @params = new { threadId = "t1" } });
            await queued.Task;
            var ids = new List<string>();
            for (var index = 0; index < 3; index++)
            {
                using var refusal = await process.ReadClientMessageAsync();
                Assert.Equal(CodexAppServerConnection.UncollectedRequestErrorCode,
                    refusal.RootElement.GetProperty("error").GetProperty("code").GetInt64());
                ids.Add(refusal.RootElement.GetProperty("id").GetString()!);
            }
            refusals.SetResult(ids);
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        var collector = connection.CollectProtocolNotifications("t1");
        await connection.NotifyAsync("ready", parameters: null, TimeSpan.FromSeconds(5), CancellationToken.None);
        // The marker notification follows the three requests on the same ordered stream.
        await collector.ReadAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        collector.Dispose();
        queued.SetResult();
        Assert.Equal(["queued-0", "queued-1", "queued-2"],
            (await refusals.Task.WaitAsync(TimeSpan.FromSeconds(5))).Order());
    }

    [Fact]
    public async Task BlockingObserverDoesNotBlockResponseCorrelationAndQueueIsBounded()
    {
        var observerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObserver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            for (var index = 0; index < 100; index++)
                await process.WriteServerMessageAsync(new { method = "progress", @params = new { index } });
            await process.WriteServerMessageAsync(new
            {
                id = request.RootElement.GetProperty("id").GetInt64(),
                result = new { value = "correlated" }
            });
            await releaseObserver.Task;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        connection.NotificationReceived += _ =>
        {
            observerEntered.TrySetResult();
            releaseObserver.Task.GetAwaiter().GetResult();
        };

        var response = await connection.RequestAsync<ValueResult>("work", timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("correlated", response.Value);
        await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(connection.DroppedObserverMessageCount > 0);
        releaseObserver.SetResult();
    }

    [Fact]
    public async Task UnownedRequestsBeyondTheRefusalBacklogTerminateTheConnection()
    {
        // A native that never reads stdin cannot receive refusals; flooding requests
        // past the bounded backlog fails the connection rather than queueing without end.
        var factory = InitializedFactory(async process =>
        {
            for (var index = 0; index <= CodexAppServerConnection.MaxPendingRefusals * 64; index++)
                await process.WriteServerMessageAsync(new
                {
                    id = $"tool-{index}",
                    method = "item/tool/call",
                    @params = new { index, padding = new string('x', 4096) }
                });
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        await factory.Process!.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(factory.Process.KillCalled);
        Assert.True(connection.IsTerminal);
        Assert.Equal(0, connection.DroppedObserverMessageCount);
        // The connection's failure names the cause, as the former queue-overflow failure did.
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<JsonElement>("after-overflow", timeout: TimeSpan.FromSeconds(5)));
        Assert.Contains("unowned requests faster than they could be refused", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedJsonFailsPendingRequestWithoutSurfacingArbitraryPayload()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await process.WriteRawServerLineAsync("{not-json secret-payload");
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        var exception = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<JsonElement>("broken", timeout: TimeSpan.FromSeconds(5)));

        Assert.Equal("Codex app-server returned malformed JSON.", exception.Message);
        Assert.DoesNotContain("secret-payload", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdoutEofFailsPendingRequest()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await process.CloseStdoutAsync();
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        var exception = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<JsonElement>("eof", timeout: TimeSpan.FromSeconds(5)));
        Assert.Contains("stdout closed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChildExitFailsPendingRequestAndBoundsStderr()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await process.WriteStderrAsync(new string('x', CodexAppServerClient.MaxStderrBytes + 500));
            await process.ExitAsync(17);
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        var exception = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<JsonElement>("exit", timeout: TimeSpan.FromSeconds(5)));
        Assert.True(
            exception.Message.Contains("exited with code 17", StringComparison.Ordinal)
            || exception.Message.Contains("stdout closed", StringComparison.Ordinal));
        Assert.True(exception.Message.Length <= CodexAppServerClient.MaxErrorLength);
        if (exception.Message.Contains("Stderr:", StringComparison.Ordinal))
            Assert.EndsWith("[truncated]", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationRemovesOnlyItsPendingRequest()
    {
        var requestReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            requestReceived.SetResult();
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var pending = connection.RequestAsync<JsonElement>(
            "cancel", timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellation.Token);
        await requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(connection.HasExited);
    }

    [Fact]
    public async Task LateResponseAfterCancellationIsIgnoredAndConnectionRemainsUsable()
    {
        var firstRequestReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLateResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var first = await process.ReadClientMessageAsync();
            firstRequestReceived.SetResult();
            await releaseLateResponse.Task;
            await process.WriteServerMessageAsync(new
            {
                id = first.RootElement.GetProperty("id").GetInt64(),
                result = new { value = "late" }
            });
            using var second = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = second.RootElement.GetProperty("id").GetInt64(),
                result = new { value = "usable" }
            });
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var canceled = connection.RequestAsync<ValueResult>(
            "cancel", timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellation.Token);
        await firstRequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        releaseLateResponse.SetResult();

        var usable = await connection.RequestAsync<ValueResult>("after-cancel", timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("usable", usable.Value);
        Assert.False(connection.HasExited);
    }

    [Fact]
    public async Task TimeoutBoundsBlockingWriteAndTerminatesPotentiallyCorruptedConnection()
    {
        // The timeout covers the whole request, so under load it can expire before the frame's write begins (the
        // 512 kB serialization and a GC pause come first). Nothing is on the wire then and the connection stays.
        // That case is asserted too, and the timeout doubles until the write begins and blocks, which must
        // terminate the connection before the timeout reaches the caller.
        for (var timeout = TimeSpan.FromMilliseconds(50); ; timeout *= 2)
        {
            var factory = InitializedFactory(process => process.ServerLifetime);
            await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
                CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
            var process = factory.Process!;
            var writesBefore = process.InputWrites;

            var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
                connection.RequestAsync<JsonElement>(
                    "blocked-write",
                    new { payload = new string('x', 512_000) },
                    timeout));

            Assert.Contains("blocked-write", exception.Message, StringComparison.Ordinal);
            if (process.InputWrites > writesBefore)
            {
                Assert.True(process.KillCalled);
                Assert.True(connection.HasExited);
                return;
            }
            Assert.False(process.KillCalled);
            Assert.False(connection.HasExited);
            Assert.True(timeout < TimeSpan.FromSeconds(10), "the request's write never began");
        }
    }

    [Fact]
    public async Task CancellationIgnoringWriteTimesOutTerminallyAndCleansUpOnlyAfterLateCompletion()
    {
        // As in TimeoutBoundsBlockingWriteAndTerminatesPotentiallyCorruptedConnection: the timeout can expire before
        // the write begins. That case is benign (no byte written, the process is not stopped); the timeout then
        // doubles until the write begins, so the terminal contract below is asserted in every run.
        CancellationIgnoringWriteProcess process;
        CodexAppServerConnection connection;
        for (var timeout = TimeSpan.FromMilliseconds(50); ; timeout *= 2)
        {
            process = new CancellationIgnoringWriteProcess();
            connection = new CodexAppServerConnection(process);
            var timedOut = await Assert.ThrowsAsync<TimeoutException>(() =>
                connection.RequestAsync<JsonElement>("blocked-write", timeout: timeout));
            Assert.Contains("blocked-write", timedOut.Message, StringComparison.Ordinal);
            if (process.WriteStarted.Task.IsCompleted) break;
            Assert.False(process.HasExited);
            await connection.DisposeAsync();
            Assert.True(timeout < TimeSpan.FromSeconds(10), "the request's write never began");
        }

        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<JsonElement>("after-terminal", timeout: TimeSpan.FromSeconds(5)));

        var stopwatch = Stopwatch.StartNew();
        await connection.DisposeAsync();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(process.Disposed);

        process.ReleaseWrite();
        await process.DisposedTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(process.FlushCompleted);
        Assert.Null(process.LifecycleFailure);
    }

    [Fact]
    public async Task VeryLateResponseBeyondFormerTombstoneLimitDoesNotPoisonConnection()
    {
        const int canceledRequestCount = 1_030;
        var received = Channel.CreateUnbounded<long>();
        var releaseLateResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            long firstId = 0;
            for (var index = 0; index < canceledRequestCount; index++)
            {
                using var request = await process.ReadClientMessageAsync();
                var id = request.RootElement.GetProperty("id").GetInt64();
                if (index == 0) firstId = id;
                received.Writer.TryWrite(id);
            }
            await releaseLateResponse.Task;
            await process.WriteServerMessageAsync(new { id = firstId, result = new { value = "very-late" } });
            using var usable = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = usable.RootElement.GetProperty("id").GetInt64(),
                result = new { value = "usable" }
            });
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        for (var index = 0; index < canceledRequestCount; index++)
        {
            using var cancellation = new CancellationTokenSource();
            var pending = connection.RequestAsync<ValueResult>(
                "cancel", timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellation.Token);
            await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        releaseLateResponse.SetResult();

        var usableResult = await connection.RequestAsync<ValueResult>("usable", timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("usable", usableResult.Value);
        Assert.False(connection.HasExited);
    }

    [Fact]
    public async Task RequestTimeoutIsBoundedAndDoesNotTerminateConnection()
    {
        var requestReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            requestReceived.SetResult();
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        // The timeout also covers writing the request; under load it can expire before the request is written (then
        // nothing reached the server). That attempt is repeated with twice the timeout until the server holds the
        // request unanswered, which is the case this test is about. Either way the connection must stay usable.
        for (var timeout = TimeSpan.FromMilliseconds(50); ; timeout *= 2)
        {
            var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
                connection.RequestAsync<JsonElement>("timeout", timeout: timeout));
            Assert.Equal("Codex app-server request 'timeout' exceeded its configured timeout.", exception.Message);
            Assert.False(connection.HasExited);
            if (requestReceived.Task.IsCompleted) break;
            Assert.True(timeout < TimeSpan.FromSeconds(10), "the request was never written");
        }
    }

    [Fact]
    public void StartInfoUsesMinimalAllowlistAndExplicitOverrides()
    {
        var inherited = new Dictionary<string, string?>
        {
            ["PATH"] = "/trusted/bin",
            ["HOME"] = "/trusted/home",
            ["CODEX_HOME"] = "/trusted/codex",
            ["HARNESS_SECRET"] = "not-inherited"
        };
        var options = new CodexAppServerLaunchOptions(
            "/opt/codex",
            ["app-server", "--stdio"],
            "/work",
            new Dictionary<string, string?>
            {
                ["HOME"] = "/dedicated/home",
                ["CODEX_HOME"] = null,
                ["CODEX_CONFIG"] = "/dedicated/config"
            });

        var startInfo = CodexAppServerProcessFactory.BuildStartInfo(
            options, name => inherited.GetValueOrDefault(name));

        Assert.Equal("/opt/codex", startInfo.FileName);
        Assert.Equal("/work", startInfo.WorkingDirectory);
        Assert.Equal(["app-server", "--stdio"], startInfo.ArgumentList);
        Assert.Equal("/trusted/bin", startInfo.Environment["PATH"]);
        Assert.Equal("/dedicated/home", startInfo.Environment["HOME"]);
        Assert.Equal("/dedicated/config", startInfo.Environment["CODEX_CONFIG"]);
        Assert.False(startInfo.Environment.ContainsKey("CODEX_HOME"));
        Assert.False(startInfo.Environment.ContainsKey("HARNESS_SECRET"));
    }

    [Fact]
    public async Task RemoteErrorMessageIsBounded()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = request.RootElement.GetProperty("id").GetInt64(),
                error = new { code = -1, message = new string('s', 5_000) }
            });
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        var exception = await Assert.ThrowsAsync<CodexAppServerRemoteException>(() =>
            connection.RequestAsync<JsonElement>("remote-error", timeout: TimeSpan.FromSeconds(5)));
        Assert.True(exception.Message.Length <= CodexAppServerClient.MaxErrorLength);
    }

    [Fact]
    public async Task DisposeIsBoundedWhenExitReadsAndProcessDisposalDoNotComplete()
    {
        var process = new HangingProcess();
        var connection = new CodexAppServerConnection(process);
        var stopwatch = Stopwatch.StartNew();

        await connection.DisposeAsync();

        Assert.True(process.KillCalled);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DisposeTerminatesChildAndIsIdempotent()
    {
        var factory = InitializedFactory(process => process.ServerLifetime);
        var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        await connection.DisposeAsync();
        await connection.DisposeAsync();

        Assert.True(factory.Process!.KillCalled);
        Assert.True(factory.Process.Disposed);
        Assert.True(factory.Process.HasExited);
    }

    [Fact]
    public async Task AccountReadUsesExactNonRefreshingRequestAndReturnsNonSecretStatus()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", request.RootElement.GetProperty("method").GetString());
            Assert.False(request.RootElement.GetProperty("params").GetProperty("refreshToken").GetBoolean());
            await ReplyAsync(process, request, new
            {
                account = new { type = "chatgpt", email = "operator@example.test", planType = "plus" },
                requiresOpenaiAuth = false
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        var result = await service.ReadAccountAsync();

        Assert.Equal("chatgpt", result.Type);
        Assert.Equal("operator@example.test", result.Email);
        Assert.Equal("plus", result.PlanType);
        Assert.False(result.RequiresOpenaiAuth);
    }

    [Fact]
    public async Task DeviceCodeLoginUsesExactRequestAndBoundsResponseShape()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            Assert.Equal("account/login/start", request.RootElement.GetProperty("method").GetString());
            Assert.Equal("chatgptDeviceCode", request.RootElement.GetProperty("params").GetProperty("type").GetString());
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.ServerLifetime;
        });

        await using var service = CreateAccountService(factory);
        var result = await service.StartDeviceCodeLoginAsync();

        Assert.NotEqual("00000000-0000-4000-8000-000000000001", result.LoginId);
        Assert.Equal(43, result.LoginId.Length);
        Assert.All(result.LoginId, character => Assert.True(
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_'));
        Assert.Equal("https://auth.example.test/device", result.VerificationUrl);
        Assert.Equal("ABCD-EFGH", result.UserCode);
        Assert.InRange(result.ExpiresAt - DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
    }

    [Fact]
    public async Task AccountReadRejectsOversizedMetadata()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                account = new { type = "chatgpt", email = new string('x', 1_025), planType = "plus" },
                requiresOpenaiAuth = false
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.ReadAccountAsync());

        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task UnauthenticatedAccountReadDoesNotRetainSharedProcess()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                account = (object?)null,
                requiresOpenaiAuth = true
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        var status = await service.ReadAccountAsync();

        Assert.False(status.IsAuthenticated());
        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task GlobalAndThreadCollectorsPartitionConcurrentProtocolTraffic()
    {
        var process = new FakeProcess(candidate => candidate.ServerLifetime);
        await using var connection = new CodexAppServerConnection(process);
        using var global = connection.CollectProtocolNotifications();
        using var thread = connection.CollectProtocolNotifications("thread-1");
        var unscoped = JsonSerializer.SerializeToElement(new { authMode = "chatgpt" });
        var matching = JsonSerializer.SerializeToElement(new { threadId = "thread-1" });
        var other = JsonSerializer.SerializeToElement(new { threadId = "thread-2" });

        Assert.True(global.AcceptsNotification(unscoped));
        Assert.False(global.AcceptsNotification(matching));
        Assert.False(global.AcceptsRequest(unscoped));
        Assert.False(global.AcceptsRequest(matching));
        Assert.False(thread.AcceptsNotification(unscoped));
        Assert.True(thread.AcceptsNotification(matching));
        Assert.False(thread.AcceptsNotification(other));
        Assert.True(thread.AcceptsRequest(matching));
        Assert.False(thread.AcceptsRequest(other));
    }

    [Fact]
    public async Task CollectorRetainsRequestAccountingUntilExplicitAcknowledgementAfterLaterTerminal()
    {
        var process = new FakeProcess(candidate => candidate.ServerLifetime);
        await using var connection = new CodexAppServerConnection(process);
        using var collector = connection.CollectProtocolNotifications("thread-1");
        using var waits = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var requestRead = collector.ReadServerRequestAsync(waits.Token).AsTask();
        var terminalRead = collector.ReadAsync(waits.Token).AsTask();
        var parameters = JsonSerializer.SerializeToElement(new { threadId = "thread-1" });
        Assert.True(collector.TryWrite(new SequencedServerRequest(1,
            new(JsonSerializer.SerializeToElement("queued"), "item/tool/call", parameters))));
        Assert.True(collector.TryWrite(new SequencedNotification(2,
            new("turn/completed", parameters))));

        var terminal = await terminalRead;
        Assert.False(collector.HasReceivedAfter(terminal.Sequence));
        // Reading the later terminal cannot prove the earlier request was handled,
        // regardless of when the separate request-read continuation gets scheduled.
        Assert.True(collector.HasUnprocessedRequests);
        var request = await requestRead;
        Assert.True(collector.HasUnprocessedRequests);
        collector.AcknowledgeRequest(request.Sequence);
        Assert.False(collector.HasUnprocessedRequests);
        collector.AcknowledgeNotification(terminal.Sequence);
    }

    [Theory]
    [InlineData("http://auth.example.test/device", "ABCD-EFGH")]
    [InlineData("https://auth.example.test/device", "oversized")]
    public async Task DeviceCodeLoginRejectsMalformedOrOversizedResponse(
        string verificationUrl,
        string userCode)
    {
        if (userCode == "oversized") userCode = new string('x', 257);
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl,
                userCode
            });
            await ReplyNativeLoginCancellationAsync(process, "00000000-0000-4000-8000-000000000001");
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            service.StartDeviceCodeLoginAsync());

        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task LoginPollTimeoutIsPendingAndDoesNotConsumeSession()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        var started = await service.StartDeviceCodeLoginAsync();

        var waited = await service.PollLoginCompletionAsync(
            started.LoginId, TimeSpan.FromMilliseconds(25));
        var immediate = await service.PollLoginCompletionAsync(
            started.LoginId, TimeSpan.Zero);

        Assert.Equal(CodexLoginCompletionState.Pending, waited.State);
        Assert.Equal(CodexLoginCompletionState.Pending, immediate.State);
        Assert.False(factory.Process!.Disposed);
    }

    [Fact]
    public async Task LoginPollCancellationDoesNotConsumeOrTerminateSession()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        var started = await service.StartDeviceCodeLoginAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.PollLoginCompletionAsync(
                started.LoginId, TimeSpan.FromSeconds(5), cancellation.Token));
        var immediate = await service.PollLoginCompletionAsync(started.LoginId, TimeSpan.Zero);

        Assert.Equal(CodexLoginCompletionState.Pending, immediate.State);
        Assert.False(factory.Process!.Disposed);
    }

    [Fact]
    public async Task LoginCompletionRejectsOversizedNotificationWithoutLeakingProtocolError()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new
                {
                    loginId = "00000000-0000-4000-8000-000000000001",
                    success = false,
                    error = new string('x', 4_097),
                    onboardingEntrypoint = (string?)null
                }
            });
            await process.ServerLifetime;
        });
        var service = CreateAccountService(factory);
        try
        {
            var started = await service.StartDeviceCodeLoginAsync();
            var result = await service.PollLoginCompletionAsync(started.LoginId, TimeSpan.FromSeconds(5));
            Assert.Equal(CodexLoginCompletionState.Unavailable, result.State);
            Assert.True(factory.Process!.Disposed);
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.StartDeviceCodeLoginAsync());
        }
        finally { await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.DisposeAsync().AsTask()); }
    }

    [Fact]
    public async Task ConcurrentDeviceCodeLoginAdmissionStartsOnlyOneProcessAndReusesFailedSlot()
    {
        var releaseStarts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new CountingFakeProcessFactory(async (ordinal, process) =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            await ReplyAsync(process, initialize, new
            {
                userAgent = "codex-test",
                platformFamily = "unix",
                platformOs = "linux",
                codexHome = "/tmp/codex-home"
            });
            using var initialized = await process.ReadClientMessageAsync();
            await releaseStarts.Task;
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = $"00000000-0000-4000-8000-{ordinal:000000000000}",
                verificationUrl = ordinal == 1 ? "http://invalid.example.test" : "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            if (ordinal == 1)
                await ReplyNativeLoginCancellationAsync(process, $"00000000-0000-4000-8000-{ordinal:000000000000}");
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        var starts = Enumerable.Range(0, 2).Select(_ => service.StartDeviceCodeLoginAsync()).ToArray();
        await factory.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.StartCount);
        _ = Assert.Single(starts, task => task.IsFaulted);
        releaseStarts.SetResult();
        var outcomes = await Task.WhenAll(starts.Select(async task =>
        {
            try { await task; return true; }
            catch (Exception exception) when (exception is CodexAppServerProtocolException or CodexLoginCapacityException)
            { return false; }
        }));
        Assert.Equal(0, outcomes.Count(success => success));

        _ = await service.StartDeviceCodeLoginAsync();
        Assert.Equal(2, factory.StartCount);
    }

    [Fact]
    public async Task DisposalRejectsAndReleasesStartsReservedBeforeSessionPublication()
    {
        var releaseStarts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new CountingFakeProcessFactory(async (ordinal, process) =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            await ReplyAsync(process, initialize, new
            {
                userAgent = "codex-test",
                platformFamily = "unix",
                platformOs = "linux",
                codexHome = "/tmp/codex-home"
            });
            using var initialized = await process.ReadClientMessageAsync();
            await releaseStarts.Task;
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = $"00000000-0000-4000-8000-{ordinal:000000000000}",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await ReplyNativeLoginCancellationAsync(process, $"00000000-0000-4000-8000-{ordinal:000000000000}");
            await process.ServerLifetime;
        });
        var service = CreateAccountService(factory);
        var starts = new[] { service.StartDeviceCodeLoginAsync() };
        await factory.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposal = service.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        releaseStarts.SetResult();

        await Task.WhenAll(starts.Select(task => Assert.ThrowsAsync<ObjectDisposedException>(() => task)));
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartDeviceCodeLoginAsync());
        Assert.Equal(1, factory.StartCount);
        Assert.All(factory.Processes, process => Assert.True(process.Disposed));
    }

    [Fact]
    public async Task ConcurrentDisposalsShareDrainAndRejectNewStarts()
    {
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new CountingFakeProcessFactory(async (ordinal, process) =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            await ReplyAsync(process, initialize, new
            {
                userAgent = "codex-test",
                platformFamily = "unix",
                platformOs = "linux",
                codexHome = "/tmp/codex-home"
            });
            using var initialized = await process.ReadClientMessageAsync();
            await releaseStart.Task;
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = $"00000000-0000-4000-8000-{ordinal:000000000000}",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await ReplyNativeLoginCancellationAsync(process, $"00000000-0000-4000-8000-{ordinal:000000000000}");
            await process.ServerLifetime;
        });
        var service = CreateAccountService(factory);
        var start = service.StartDeviceCodeLoginAsync();
        await factory.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposals = Enumerable.Range(0, 8).Select(_ => service.DisposeAsync().AsTask()).ToArray();
        Assert.All(disposals, disposal => Assert.False(disposal.IsCompleted));
        Assert.All(disposals, disposal => Assert.Same(disposals[0], disposal));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartDeviceCodeLoginAsync());
        releaseStart.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => start);
        await Task.WhenAll(disposals).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(factory.Processes);
        Assert.All(factory.Processes, process => Assert.True(process.Disposed));
    }

    [Fact]
    public async Task DeviceCodeLoginCapsConcurrentProcessesAtOne()
    {
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000002",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        var sessions = new List<CodexDeviceCodeLogin>();
        for (var index = 0; index < 1; index++)
            sessions.Add(await service.StartDeviceCodeLoginAsync());

        await Assert.ThrowsAsync<CodexLoginCapacityException>(() =>
            service.StartDeviceCodeLoginAsync());
        Assert.Single(sessions.Select(session => session.LoginId).Distinct());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-native-uuid")]
    [InlineData("00000000000040008000000000000001")]
    [InlineData("{00000000-0000-4000-8000-000000000001}")]
    [InlineData("AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA")]
    public async Task InvalidNativeLoginIdsNeverBecomePublicSessionsOrAdmitReplacement(string nativeId)
    {
        var factory = InitializedFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new
            {
                type = "chatgptDeviceCode",
                loginId = nativeId,
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await process.ServerLifetime;
        });
        var service = CreateAccountService(factory);
        try
        {
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.StartDeviceCodeLoginAsync());
            Assert.Empty(PrivateField<System.Collections.IDictionary>(service, "_loginSessions"));
            Assert.True(factory.Process!.Disposed);
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.StartDeviceCodeLoginAsync());
        }
        finally { await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.DisposeAsync().AsTask()); }
    }

    [Theory]
    [InlineData(-32600)]
    [InlineData(-32603)]
    public async Task AuthoritativeNativeStartRejectionAllowsSafeNewAttempt(int rejectionCode)
    {
        var factory = new CountingFakeProcessFactory(async (ordinal, process) =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            await ReplyAsync(process, initialize, new
            {
                userAgent = "codex-test",
                platformFamily = "unix",
                platformOs = "linux",
                codexHome = "/tmp/codex-home"
            });
            using var initialized = await process.ReadClientMessageAsync();
            using var start = await process.ReadClientMessageAsync();
            if (ordinal == 1)
                await process.WriteServerMessageAsync(new
                {
                    id = start.RootElement.GetProperty("id").GetInt64(),
                    error = new { code = rejectionCode, message = "device login rejected before spawn" }
                });
            else
                await ReplyAsync(process, start, new
                {
                    type = "chatgptDeviceCode",
                    loginId = "00000000-0000-4000-8000-000000000002",
                    verificationUrl = "https://auth.example.test/device",
                    userCode = "ABCD-EFGH"
                });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        var rejection = await Assert.ThrowsAsync<CodexAppServerRemoteException>(() => service.StartDeviceCodeLoginAsync());
        Assert.Equal(rejectionCode, rejection.Code);
        var next = await service.StartDeviceCodeLoginAsync();
        Assert.Equal(43, next.LoginId.Length);
        Assert.Equal(2, factory.StartCount);
    }

    [Fact]
    public async Task MalformedNativeRejectionNeverActsAsProofOfUnstartedWriter()
    {
        var factory = InitializedFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = start.RootElement.GetProperty("id").GetInt64(),
                error = new { code = -32600 }
            });
            await process.ServerLifetime;
        });
        var service = CreateAccountService(factory);
        try
        {
            var malformed = await Assert.ThrowsAsync<CodexAppServerRemoteException>(() => service.StartDeviceCodeLoginAsync());
            Assert.Equal(0, malformed.Code);
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.StartDeviceCodeLoginAsync());
        }
        finally { await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.DisposeAsync().AsTask()); }
    }

    [Fact]
    public async Task LoginCancellationCoalescesJoinsNativeExitAndInspectsFreshAccount()
    {
        var cancelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCount = 0;
        var starts = 0;
        var inspectedEmail = "";
        var factory = InitializedFactory(async process =>
        {
            var ordinal = Interlocked.Increment(ref starts);
            if (ordinal % 2 != 0)
            {
                using var initialAccount = await process.ReadClientMessageAsync();
                Assert.Equal("account/read", initialAccount.RootElement.GetProperty("method").GetString());
                inspectedEmail = ordinal == 1 ? "existing@example.test" : "changed@example.test";
                await ReplyAsync(process, initialAccount, new
                {
                    account = new { type = "chatgpt", email = inspectedEmail, planType = "plus" },
                    requiresOpenaiAuth = true
                });
            }
            else
            {
                var protocolId = $"00000000-0000-4000-8000-{ordinal / 2:000000000000}";
                using var start = await process.ReadClientMessageAsync();
                Assert.Equal("account/login/start", start.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, start, new
                {
                    type = "chatgptDeviceCode",
                    loginId = protocolId,
                    verificationUrl = "https://auth.example.test/device",
                    userCode = "ABCD-EFGH"
                });
                using var cancel = await process.ReadClientMessageAsync();
                Assert.Equal("account/login/cancel", cancel.RootElement.GetProperty("method").GetString());
                Assert.Equal(protocolId, cancel.RootElement.GetProperty("params").GetProperty("loginId").GetString());
                Interlocked.Increment(ref cancelCount);
                await ReplyAsync(process, cancel, new { status = "canceled" });
                if (ordinal == 2)
                {
                    cancelReceived.SetResult();
                    await completeCancellation.Task;
                }
                await process.WriteServerMessageAsync(new
                {
                    method = "account/login/completed",
                    @params = new { loginId = protocolId, success = false, error = "Login was not completed" }
                });
            }
            await process.ServerLifetime;
        });
        var scope = new TestCodexAuthenticationScopeStore();
        await using var service = CreateAccountService(factory, authenticationScope: scope);
        Assert.True((await service.ReadAccountAsync()).IsAuthenticated());
        var originalProcess = factory.Process!;
        var started = await service.StartDeviceCodeLoginAsync();
        var cancellations = Enumerable.Range(0, 8).Select(_ => service.CancelLoginAsync(started.LoginId)).ToArray();
        try
        {
            await cancelReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(cancellations, task => Assert.False(task.IsCompleted));
            await Assert.ThrowsAsync<CodexLoginCapacityException>(() => service.StartDeviceCodeLoginAsync());
        }
        finally { completeCancellation.TrySetResult(); }
        var results = await Task.WhenAll(cancellations).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result => Assert.Equal(CodexLoginCompletionState.Cancelled, result.State));
        Assert.Equal(1, cancelCount);
        Assert.True(originalProcess.Disposed);
        Assert.False(originalProcess.KillCalled);
        Assert.NotSame(originalProcess, factory.Process);
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => scope.ReadGenerationAsync());
        Assert.Equal("changed@example.test", inspectedEmail);
        Assert.Equal(CodexLoginCompletionState.Cancelled, (await service.CancelLoginAsync(started.LoginId)).State);
        var replacement = await service.StartDeviceCodeLoginAsync();
        Assert.NotEqual(started.LoginId, replacement.LoginId);
        Assert.Equal(CodexLoginCompletionState.Cancelled, (await service.CancelLoginAsync(replacement.LoginId)).State);
        Assert.Equal(2, cancelCount);
        Assert.Equal(5, starts);
    }

    [Fact]
    public async Task CancellingHttpWaitDoesNotAbandonOwnedNativeLoginCancellation()
    {
        var cancelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            using var cancel = await process.ReadClientMessageAsync();
            await ReplyAsync(process, cancel, new { status = "canceled" });
            cancelReceived.SetResult();
            await finish.Task;
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new { loginId = "00000000-0000-4000-8000-000000000001", success = false }
            });
            await process.ServerLifetime;
        }, recoveredAccount: new(null, null, null, null, true));
        await using var service = CreateAccountService(factory);
        var started = await service.StartDeviceCodeLoginAsync();
        using var cancellation = new CancellationTokenSource();
        var caller = service.CancelLoginAsync(started.LoginId, cancellation.Token);
        try
        {
            await cancelReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller);
            Assert.False(factory.Process!.Disposed);
        }
        finally { finish.TrySetResult(); }
        Assert.Equal(CodexLoginCompletionState.Cancelled,
            (await service.CancelLoginAsync(started.LoginId).WaitAsync(TimeSpan.FromSeconds(5))).State);
        Assert.True(factory.Process!.Disposed);
    }

    [Theory]
    [InlineData("unknown", true)]
    [InlineData("canceled", false)]
    public async Task UncertainNativeCancellationContainsProcessAndBlocksReplacement(
        string status, bool malformed)
    {
        var factory = InitializedFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            using var cancel = await process.ReadClientMessageAsync();
            await ReplyAsync(process, cancel, new { status });
            await process.ServerLifetime;
        });
        // The cancel timeout bounds the cancel request too. Only the valid-status case waits it out (no completion
        // follows), so the malformed case gets a timeout its immediate reply cannot exceed even under load.
        var service = CreateAccountService(factory, loginCancelTimeout: malformed ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(1));
        var started = await service.StartDeviceCodeLoginAsync();
        var result = await service.CancelLoginAsync(started.LoginId).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(CodexLoginCompletionState.Unavailable, result.State);
        Assert.False(factory.Process!.KillCalled);
        Assert.True(factory.Process.Disposed);
        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.StartDeviceCodeLoginAsync());
        Assert.Contains("lifecycle cleanup failed", error.Message, StringComparison.Ordinal);
        IEnumerable<Exception> causes = error.InnerException is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : [error.InnerException!];
        Assert.Contains(causes, cause => cause.GetType() ==
            (malformed ? typeof(CodexAppServerProtocolException) : typeof(TimeoutException)));
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task LoginSuccessWinningCancellationRaceRemainsSuccessful()
    {
        var factory = InitializedFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            using var cancel = await process.ReadClientMessageAsync();
            await ReplyAsync(process, cancel, new { status = "notFound" });
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new { loginId = "00000000-0000-4000-8000-000000000001", success = true }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "account/updated",
                @params = new { authMode = "chatgpt", planType = "pro" }
            });
            using var account = await process.ReadClientMessageAsync();
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "new@example.test", planType = "pro" },
                requiresOpenaiAuth = true
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        var started = await service.StartDeviceCodeLoginAsync();
        Assert.Equal(CodexLoginCompletionState.Succeeded,
            (await service.CancelLoginAsync(started.LoginId)).State);
        Assert.False(factory.Process!.Disposed);
    }

    [Fact]
    public async Task ModelListUsesSchemaPaginationFieldsAndDeserializesMetadata()
    {
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "operator@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            using var request = await process.ReadClientMessageAsync();
            Assert.Equal("model/list", request.RootElement.GetProperty("method").GetString());
            var parameters = request.RootElement.GetProperty("params");
            Assert.Equal("cursor-1", parameters.GetProperty("cursor").GetString());
            Assert.Equal(10u, parameters.GetProperty("limit").GetUInt32());
            Assert.True(parameters.GetProperty("includeHidden").GetBoolean());
            await ReplyAsync(process, request, new
            {
                data = new[]
                {
                    new
                    {
                        id = "gpt", model = "gpt", upgrade = (string?)null, upgradeInfo = (object?)null,
                        availabilityNux = (object?)null, displayName = "GPT", description = "model",
                        modelSpecialty = (string?)null, hidden = false,
                        supportedReasoningEfforts = new[] { new { reasoningEffort = "high", description = "High" } },
                        defaultReasoningEffort = "high", inputModalities = new[] { "text" },
                        supportsPersonality = true, multiAgentVersion = "v1",
                        additionalSpeedTiers = Array.Empty<string>(), serviceTiers = Array.Empty<object>(),
                        defaultServiceTier = (string?)null, isDefault = true
                    }
                },
                nextCursor = "cursor-2"
            });
            await process.ServerLifetime;
        });

        await using var service = CreateAccountService(factory);
        var result = await service.ListModelsAsync("cursor-1", 10, true);

        Assert.Equal("cursor-2", result.NextCursor);
        Assert.Single(result.Data);
        Assert.Equal("GPT", result.Data[0].DisplayName);
        Assert.True(result.Data[0].IsDefault);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ModelListRejectsMalformedAndOversizedMetadata(bool oversized)
    {
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "operator@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                data = new[]
                {
                    new
                    {
                        id = oversized ? new string('x', 1_025) : "",
                        model = "gpt", upgrade = (string?)null, upgradeInfo = (object?)null,
                        availabilityNux = (object?)null, displayName = "GPT", description = "model",
                        modelSpecialty = (string?)null, hidden = false,
                        supportedReasoningEfforts = new[] { new { reasoningEffort = "high", description = "High" } },
                        defaultReasoningEffort = "high", inputModalities = new[] { "text" },
                        supportsPersonality = true, multiAgentVersion = (string?)null,
                        additionalSpeedTiers = Array.Empty<string>(), serviceTiers = Array.Empty<object>(),
                        defaultServiceTier = (string?)null, isDefault = true
                    }
                },
                nextCursor = (string?)null
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);

        var exception = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            service.ListModelsAsync(limit: 1, includeHidden: false));

        Assert.Equal("Codex app-server returned invalid or oversized model metadata.", exception.Message);
    }

    [Fact]
    public async Task LoginCompletionConsumesExactTypedNotificationForStartedLogin()
    {
        var startReplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000001",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            startReplied.SetResult();
            await Task.Delay(25);
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new { loginId = (string?)null, success = true }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new { loginId = "00000000-0000-4000-8000-000000000001", success = true, error = (string?)null, onboardingEntrypoint = "life_sciences" }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "account/updated",
                @params = new { authMode = "chatgpt", planType = "plus" }
            });
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "operator@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        var started = await service.StartDeviceCodeLoginAsync();
        await startReplied.Task;

        var result = await service.PollLoginCompletionAsync(
            started.LoginId, TimeSpan.FromSeconds(5));

        Assert.Equal(CodexLoginCompletionState.Succeeded, result.State);
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("abandoned_cancel")]
    [InlineData("cancel_timeout")]
    [InlineData("unpublished")]
    public async Task GlobalLoginConsumersRetireConsumedNotificationSequences(string outcome)
    {
        const string nativeLoginId = "00000000-0000-4000-8000-000000000007";
        const int noiseCount = CodexAppServerNotificationCollector.Capacity + 77;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var loginRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collectorReady = new TaskCompletionSource<(CodexAppServerNotificationCollector Collector,
            ChannelReader<SequencedNotification> Reader)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialNoiseConsumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processStarts = 0;
        var factory = InitializedFactory(async process =>
        {
            if (Interlocked.Increment(ref processStarts) > 1)
            {
                // ReadClientMessageAsync supplies the configured fresh-account
                // response, then remains owned until native stdin closes.
                using var unexpected = await process.ReadClientMessageAsync();
                throw new InvalidOperationException("Unexpected request after fresh account inspection.");
            }
            using var start = await process.ReadClientMessageAsync();
            Assert.Equal("account/login/start", start.RootElement.GetProperty("method").GetString());
            loginRequested.TrySetResult();
            var observer = await collectorReady.Task.WaitAsync(deadline.Token);
            await ReplyAsync(process, start, new
            {
                type = "chatgptDeviceCode",
                loginId = nativeLoginId,
                verificationUrl = outcome == "unpublished"
                    ? "http://auth.example.test/device" : "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            var sequence = 0L;
            async Task NotifyAsync(object notification)
            {
                await process.WriteServerMessageAsync(notification);
                sequence++;
                // Pace the producer by payload consumption, without acknowledging
                // any sequence from the test. Only production login consumers may
                // retire accounting; payload capacity cannot mask their leak.
                while (!observer.Collector.HasReceivedAfter(sequence - 1) || observer.Reader.Count != 0)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
            }
            async Task NoiseAsync()
            {
                for (var index = 0; index < noiseCount; index++)
                    await NotifyAsync(new { method = "account/login/progress", @params = new { index } });
            }
            if (outcome == "unpublished")
            {
                using var cancel = await process.ReadClientMessageAsync();
                Assert.Equal("account/login/cancel", cancel.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, cancel, new { status = "canceled" });
            }
            await NoiseAsync();
            initialNoiseConsumed.TrySetResult();
            if (outcome is "abandoned_cancel" or "cancel_timeout")
            {
                using var cancel = await process.ReadClientMessageAsync();
                Assert.Equal("account/login/cancel", cancel.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, cancel, new { status = "canceled" });
                cancelReceived.TrySetResult();
                if (outcome == "cancel_timeout")
                {
                    await process.ServerLifetime;
                    return;
                }
                await completeCancellation.Task.WaitAsync(deadline.Token);
                await NotifyAsync(new
                {
                    method = "account/login/completed",
                    @params = new { loginId = nativeLoginId, success = false }
                });
            }
            else
            {
                await NotifyAsync(new
                {
                    method = "account/login/completed",
                    @params = new { loginId = nativeLoginId, success = true }
                });
                // The second real consumer awaits account/updated after success.
                await NoiseAsync();
                await NotifyAsync(new { method = "account/updated", @params = new { authMode = "chatgpt" } });
                using var account = await process.ReadClientMessageAsync();
                Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, account, new
                {
                    account = new { type = "chatgpt", email = "fixture@example.test", planType = "plus" },
                    requiresOpenaiAuth = true
                });
            }
            await process.ServerLifetime;
        }, recoveredAccount: new(null, null, null, null, true));
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(
            new AuthenticationFixtureProcessFactory(factory)));
        var service = new CodexAccountService(host,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), TimeProvider.System,
            new TestCodexAuthenticationScopeStore(), outcome == "cancel_timeout"
                ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(10));
        try
        {
            var start = service.StartDeviceCodeLoginAsync(deadline.Token);
            await loginRequested.Task.WaitAsync(deadline.Token);
            var connection = PrivateField<CodexAppServerConnection>(host, "_connection");
            // Startup is held at its reply barrier, so membership is stable.
            var collector = Assert.Single(PrivateField<HashSet<CodexAppServerNotificationCollector>>(
                connection, "_notificationCollectors"));
            var reader = PrivateField<Channel<SequencedNotification>>(collector, "_notifications").Reader;
            Assert.True(reader.CanCount);
            collectorReady.TrySetResult((collector, reader));
            var originalProcess = factory.Process!;
            if (outcome == "unpublished")
            {
                var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => start);
                Assert.Contains("invalid device-code login response", failure.Message, StringComparison.Ordinal);
                Assert.Empty(PrivateField<System.Collections.IDictionary>(service, "_loginSessions"));
                Assert.True(originalProcess.Disposed);
            }
            else
            {
                var login = await start;
                await initialNoiseConsumed.Task.WaitAsync(deadline.Token);
                CodexLoginCompletion completion;
                if (outcome == "succeeded")
                {
                    completion = await service.PollLoginCompletionAsync(login.LoginId,
                        TimeSpan.FromSeconds(10), deadline.Token);
                    Assert.Equal(CodexLoginCompletionState.Succeeded, completion.State);
                }
                else if (outcome == "abandoned_cancel")
                {
                    using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    var abandoned = service.CancelLoginAsync(login.LoginId, caller.Token);
                    await cancelReceived.Task.WaitAsync(deadline.Token);
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
                    Assert.False(originalProcess.Disposed);
                    completeCancellation.TrySetResult();
                    completion = await service.CancelLoginAsync(login.LoginId, deadline.Token);
                    Assert.Equal(CodexLoginCompletionState.Cancelled, completion.State);
                    Assert.True(originalProcess.Disposed);
                }
                else
                {
                    completion = await service.CancelLoginAsync(login.LoginId, deadline.Token);
                    Assert.Equal(CodexLoginCompletionState.Unavailable, completion.State);
                    Assert.True(originalProcess.Disposed);
                    Assert.False(originalProcess.KillCalled);
                }
            }
            Assert.True(collector.HasReceivedAfter(noiseCount - 1));
            Assert.False(collector.HasUnprocessedNotificationBefore(long.MaxValue));
        }
        finally
        {
            completeCancellation.TrySetResult();
            collectorReady.TrySetCanceled();
            if (outcome == "cancel_timeout")
                await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => service.DisposeAsync().AsTask());
            else await service.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessfulLoginWaitsForNativeAccountReloadBeforeReadingNewIdentity(bool alreadyAuthenticated)
    {
        var completionSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonDocument>? accountRead = null;
        var observedEmail = "";
        var factory = InitializedFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000003",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            // An old update must not qualify the subsequent successful login.
            await process.WriteServerMessageAsync(new
            {
                method = "account/updated",
                @params = new { authMode = "chatgpt", planType = "plus" }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new { loginId = "00000000-0000-4000-8000-000000000003", success = true }
            });
            accountRead = process.ReadClientMessageAsync();
            completionSent.SetResult();
            await releaseReload.Task;
            // Reading before this update would return the pre-reload identity.
            if (accountRead.IsCompleted)
            {
                using var premature = await accountRead;
                observedEmail = alreadyAuthenticated ? "old@example.test" : "";
                await ReplyAsync(process, premature, new
                {
                    account = alreadyAuthenticated
                        ? new { type = "chatgpt", email = "old@example.test", planType = "plus" }
                        : null,
                    requiresOpenaiAuth = true
                });
            }
            else
            {
                await process.WriteServerMessageAsync(new
                {
                    method = "account/updated",
                    @params = new { authMode = "chatgpt", planType = "pro" }
                });
                using var refreshed = await accountRead;
                observedEmail = "new@example.test";
                await ReplyAsync(process, refreshed, new
                {
                    account = new { type = "chatgpt", email = "new@example.test", planType = "pro" },
                    requiresOpenaiAuth = true
                });
            }
            await process.ServerLifetime;
        });
        await using var service = CreateAccountService(factory);
        var started = await service.StartDeviceCodeLoginAsync();
        try
        {
            await completionSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(CodexLoginCompletionState.Pending,
                (await service.PollLoginCompletionAsync(started.LoginId, TimeSpan.FromMilliseconds(100))).State);
            Assert.False(accountRead!.IsCompleted);
        }
        finally { releaseReload.TrySetResult(); }
        Assert.Equal(CodexLoginCompletionState.Succeeded,
            (await service.PollLoginCompletionAsync(started.LoginId, TimeSpan.FromSeconds(5))).State);
        Assert.Equal("new@example.test", observedEmail);
    }

    [Fact]
    public async Task LoginExpiryCleanupIsJoinedOutsideAdmissionGateDuringDisposal()
    {
        var finishLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = InitializedFactory(async process =>
        {
            using var request = await process.ReadClientMessageAsync();
            await ReplyAsync(process, request, new
            {
                type = "chatgptDeviceCode",
                loginId = "00000000-0000-4000-8000-000000000004",
                verificationUrl = "https://auth.example.test/device",
                userCode = "ABCD-EFGH"
            });
            await finishLogin.Task;
            await process.WriteServerMessageAsync(new
            {
                method = "account/login/completed",
                @params = new { loginId = "00000000-0000-4000-8000-000000000004", success = false, error = "declined" }
            });
            await process.ServerLifetime;
        }, recoveredAccount: new(null, null, null, null, true));
        using var clock = new ExpiringLoginTimeProvider();
        var service = CreateAccountService(factory, clock);
        var gate = typeof(CodexAccountService).GetField("_loginAdmissionGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;
        clock.Gate = gate;
        Task? disposal = null;
        try
        {
            var started = await service.StartDeviceCodeLoginAsync();
            // The expiry task's delay creates the provider's first timer before
            // anything polls; its due time proves which timer is paused below.
            Assert.Equal(started.ExpiresAt - clock.GetUtcNow(),
                await clock.ExpiryTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            finishLogin.SetResult();
            Assert.Equal(CodexLoginCompletionState.Failed,
                (await service.PollLoginCompletionAsync(started.LoginId, TimeSpan.FromSeconds(5))).State);
            // Dispose off this thread so cleanup regressed under the gate pauses
            // the disposing thread while this one observes the gate.
            disposal = Task.Run(() => service.DisposeAsync().AsTask());
            // Paused inside the expiry delay's timer cleanup, run by the
            // cancellation callbacks disposal triggers. That callback work must
            // not inherit the login ownership gate.
            Assert.False(await clock.ExpiryTimerDisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                "Expiry timer cleanup ran under the login admission gate.");
            // The expiry task can complete while its delay's timer cleanup is
            // still paused, so the observer may concurrently and briefly hold
            // the gate to retire the session. No thread may hold the gate
            // across this paused cleanup; the pause outlasts this acquisition.
            var entered = Monitor.TryEnter(gate, TimeSpan.FromSeconds(5));
            if (entered) Monitor.Exit(gate);
            Assert.True(entered);
            // Disposal joins the paused cleanup before releasing session resources.
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            clock.ReleaseTimerDisposal.Set();
            await (disposal ?? service.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(factory.Process!.Disposed);
    }

    // Timers never fire; time stays frozen. Only the first timer (the login
    // expiry delay) pauses its disposal: later timers, such as a poll's
    // WaitAsync timeout, dispose immediately and signal nothing.
    private sealed class ExpiringLoginTimeProvider : TimeProvider, IDisposable
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        private int _timersCreated;
        internal object? Gate { get; set; }
        // Completed with the first timer's due time.
        internal TaskCompletionSource<TimeSpan> ExpiryTimerCreated { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Completed with whether the disposing thread held Gate on entry.
        internal TaskCompletionSource<bool> ExpiryTimerDisposalStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim ReleaseTimerDisposal { get; } = new();

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Increment(ref _timersCreated) != 1) return new IdleTimer();
            ExpiryTimerCreated.SetResult(dueTime);
            return new PausedTimer(this);
        }

        public void Dispose() => ReleaseTimerDisposal.Dispose();

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class PausedTimer(ExpiringLoginTimeProvider owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose()
            {
                owner.ExpiryTimerDisposalStarted.TrySetResult(Monitor.IsEntered(owner.Gate!));
                // Must outlast the test's bounded gate acquisition so a holder
                // that waits on this cleanup cannot be masked by this timeout.
                if (!owner.ReleaseTimerDisposal.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Test did not release login timer disposal.");
            }
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static CodexAccountService CreateAccountService(
        ICodexAppServerProcessFactory factory, TimeProvider? timeProvider = null,
        TimeSpan? loginCancelTimeout = null, ICodexAuthenticationScopeStore? authenticationScope = null)
    {
        var client = new CodexAppServerClient(new AuthenticationFixtureProcessFactory(factory));
        return new(new CodexAppServerConnectionHost(client), new CodexSettings(
                "/usr/local/bin/codex", "/var/lib/harness/codex", CodexSettings.DefaultRequiredVersion),
            timeProvider ?? TimeProvider.System,
            authenticationScope ?? new TestCodexAuthenticationScopeStore(), loginCancelTimeout);
    }

    private static async Task ReplyNativeLoginCancellationAsync(FakeProcess process, string protocolLoginId)
    {
        using var cancel = await process.ReadClientMessageAsync();
        Assert.Equal("account/login/cancel", cancel.RootElement.GetProperty("method").GetString());
        Assert.Equal(protocolLoginId, cancel.RootElement.GetProperty("params").GetProperty("loginId").GetString());
        await ReplyAsync(process, cancel, new { status = "canceled" });
        await process.WriteServerMessageAsync(new
        {
            method = "account/login/completed",
            @params = new { loginId = protocolLoginId, success = false }
        });
    }

    private static FakeProcessFactory InitializedFactory(
        Func<FakeProcess, Task> afterInitialize, CodexAccountStatus? recoveredAccount = null)
    {
        var starts = 0;
        return new(async process =>
        {
            if (Interlocked.Increment(ref starts) > 1) process.AutomaticAccountStatus = recoveredAccount;
            using var initialize = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = initialize.RootElement.GetProperty("id").GetInt64(),
                result = new
                {
                    userAgent = "codex-test",
                    platformFamily = "unix",
                    platformOs = "linux",
                    codexHome = "/tmp/codex-home"
                }
            });
            using var initialized = await process.ReadClientMessageAsync();
            Assert.Equal("initialized", initialized.RootElement.GetProperty("method").GetString());
            await afterInitialize(process);
        });
    }


    [Fact]
    public async Task RuntimeReusesOneAuthenticatedProcessAcrossTurnsAndClosesAtHostShutdown()
    {
        var factory = RuntimeFactory(async process =>
        {
            for (var index = 1; index <= 2; index++)
            {
                using var thread = await process.ReadClientMessageAsync();
                Assert.Equal("thread/start", thread.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, thread, new { thread = new { id = $"thread-{index}" } });
                using var turn = await process.ReadClientMessageAsync();
                Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, turn, new
                {
                    turn = new { id = $"turn-{index}", status = "inProgress", items = Array.Empty<object>() }
                });
                await process.WriteServerMessageAsync(new
                {
                    method = "turn/completed",
                    @params = new
                    {
                        threadId = $"thread-{index}",
                        turn = new { id = $"turn-{index}", status = "completed", items = Array.Empty<object>() }
                    }
                });
            }
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var first = await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("first"), timeout: TimeSpan.FromSeconds(5));
        var process = factory.Process;
        var second = await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("second"), timeout: TimeSpan.FromSeconds(5));

        Assert.Equal("thread-1", first.ThreadId);
        Assert.Equal("thread-2", second.ThreadId);
        Assert.Same(process, factory.Process);
        Assert.False(process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task RuntimeAccumulatesPerResponseCodexCacheUsageForTheActiveTurn()
    {
        var observed = new List<HarnessTurnUsage>();
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-usage" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-usage", status = "inProgress", items = Array.Empty<object>() }
            });
            await WriteUsageAsync(process,
                total: new { inputTokens = 100, cachedInputTokens = 40, cacheWriteInputTokens = 20, outputTokens = 5, reasoningOutputTokens = 2, totalTokens = 105 },
                last: new { inputTokens = 100, cachedInputTokens = 40, cacheWriteInputTokens = 20, outputTokens = 5, reasoningOutputTokens = 2, totalTokens = 105 });
            await WriteUsageAsync(process,
                total: new { inputTokens = 170, cachedInputTokens = 90, cacheWriteInputTokens = 20, outputTokens = 8, reasoningOutputTokens = 3, totalTokens = 178 },
                last: new { inputTokens = 70, cachedInputTokens = 50, outputTokens = 3, reasoningOutputTokens = 1, totalTokens = 73 });
            await process.WriteServerMessageAsync(new
            {
                id = "usage-tool",
                method = "item/tool/call",
                @params = new
                {
                    threadId = "thread-usage",
                    turnId = "turn-usage",
                    callId = "usage-call",
                    tool = "lookup",
                    arguments = new { }
                }
            });
            using var response = await process.ReadClientMessageAsync();
            Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "thread-usage",
                    turn = new { id = "turn-usage", status = "completed", items = Array.Empty<object>() }
                }
            });

            async Task WriteUsageAsync(FakeProcess target, object total, object last) =>
                await target.WriteServerMessageAsync(new
                {
                    method = "thread/tokenUsage/updated",
                    @params = new
                    {
                        threadId = "thread-usage",
                        turnId = "turn-usage",
                        tokenUsage = new { total, last, modelContextWindow = 258400 }
                    }
                });
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", UsageUpdatedCallback: observed.Add),
            (_, _) =>
            {
                Assert.Equal(2, observed.Count);
                Assert.Equal(73, observed[^1].ContextTokens);
                return Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                    [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("ok")], true));
            }, timeout: TimeSpan.FromSeconds(5));

        Assert.Equal(new HarnessTurnUsage(170, 8, 90, 20, 73, 258_400), result.Usage);
        Assert.Equal(new[]
        {
            new HarnessTurnUsage(100, 5, 40, 20, 105, 258_400),
            new HarnessTurnUsage(170, 8, 90, 20, 73, 258_400)
        }, observed);
    }

    // A repeated token-usage update (same cumulative total, same `last`) bills nothing
    // more; billing follows the growth of the total, not a sum of `last` values.
    [Fact]
    public async Task RepeatedTokenUsageUpdateIsNotBilledTwice()
    {
        var observed = new List<HarnessTurnUsage>();
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-repeat" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-repeat", status = "inProgress", items = Array.Empty<object>() }
            });
            var first = new { inputTokens = 100, cachedInputTokens = 40, cacheWriteInputTokens = 0, outputTokens = 5, reasoningOutputTokens = 1, totalTokens = 105 };
            var second = new { inputTokens = 30, cachedInputTokens = 20, cacheWriteInputTokens = 0, outputTokens = 7, reasoningOutputTokens = 2, totalTokens = 37 };
            var grown = new { inputTokens = 130, cachedInputTokens = 60, cacheWriteInputTokens = 0, outputTokens = 12, reasoningOutputTokens = 3, totalTokens = 142 };
            foreach (var (total, last) in new (object Total, object Last)[] { (first, first), (first, first), (grown, second) })
                await process.WriteServerMessageAsync(new
                {
                    method = "thread/tokenUsage/updated",
                    @params = new { threadId = "thread-repeat", turnId = "turn-repeat", tokenUsage = new { total, last, modelContextWindow = 258400 } }
                });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new { threadId = "thread-repeat", turn = new { id = "turn-repeat", status = "completed", items = Array.Empty<object>() } }
            });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", UsageUpdatedCallback: observed.Add), timeout: TimeSpan.FromSeconds(5));
        Assert.Equal(3, observed.Count);
        Assert.Equal(new HarnessTurnUsage(130, 12, 60, 0, 37, 258_400), result.Usage);
    }

    [Theory]
    [InlineData(null, 100, false)]
    [InlineData(0L, 100, true)]
    [InlineData(258400L, -1, true)]
    public async Task RuntimeUsageObserverPreservesUnknownOccupancyAndRejectsInvalidUsage(
        long? window, int inputTokens, bool invalid)
    {
        var observed = new List<HarnessTurnUsage>();
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-usage" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-usage", status = "inProgress", items = Array.Empty<object>() }
            });
            var usage = new
            {
                inputTokens,
                cachedInputTokens = 0,
                outputTokens = 5,
                reasoningOutputTokens = 0,
                totalTokens = inputTokens + 5
            };
            await process.WriteServerMessageAsync(new
            {
                method = "thread/tokenUsage/updated",
                @params = new
                {
                    threadId = "thread-usage",
                    turnId = "turn-usage",
                    tokenUsage = new { total = usage, last = usage, modelContextWindow = window }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "thread-usage",
                    turn = new { id = "turn-usage", status = "completed", items = Array.Empty<object>() }
                }
            });
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var operation = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", UsageUpdatedCallback: observed.Add),
            timeout: TimeSpan.FromSeconds(5));
        if (invalid)
        {
            await Assert.ThrowsAnyAsync<CodexAppServerProtocolException>(() => operation);
            Assert.Empty(observed);
        }
        else
        {
            var result = await operation;
            var update = Assert.Single(observed);
            Assert.Equal(result.Usage, update);
            Assert.Equal(100, update.PromptTokens);
            Assert.Null(update.ContextTokens);
            Assert.Null(update.ContextMaximumTokens);
        }
    }

    [Fact]
    public async Task RuntimeForwardsScopedSubagentLifecycleItemsToTheTurnObserver()
    {
        var observed = new List<HarnessSubagentActivity>();
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "thread-subagent" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new
                {
                    id = "turn-subagent",
                    status = "inProgress",
                    items = Array.Empty<object>()
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/started",
                @params = new
                {
                    threadId = "thread-subagent",
                    turnId = "turn-subagent",
                    item = new
                    {
                        id = "activity-started",
                        type = "subAgentActivity",
                        agentThreadId = "agent-1",
                        agentPath = "root/agent-1",
                        kind = "started"
                    }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "thread-subagent",
                    turnId = "turn-subagent",
                    item = new
                    {
                        id = "activity-stopped",
                        type = "subAgentActivity",
                        agentThreadId = "agent-1",
                        agentPath = "root/agent-1",
                        kind = "interrupted"
                    }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "thread-subagent",
                    turn = new
                    {
                        id = "turn-subagent",
                        status = "completed",
                        items = Array.Empty<object>()
                    }
                }
            });
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default,
            ClientInfo,
            new CodexAppServerExecution(
                "hello",
                SubagentActivityCallback: activity =>
                {
                    observed.Add(activity);
                    return ValueTask.CompletedTask;
                }),
            timeout: TimeSpan.FromSeconds(5));

        Assert.Equal([
            new("agent-1", HarnessSubagentActivityKind.Started),
            new("agent-1", HarnessSubagentActivityKind.Stopped)
        ], observed);
    }

    [Fact]
    public async Task AccountAndRuntimeShareTheSameAuthenticatedHarnessProcess()
    {
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "operator@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            process.AutomaticDefaults = true;
            using var thread = await process.ReadClientMessageAsync();
            Assert.Equal("thread/start", thread.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, thread, new { thread = new { id = "shared-thread" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "shared-turn", status = "inProgress", items = Array.Empty<object>() }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "shared-thread",
                    turn = new { id = "shared-turn", status = "completed", items = Array.Empty<object>() }
                }
            });
            await process.ServerLifetime;
        });
        var client = new CodexAppServerClient(factory);
        var host = new CodexAppServerConnectionHost(client);
        var settings = new CodexSettings(
            "/usr/local/bin/codex", "/var/lib/harness/codex", CodexSettings.DefaultRequiredVersion);
        await using var accountService = new CodexAccountService(
            host, settings, TimeProvider.System, new TestCodexAuthenticationScopeStore());
        var runtime = new CodexAppServerRuntime(host);

        var account = await accountService.ReadAccountAsync();
        var result = await runtime.ExecuteAsync(
            settings.LaunchOptions(), new("harness", "1", "Harness"),
            new CodexAppServerExecution("hello"), timeout: TimeSpan.FromSeconds(5));

        Assert.Equal("chatgpt", account.Type);
        Assert.Equal("shared-thread", result.ThreadId);
        Assert.False(factory.Process!.Disposed);
        await accountService.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    [Fact]
    public async Task InvalidatedLeaseRetiresSharedProcessOnlyAfterSiblingLeasesFinish()
    {
        var factory = InitializedFactory(process => process.ServerLifetime);
        await using var host = new CodexAppServerConnectionHost(
            new CodexAppServerClient(factory));

        var first = await host.AcquireAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        var second = await host.AcquireAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        var process = factory.Process!;

        first.Invalidate();
        await first.DisposeAsync();
        Assert.False(process.Disposed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.AcquireAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo));

        await second.DisposeAsync();
        Assert.True(process.Disposed);
        await using var replacement = await host.AcquireAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo);
        Assert.NotSame(process, factory.Process);
    }

    [Fact]
    public async Task RuntimeDoesNotRetainOrStartTurnsOnUnauthenticatedConnection()
    {
        var factory = InitializedFactory(async process =>
        {
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new { account = (object?)null, requiresOpenaiAuth = true });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        await Assert.ThrowsAsync<CodexAuthenticationRequiredException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("must not run"), timeout: TimeSpan.FromSeconds(5)));

        Assert.True(factory.Process!.Disposed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task RuntimeStartsThreadAndCompletesOneTurnWithExactMethods(int historyToolPairs)
    {
        var reasoningObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contentObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<JsonElement> history =
        [
            JsonSerializer.SerializeToElement(new
            {
                type = "message",
                role = "user",
                content = new[] { new { type = "input_text", text = "old question" } }
            })
        ];
        for (var i = 0; i < historyToolPairs; i++)
        {
            var id = $"old-tool-{i}";
            history.Add(JsonSerializer.SerializeToElement(new
            {
                type = "function_call",
                call_id = id,
                name = "fixture",
                arguments = "{}"
            }));
            // A normal text history can grow well past 1 MiB only when escaped for JSON.
            history.Add(JsonSerializer.SerializeToElement(new
            {
                type = "function_call_output",
                call_id = id,
                output = new string('<', 32_000)
            }));
        }
        var factory = RuntimeFactory(async process =>
        {
            using var threadStart = await process.ReadClientMessageAsync();
            Assert.Equal("thread/start", threadStart.RootElement.GetProperty("method").GetString());
            var threadParams = threadStart.RootElement.GetProperty("params");
            Assert.Equal("/work", threadParams.GetProperty("cwd").GetString());
            Assert.Equal("follow policy", threadParams.GetProperty("developerInstructions").GetString());
            Assert.False(threadParams.GetProperty("ephemeral").GetBoolean());
            Assert.Empty(threadParams.GetProperty("environments").EnumerateArray());
            AssertIsolatedThreadConfig(threadParams);
            await ReplyAsync(process, threadStart, new { thread = new { id = "thread-1" } });

            using var inject = await process.ReadClientMessageAsync();
            Assert.Equal("thread/inject_items", inject.RootElement.GetProperty("method").GetString());
            var injectParams = inject.RootElement.GetProperty("params");
            Assert.Equal("thread-1", injectParams.GetProperty("threadId").GetString());
            var injected = injectParams.GetProperty("items");
            Assert.Equal(history.Count, injected.GetArrayLength());
            for (var i = 0; i < history.Count; i++)
                Assert.True(JsonElement.DeepEquals(history[i], injected[i]), $"History changed at item {i}.");
            var injectedWireBytes = System.Text.Encoding.UTF8.GetByteCount(inject.RootElement.GetRawText());
            Assert.Equal(historyToolPairs > 0, injectedWireBytes > CodexAppServerClient.MaxMessageBytes);
            await ReplyAsync(process, inject, new { });

            using var turnStart = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", turnStart.RootElement.GetProperty("method").GetString());
            var turnParams = turnStart.RootElement.GetProperty("params");
            Assert.Equal("thread-1", turnParams.GetProperty("threadId").GetString());
            Assert.Equal("text", turnParams.GetProperty("input")[0].GetProperty("type").GetString());
            Assert.Equal("hello", turnParams.GetProperty("input")[0].GetProperty("text").GetString());
            Assert.Equal("high", turnParams.GetProperty("effort").GetString());
            Assert.Empty(turnParams.GetProperty("environments").EnumerateArray());
            await ReplyAsync(process, turnStart, new { turn = new { id = "turn-1", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/reasoning/textDelta", @params = new { threadId = "thread-1", turnId = "turn-1", itemId = "reasoning-1", delta = "think" } });
            await reasoningObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1", delta = "answer" } });
            await contentObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        }, initialize => Assert.True(initialize.GetProperty("params").GetProperty("capabilities")
            .GetProperty("experimentalApi").GetBoolean()));

        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var contentDeltas = new List<string>();
        var reasoningDeltas = new List<string>();
        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution(
                "hello",
                Cwd: "/work",
                ReasoningEffort: "high",
                DeveloperInstructions: "follow policy",
                HistoryItems: history), timeout: TimeSpan.FromSeconds(5),
            onContentDelta: delta => { contentDeltas.Add(delta); contentObserved.SetResult(); return ValueTask.CompletedTask; },
            onReasoningDelta: delta => { reasoningDeltas.Add(delta); reasoningObserved.SetResult(); return ValueTask.CompletedTask; });

        Assert.Equal("thread-1", result.ThreadId);
        Assert.Equal("turn-1", result.TurnId);
        Assert.Equal("answer", result.AssistantText);
        Assert.Equal("think", result.ReasoningText);
        Assert.Equal(["answer"], contentDeltas);
        Assert.Equal(["think"], reasoningDeltas);
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    [Fact]
    public async Task OversizedRequestsKeepControlAndConversationFrameLimitsSeparate()
    {
        var factory = InitializedFactory(async process =>
        {
            using var next = await process.ReadClientMessageAsync();
            Assert.Equal("after-limits", next.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, next, new { value = "connection still usable" });
            await process.ServerLifetime;
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));

        var largeText = new string('x', CodexAppServerClient.MaxMessageBytes);
        var ordinaryFailure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<ValueResult>("ordinary", new { text = largeText }));
        Assert.Contains("'ordinary'", ordinaryFailure.Message);
        Assert.Contains($"{CodexAppServerClient.MaxMessageBytes}-byte limit", ordinaryFailure.Message);

        var item = JsonSerializer.SerializeToElement(new { type = "function_call_output", call_id = "a", output = largeText });
        var history = Enumerable.Repeat(item,
            CodexAppServerClient.MaxConversationMessageBytes / CodexAppServerClient.MaxMessageBytes).ToArray();
        var historyFailure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            connection.RequestAsync<CodexAppServerProtocol.ThreadInjectItemsResponse>(
                CodexAppServerProtocol.ThreadInjectItemsMethod,
                new CodexAppServerProtocol.ThreadInjectItemsParams("thread", history)));
        Assert.Contains("'thread/inject_items'", historyFailure.Message);
        Assert.Contains($"{CodexAppServerClient.MaxConversationMessageBytes}-byte limit", historyFailure.Message);
        Assert.Equal("connection still usable", (await connection.RequestAsync<ValueResult>("after-limits")).Value);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("\"contextWindowExceeded\"", false)]
    [InlineData("\"usageLimitExceeded\"", true)]
    [InlineData("\"serverOverloaded\"", true)]
    [InlineData("{\"responseTooManyFailedAttempts\":{\"httpStatusCode\":429}}", true)]
    [InlineData("{\"responseTooManyFailedAttempts\":{\"httpStatusCode\":500}}", false)]
    [InlineData("{\"httpConnectionFailed\":{\"httpStatusCode\":null}}", false)]
    public async Task RuntimeResumesExistingThreadAndRejectsFailedTerminal(string info, bool limited)
    {
        var factory = RuntimeFactory(async process =>
        {
            using var resume = await process.ReadClientMessageAsync();
            Assert.Equal("thread/resume", resume.RootElement.GetProperty("method").GetString());
            var resumeParams = resume.RootElement.GetProperty("params");
            Assert.Equal("thread-existing", resumeParams.GetProperty("threadId").GetString());
            Assert.True(resumeParams.GetProperty("excludeTurns").GetBoolean());
            AssertIsolatedThreadConfig(resumeParams);
            await ReplyAsync(process, resume, new { thread = new { id = "thread-existing" } });
            using var turnStart = await process.ReadClientMessageAsync();
            Assert.Empty(turnStart.RootElement.GetProperty("params")
                .GetProperty("environments").EnumerateArray());
            await ReplyAsync(process, turnStart, new { turn = new { id = "turn-failed", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-existing", turn = new { id = "turn-failed", status = "failed", items = Array.Empty<object>(), error = new { message = "model failed", codexErrorInfo = JsonSerializer.Deserialize<JsonElement>(info) } } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAnyAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", "thread-existing"), timeout: TimeSpan.FromSeconds(5)));

        Assert.Equal("model failed", error.Message);
        Assert.Equal(limited, NativeRateLimitException.Find(error) is not null);
        // Codex keeps the thread of a turn that a limit ended, so the next turn goes on in it.
        Assert.Equal(limited ? new NativeKeptTurn("thread-existing", "turn-failed", 0) : null,
            (error as IHarnessProviderStreamFailure)?.PartialTurn.Kept);
    }

    // Codex 0.180.0 says when a usage limit resets only in the account's rate-limit notice that it sends before the end of the turn
    // the limit refused. "@" stands for now in Unix seconds.
    [Theory]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":@600},"secondary":{"usedPercent":40,"resetsAt":@9000}}""", 600)]
    [InlineData("""{"primary":{"usedPercent":12,"resetsAt":@600},"secondary":{"usedPercent":100,"resetsAt":@9000},"rateLimitReachedType":"rate_limit_reached"}""", 9000)]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":@9000},"secondary":{"usedPercent":100,"resetsAt":@600}}""", 600)]
    [InlineData("""{"primary":{"usedPercent":99,"resetsAt":@600},"secondary":null}""", null)]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":null}}""", null)]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":@-5}}""", null)]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":@600},"rateLimitReachedType":"workspace_member_credits_depleted"}""", null)]
    [InlineData("""{"primary":{"usedPercent":"all","resetsAt":@600}}""", null)]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":@600}}""", null, "rateLimitExceeded")]
    [InlineData("""{"primary":{"usedPercent":100,"resetsAt":@600}}""", null, "usageLimitExceeded", true)]
    public async Task AUsageLimitLastsUntilItsUsedUpWindowResets(string rateLimits, int? seconds, string error = "usageLimitExceeded",
        bool otherAccount = false)
    {
        var factory = RuntimeFactory(async process =>
        {
            using var resume = await process.ReadClientMessageAsync();
            await ReplyAsync(process, resume, new { thread = new { id = "thread-limit" } });
            using var turnStart = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turnStart, new { turn = new { id = "turn-limit", status = "inProgress", items = Array.Empty<object>() } });
            var notice = Regex.Replace(rateLimits, "@(-?[0-9]+)", match =>
                (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture));
            await process.WriteServerMessageAsync(new { method = "account/rateLimits/updated", @params = new { rateLimits = JsonSerializer.Deserialize<JsonElement>(notice) } });
            if (otherAccount) await process.WriteServerMessageAsync(new { method = "account/updated", @params = new { authMode = "chatgpt", planType = "plus" } });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-limit", turn = new { id = "turn-limit", status = "failed", items = Array.Empty<object>(), error = new { message = "You've hit your usage limit.", codexErrorInfo = error } } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var failure = await Assert.ThrowsAnyAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", "thread-limit"), timeout: TimeSpan.FromSeconds(5)));

        var limit = Assert.IsType<NativeRateLimitException>(NativeRateLimitException.Find(failure));
        if (seconds is { } expected) Assert.InRange(limit.RetryAfter!.Value.TotalSeconds, expected - 30, expected);
        else Assert.Null(limit.RetryAfter);
    }

    [Fact]
    public async Task RuntimeContinuesSupportedDynamicToolRequest()
    {
        var schema = JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone();
        var toolObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            Assert.True(start.RootElement.GetProperty("params").GetProperty("dynamicTools").GetArrayLength() == 1);
            await ReplyAsync(process, start, new { thread = new { id = "thread-tool" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-tool", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { id = "request-1", method = "item/tool/call", @params = new { threadId = "thread-tool", turnId = "turn-tool", callId = "call-1", @namespace = (string?)null, tool = "lookup", arguments = new { q = "x" } } });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal("request-1", response.RootElement.GetProperty("id").GetString());
            Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            Assert.Equal("inputText", response.RootElement.GetProperty("result").GetProperty("contentItems")[0].GetProperty("type").GetString());
            toolObserved.SetResult();
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-tool", turn = new { id = "turn-tool", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        }, initialize => Assert.True(initialize.GetProperty("params").GetProperty("capabilities")
            .GetProperty("experimentalApi").GetBoolean()));
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", DynamicTools: [new("function", "lookup", "lookup", schema)]),
            (call, _) => Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("ok")], true)),
            TimeSpan.FromSeconds(5));

        await toolObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", result.Status);
    }

    // Native 0.180.0 reports usage once per model response, after that response's calls were answered.
    [Fact]
    public async Task CallsOfOneResponseShareAStepAndTheNextResponseStartsAnother()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-steps" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-steps", status = "inProgress", items = Array.Empty<object>() } });
            var usage = new { totalTokens = 10, inputTokens = 8, cachedInputTokens = 0, outputTokens = 2, reasoningOutputTokens = 0 };
            foreach (var response in new[] { new[] { 1, 2 }, [3] })
            {
                foreach (var ordinal in response)
                    await process.WriteServerMessageAsync(new { id = $"request-{ordinal}", method = "item/tool/call", @params = new { threadId = "thread-steps", turnId = "turn-steps", callId = $"call-{ordinal}", @namespace = (string?)null, tool = "lookup", arguments = new { } } });
                foreach (var _ in response) using (await process.ReadClientMessageAsync()) { }
                await process.WriteServerMessageAsync(new { method = "thread/tokenUsage/updated", @params = new { threadId = "thread-steps", turnId = "turn-steps", tokenUsage = new { total = usage, last = usage, modelContextWindow = 258400 } } });
            }
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-steps", turn = new { id = "turn-steps", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var steps = new List<(string Call, int Step)>();

        await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", DynamicTools: [new("function", "lookup", "lookup", JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone())]),
            (call, _) =>
            {
                steps.Add((call.CallId, call.Step));
                return Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse([CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("ok")], true));
            }, TimeSpan.FromSeconds(5));

        Assert.Equal([("call-1", 0), ("call-2", 0), ("call-3", 1)], steps);
    }

    [Fact]
    public async Task RuntimeAnswersConcurrentlyIssuedDynamicToolRequestsOneAtATimeInArrivalOrder()
    {
        // Native 0.180.0 issues every dynamic call of one model response before any
        // result returns. Harness keeps executing and recording them serially.
        var schema = JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone();
        var bothQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new List<string>();
        var active = 0;
        var maximumActive = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-parallel" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-parallel", status = "inProgress", items = Array.Empty<object>() } });
            foreach (var ordinal in new[] { 1, 2 })
                await process.WriteServerMessageAsync(new
                {
                    method = "item/started",
                    @params = new
                    {
                        threadId = "thread-parallel",
                        turnId = "turn-parallel",
                        item = new { id = $"call-{ordinal}", type = "dynamicToolCall" }
                    }
                });
            foreach (var ordinal in new[] { 1, 2 })
                await process.WriteServerMessageAsync(new
                {
                    id = $"request-{ordinal}",
                    method = "item/tool/call",
                    @params = new
                    {
                        threadId = "thread-parallel",
                        turnId = "turn-parallel",
                        callId = $"call-{ordinal}",
                        @namespace = (string?)null,
                        tool = "lookup",
                        arguments = new { ordinal }
                    }
                });
            bothQueued.SetResult();
            foreach (var ordinal in new[] { 1, 2 })
            {
                using var response = await process.ReadClientMessageAsync();
                Assert.Equal($"request-{ordinal}", response.RootElement.GetProperty("id").GetString());
                var result = response.RootElement.GetProperty("result");
                Assert.True(result.GetProperty("success").GetBoolean());
                Assert.Equal($"call-{ordinal}", result.GetProperty("contentItems")[0].GetProperty("text").GetString());
            }
            foreach (var ordinal in new[] { 1, 2 })
                await process.WriteServerMessageAsync(new
                {
                    method = "item/completed",
                    @params = new
                    {
                        threadId = "thread-parallel",
                        turnId = "turn-parallel",
                        item = new { id = $"call-{ordinal}", type = "dynamicToolCall" }
                    }
                });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-parallel", turn = new { id = "turn-parallel", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", DynamicTools: [new("function", "lookup", "lookup", schema)]),
            async (call, _) =>
            {
                maximumActive = Math.Max(maximumActive, Interlocked.Increment(ref active));
                try
                {
                    // Both requests are queued before the first result. Give a concurrent
                    // dispatcher the opportunity to start the second one.
                    await bothQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(TimeSpan.FromMilliseconds(100));
                    handled.Add(call.CallId);
                    return new CodexAppServerProtocol.DynamicToolCallResponse(
                        [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText(call.CallId)], true);
                }
                finally { Interlocked.Decrement(ref active); }
            },
            TimeSpan.FromSeconds(5));

        Assert.Equal(["call-1", "call-2"], handled);
        Assert.Equal(1, maximumActive);
        Assert.Equal("completed", result.Status);
    }

    [Theory]
    [InlineData("interrupted", false, false)]
    [InlineData("interrupted", true, false)]
    [InlineData("completed", false, false)]
    [InlineData("completed", true, false)]
    [InlineData("completed", false, true)]
    [InlineData("completed", true, true)]
    public async Task RuntimeSettlesContextCheckpointAndRejectsQueuedSideEffects(
        string terminalStatus, bool queueAfterTerminal, bool rejectInterrupt)
    {
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-checkpoint" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-checkpoint", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", item = new { id = "before", type = "agentMessage", text = "checkpoint explanation" } } });
            await process.WriteServerMessageAsync(new { id = "compact", method = "item/tool/call", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", callId = "compact-call", tool = "context_compact", arguments = new { } } });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal("compact", response.RootElement.GetProperty("id").GetString());
            var toolResult = response.RootElement.GetProperty("result");
            Assert.True(toolResult.GetProperty("success").GetBoolean());
            Assert.Equal(2, toolResult.EnumerateObject().Count()); // Internal checkpoint flag is not wire protocol.
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            Assert.Equal("turn-checkpoint", interrupt.RootElement.GetProperty("params").GetProperty("turnId").GetString());
            await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", itemId = "obsolete", delta = "obsolete prose" } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", item = new { id = "obsolete", type = "agentMessage", text = "obsolete prose" } } });
            var queued = new { id = "queued", method = "item/tool/call", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", callId = "side-effect", tool = "exec", arguments = new { } } };
            if (!queueAfterTerminal) await process.WriteServerMessageAsync(queued);
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-checkpoint", turn = new { id = "turn-checkpoint", status = terminalStatus, items = Array.Empty<object>() } } });
            if (queueAfterTerminal) await process.WriteServerMessageAsync(queued);
            // Release the interrupt only once the race is deterministically queued.
            if (rejectInterrupt)
                await process.WriteServerMessageAsync(new { id = interrupt.RootElement.GetProperty("id").GetInt64(), error = new { code = -32000, message = "The turn is no longer active." } });
            else await ReplyAsync(process, interrupt, new { });
            using var denied = await process.ReadClientMessageAsync();
            Assert.Equal("queued", denied.RootElement.GetProperty("id").GetString());
            Assert.True(denied.RootElement.TryGetProperty("error", out _));
            rejected.SetResult();
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var invocations = 0;
        var streamed = new List<string>();
        var result = await runtime.ExecuteOrderedAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"),
            (call, preceding, _) =>
            {
                invocations++;
                Assert.Equal("context_compact", call.Tool);
                Assert.Equal("checkpoint explanation", Assert.Single(preceding).Text);
                return Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                    [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("pending")], true,
                    ContextCheckpointRequested: true));
            },
            TimeSpan.FromSeconds(5),
            onContentDelta: delta => { streamed.Add(delta); return ValueTask.CompletedTask; });
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.ContextCheckpoint);
        Assert.Equal("completed", result.Status);
        Assert.Equal(1, invocations);
        Assert.Empty(streamed);
        Assert.Empty(result.AssistantText);
        Assert.Empty(result.ReasoningText);
        Assert.Empty(result.OrderedOutput!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrCancelledCheckpointNeverReturnsSuccessAndRetiresConnection(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-checkpoint" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-checkpoint", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { id = "compact", method = "item/tool/call", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", callId = "compact-call", tool = "context_compact", arguments = new { } } });
            using var response = await process.ReadClientMessageAsync();
            Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, interrupt, new { });
            if (cancel) cancellation.Cancel();
            else await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-checkpoint", turn = new { id = "turn-checkpoint", status = "failed", error = new { message = "checkpoint failure" }, items = Array.Empty<object>() } } });
            using var cleanupInterrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", cleanupInterrupt.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, cleanupInterrupt, new { });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var pending = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"),
            (_, _) => Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("pending")], true,
                ContextCheckpointRequested: true)),
            TimeSpan.FromSeconds(5), cancellationToken: cancellation.Token);

        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else Assert.Equal("checkpoint failure",
            (await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => pending)).Message);
        Assert.True(factory.Process!.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextCheckpointDeadlineIsNotExtendedByObsoleteOutput(bool rejectInterrupt) => await WithDoublingExecutionTimeoutAsync(
        TimeSpan.FromSeconds(1), async timeout =>
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-checkpoint" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-checkpoint", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { id = "compact", method = "item/tool/call", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", callId = "compact-call", tool = "context_compact", arguments = new { } } });
            using var response = await process.ReadClientMessageAsync();
            using var interrupt = await process.ReadClientMessageAsync();
            if (rejectInterrupt)
                await process.WriteServerMessageAsync(new { id = interrupt.RootElement.GetProperty("id").GetInt64(), error = new { code = -32000, message = "Interrupt rejected." } });
            else await ReplyAsync(process, interrupt, new { });
            using var stopOutput = new CancellationTokenSource();
            async Task EmitObsoleteOutputAsync()
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), stopOutput.Token);
                    await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-checkpoint", turnId = "turn-checkpoint", itemId = "obsolete", delta = "still generating" } });
                }
            }
            var output = EmitObsoleteOutputAsync();
            try
            {
                using var cleanup = await process.ReadClientMessageAsync();
                Assert.Equal("turn/interrupt", cleanup.RootElement.GetProperty("method").GetString());
                await ReplyAsync(process, cleanup, new { });
            }
            finally
            {
                await stopOutput.CancelAsync();
                try { await output; }
                catch (OperationCanceledException) when (stopOutput.IsCancellationRequested) { }
            }
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var pending = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"),
            (_, _) => Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("pending")], true,
                ContextCheckpointRequested: true)),
            timeout);

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(timeout + TimeSpan.FromSeconds(10)));
        if (IsExecutionSetupTimeout(failure)) return false;
        Assert.Contains("context checkpoint", failure.Message);
        if (rejectInterrupt) Assert.IsType<CodexAppServerRemoteException>(failure.InnerException);
        Assert.True(factory.Process!.Disposed);
        return true;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeOffersGuidanceOnlyOnceNoStartedToolItemIsOutstanding(bool matchingInvocationIds)
    {
        var offeredAfterCalls = new List<int>();
        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var itemsCompleted = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-overlap" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-overlap", status = "inProgress", items = Array.Empty<object>() } });
            foreach (var ordinal in new[] { 1, 1, 2 })
                await process.WriteServerMessageAsync(new
                {
                    method = "item/started",
                    @params = new
                    {
                        threadId = "thread-overlap",
                        turnId = "turn-overlap",
                        item = new { id = ItemId(ordinal), type = "dynamicToolCall" }
                    }
                });
            for (var ordinal = 1; ordinal <= 2; ordinal++)
            {
                await process.WriteServerMessageAsync(new
                {
                    id = $"request-{ordinal}",
                    method = "item/tool/call",
                    @params = new
                    {
                        threadId = "thread-overlap",
                        turnId = "turn-overlap",
                        callId = $"call-{ordinal}",
                        tool = "lookup",
                        arguments = new { }
                    }
                });
                using var response = await process.ReadClientMessageAsync();
                Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
                // The other started item is still outstanding here, so nothing may be offered in this quiet moment. An
                // item the invocation ID does not name stays outstanding until its own completion.
                if (ordinal == 1 || !matchingInvocationIds) await Task.Delay(100);
                if (ordinal == 2) Volatile.Write(ref itemsCompleted, 1);
                await process.WriteServerMessageAsync(new
                {
                    method = "item/completed",
                    @params = new
                    {
                        threadId = "thread-overlap",
                        turnId = "turn-overlap",
                        item = new { id = ItemId(ordinal), type = "dynamicToolCall" }
                    }
                });
            }
            await offered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "thread-overlap",
                    turnId = "turn-overlap",
                    item = new { id = "answer", type = "agentMessage", text = "done" }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new { threadId = "thread-overlap", turn = new { id = "turn-overlap", status = "completed", items = Array.Empty<object>() } }
            });
            await process.ServerLifetime;

            string ItemId(int ordinal) => matchingInvocationIds ? $"call-{ordinal}" : $"item-{ordinal}";
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", Guidance: new(
                (_, _) => Task.CompletedTask,
                _ =>
                {
                    offeredAfterCalls.Add(callCount);
                    if (!matchingInvocationIds) Assert.Equal(1, Volatile.Read(ref itemsCompleted));
                    offered.TrySetResult();
                    return Task.FromResult<GuidanceOffer?>(null);
                },
                _ => Task.CompletedTask)),
            (_, _) =>
            {
                callCount++;
                return Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                    [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("ok")], true));
            }, TimeSpan.FromSeconds(5));
        Assert.Equal(2, callCount);
        Assert.NotEmpty(offeredAfterCalls);
        Assert.All(offeredAfterCalls, calls => Assert.Equal(2, calls));
    }

    [Fact]
    public async Task RuntimeBoundsOutstandingStartedToolItems()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-item-bound" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-item-bound", status = "inProgress", items = Array.Empty<object>() } });
            for (var index = 0; index <= CodexAppServerRuntime.MaxComposingToolItems; index++)
                await process.WriteServerMessageAsync(new
                {
                    method = "item/started",
                    @params = new
                    {
                        threadId = "thread-item-bound",
                        turnId = "turn-item-bound",
                        item = new { id = $"item-{index}", type = "dynamicToolCall" }
                    }
                });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
                new CodexAppServerExecution("hello"), timeout: TimeSpan.FromSeconds(5)));
        Assert.Contains("outstanding dynamic-tool item limit", failure.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimePreservesOrderedOutputAcrossSequentialDynamicToolBoundaries(bool acknowledgeOutput)
    {
        IReadOnlyList<CodexAppServerOutputItem>? precedingOutput = null;
        var acknowledged = new List<IReadOnlyList<CodexAppServerOutputItem>>();
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-ordered" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-ordered", status = "inProgress", items = Array.Empty<object>() }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/agentMessage/delta",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    itemId = "message-before",
                    delta = "be"
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/reasoning/textDelta",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    itemId = "reasoning-before",
                    delta = "think"
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/agentMessage/delta",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    itemId = "message-before",
                    delta = "fore"
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    item = new { id = "message-before", type = "agentMessage", text = "before" }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "item/started",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    item = new { id = "call-ordered", type = "dynamicToolCall" }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                id = "request-ordered",
                method = "item/tool/call",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    callId = "call-ordered",
                    tool = "lookup",
                    arguments = new { q = "x" }
                }
            });
            using var response = await process.ReadClientMessageAsync();
            Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "thread-ordered",
                    turnId = "turn-ordered",
                    item = new { id = "message-after", type = "agentMessage", text = "after" }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "thread-ordered",
                    turn = new { id = "turn-ordered", status = "completed", items = Array.Empty<object>() }
                }
            });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteOrderedAsync(
            CodexAppServerLaunchOptions.Default,
            ClientInfo,
            new CodexAppServerExecution("hello", OutputCompletedCallback: acknowledgeOutput
                ? (output, _) =>
                {
                    acknowledged.Add(output);
                    return Task.CompletedTask;
                }
        : null),
            (call, output, _) =>
            {
                Assert.Equal("call-ordered", call.CallId);
                precedingOutput = output;
                return Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                    [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("ok")], true));
            },
            TimeSpan.FromSeconds(5));

        Assert.Collection(
            acknowledgeOutput ? acknowledged[0] : precedingOutput!,
            item => { Assert.False(item.Reasoning); Assert.Equal("before", item.Text); },
            item => { Assert.True(item.Reasoning); Assert.Equal("think", item.Text); });
        var terminal = Assert.Single(acknowledgeOutput ? acknowledged[1] : result.OrderedOutput!);
        Assert.False(terminal.Reasoning);
        Assert.Equal("after", terminal.Text);
        if (acknowledgeOutput)
        {
            Assert.Empty(precedingOutput!);
            Assert.Empty(result.OrderedOutput!);
        }
        Assert.Equal("before\nafter", result.AssistantText);
        Assert.Equal("think", result.ReasoningText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeRetainsEveryCompletedAgentMessageItem(bool acknowledgeOutput)
    {
        var acknowledged = new List<CodexAppServerOutputItem>();
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-multiple-messages" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-multiple-messages", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-multiple-messages", turnId = "turn-multiple-messages", item = new { id = "message-1", type = "agentMessage", text = "first" } } });
            await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-multiple-messages", turnId = "turn-multiple-messages", itemId = "message-2", delta = "sec" } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-multiple-messages", turnId = "turn-multiple-messages", item = new { id = "message-2", type = "agentMessage", text = "second" } } });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-multiple-messages", turn = new { id = "turn-multiple-messages", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello",
                OutputCompletedCallback: acknowledgeOutput ? (output, _) =>
                {
                    acknowledged.AddRange(output);
                    return Task.CompletedTask;
                }
        : null),
            timeout: TimeSpan.FromSeconds(5));

        Assert.Equal("first\nsecond", result.AssistantText);
        Assert.Equal(acknowledgeOutput ? 0 : 2, result.OrderedOutput!.Count);
        Assert.Equal(acknowledgeOutput ? new[] { "first", "second" } : [],
            acknowledged.Select(item => item.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeKeepsAnAsyncMessageThatCompletesWhileAnotherMessageStreams(bool streamedBefore)
    {
        var acknowledged = new List<string[]>();
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-async" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-async", status = "inProgress", items = Array.Empty<object>() } });
            Task Send(string method, object item) => process.WriteServerMessageAsync(new { method, @params = new { threadId = "thread-async", turnId = "turn-async", item } });
            Task Delta(string delta) => process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-async", turnId = "turn-async", itemId = "message", delta } });
            async Task SendAsyncMessage(string id)
            {
                var item = new { id, type = "agentMessage", phase = "final_answer", delivery = "async", text = id };
                await Send("item/started", item);
                await Send("item/completed", item);
            }
            await SendAsyncMessage("async-1");
            await Delta(streamedBefore ? "str" : "");
            await SendAsyncMessage("async-2");
            await SendAsyncMessage("async-3");
            await Delta("eamed");
            await Send("item/completed", new { id = "message", type = "agentMessage", text = "streamed" });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-async", turn = new { id = "turn-async", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello",
                OutputCompletedCallback: (output, _) =>
                {
                    acknowledged.Add([.. output.Select(item => item.Text)]);
                    return Task.CompletedTask;
                }),
            timeout: TimeSpan.FromSeconds(5));

        Assert.Equal("async-1\nasync-2\nasync-3\nstreamed", result.AssistantText);
        Assert.Collection(acknowledged,
            first => Assert.Equal(["async-1"], first),
            second => Assert.Equal(["async-2", "async-3", "streamed"], second));
        Assert.Empty(result.OrderedOutput!);
    }

    // An agent message without text is not saved as a message, as at a turn's end: the database refuses an empty one,
    // which would fail the run.
    [Fact]
    public async Task RuntimeAcknowledgesNoBlankAgentMessage()
    {
        var acknowledged = new List<CodexAppServerOutputItem>();
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-blank" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-blank", status = "inProgress", items = Array.Empty<object>() } });
            foreach (var text in new[] { "", "answer" })
                await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-blank", turnId = "turn-blank", item = new { id = "message-" + text, type = "agentMessage", text } } });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-blank", turn = new { id = "turn-blank", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", OutputCompletedCallback: (output, _) => { acknowledged.AddRange(output); return Task.CompletedTask; }),
            timeout: TimeSpan.FromSeconds(5));

        Assert.Equal("answer", Assert.Single(acknowledged).Text);
        Assert.Empty(result.OrderedOutput!);
    }

    [Fact]
    public async Task RuntimeRetainsCompletedOutputWhenDurableAcknowledgementFails()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-output-ack" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-output-ack", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/started", @params = new { threadId = "thread-output-ack", turnId = "turn-output-ack", item = new { id = "call-interrupted", type = "dynamicToolCall" } } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-output-ack", turnId = "turn-output-ack", item = new { id = "message-1", type = "agentMessage", text = "must survive" } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var failure = await Assert.ThrowsAsync<CodexAppServerPartialFailureException>(() =>
            runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
                new CodexAppServerExecution("hello", OutputCompletedCallback: (_, _) =>
                    throw new InvalidOperationException("durable acknowledgement failed")),
                timeout: TimeSpan.FromSeconds(5)));

        Assert.Equal("must survive", failure.PartialTurn.Content);
        Assert.Equal("durable acknowledgement failed", failure.InnerException!.Message);
    }

    [Fact]
    public async Task RuntimeRejectsCompletedAgentMessageForDifferentStreamedItem()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-message-mismatch" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-message-mismatch", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-message-mismatch", turnId = "turn-message-mismatch", itemId = "message-1", delta = "partial" } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-message-mismatch", turnId = "turn-message-mismatch", item = new { id = "message-2", type = "agentMessage", text = "completed" } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAsync<CodexAppServerPartialProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            timeout: TimeSpan.FromSeconds(5)));

        Assert.Equal("Codex app-server completed assistant ID did not match the request.", error.Message);
        Assert.Equal("partial", error.PartialTurn.Content);
    }

    [Fact]
    public async Task RuntimeFailsClosedOnUnknownActionableRequest()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-unknown" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-unknown", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { id = 9, method = "future/action", @params = new { } });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal(-32601, response.RootElement.GetProperty("error").GetProperty("code").GetInt64());
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"), timeout: TimeSpan.FromSeconds(5)));
        Assert.Contains("unknown actionable", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeCancellationInterruptsAndCleansUp()
    {
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-cancel" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-cancel", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/reasoning/textDelta", @params = new { threadId = "thread-cancel", turnId = "turn-cancel", itemId = "reasoning-1", delta = "think" } });
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            Assert.Equal("turn-cancel", interrupt.RootElement.GetProperty("params").GetProperty("turnId").GetString());
            await ReplyAsync(process, interrupt, new { });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-cancel", turn = new { id = "turn-cancel", status = "interrupted", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        using var cancellation = new CancellationTokenSource();
        var pending = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"), timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellation.Token,
            onReasoningDelta: _ => { working.TrySetResult(); return ValueTask.CompletedTask; });
        await working.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(new NativeKeptTurn("thread-cancel", "turn-cancel", 0), Assert.IsAssignableFrom<IHarnessProviderStreamFailure>(stopped).PartialTurn.Kept);
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    // The person saw the reply that a Stop cut. Codex drops it, so its thread is given it once the turn has ended there.
    // A turn whose end Codex does not confirm leaves no thread to go on in.
    [Theory]
    [InlineData("interrupted")]
    [InlineData("finished")]
    [InlineData("refused")]
    public async Task AStoppedReplyStaysInItsThread(string end)
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? injected = null;
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-stop" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-stop", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/started", @params = new { threadId = "thread-stop", turnId = "turn-stop", item = new { id = "reply", type = "agentMessage", text = "" } } });
            await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-stop", turnId = "turn-stop", itemId = "reply", delta = "The first half" } });
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            if (end == "refused")
                await process.WriteServerMessageAsync(new { id = interrupt.RootElement.GetProperty("id").GetInt64(), error = new { code = -32600, message = "no active turn" } });
            else
            {
                await ReplyAsync(process, interrupt, new { });
                if (end == "finished")
                    await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "thread-stop", turnId = "turn-stop", item = new { id = "reply", type = "agentMessage", text = "The first half and the rest." } } });
                await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-stop", turn = new { id = "turn-stop", status = end == "finished" ? "completed" : "interrupted", items = Array.Empty<object>() } } });
                if (end == "interrupted")
                {
                    using var inject = await process.ReadClientMessageAsync();
                    Assert.Equal("thread/inject_items", inject.RootElement.GetProperty("method").GetString());
                    injected = Assert.Single(inject.RootElement.GetProperty("params").GetProperty("items").EnumerateArray()).GetRawText();
                    await ReplyAsync(process, inject, new { });
                }
            }
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        using var cancellation = new CancellationTokenSource();
        var pending = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            onContentDelta: _ => { writing.TrySetResult(); return ValueTask.CompletedTask; }, timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellation.Token);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        var partial = Assert.IsAssignableFrom<IHarnessProviderStreamFailure>(await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending)).PartialTurn;
        Assert.Equal(end == "finished" ? "The first half and the rest." : "The first half", partial.Content);
        Assert.Equal(end == "refused" ? null : new NativeKeptTurn("thread-stop", "turn-stop", 0), partial.Kept);
        if (end == "interrupted") Assert.Contains("\"The first half\"", injected, StringComparison.Ordinal);
        else Assert.Null(injected);
    }

    [Fact]
    public async Task RuntimeSteersTheExactActiveTurnThroughTheProviderNeutralLane()
    {
        var turnStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-steer" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new
                {
                    id = "turn-steer",
                    status = "inProgress",
                    items = Array.Empty<object>()
                }
            });
            turnStarted.SetResult();
            using var steer = await process.ReadClientMessageAsync();
            Assert.Equal("turn/steer",
                steer.RootElement.GetProperty("method").GetString());
            var parameters = steer.RootElement.GetProperty("params");
            Assert.Equal("thread-steer", parameters.GetProperty("threadId").GetString());
            Assert.Equal("turn-steer",
                parameters.GetProperty("expectedTurnId").GetString());
            Assert.Equal("replacement instruction", parameters.GetProperty("input")[0]
                .GetProperty("text").GetString());
            await ReplyAsync(process, steer, new { turnId = "turn-steer" });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "thread-steer",
                    turn = new
                    {
                        id = "turn-steer",
                        status = "completed",
                        items = Array.Empty<object>()
                    }
                }
            });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var coordinator = new RunSteeringCoordinator();
        var runId = Guid.NewGuid();
        using var steering = coordinator.Register(runId);
        var pending = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", Steering: steering),
            timeout: TimeSpan.FromSeconds(5));
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.SteerAsync(
            runId, "runtime-steer", "replacement instruction");

        var result = await pending;

        Assert.Equal("completed", result.Status);
        coordinator.Complete(runId);
        await runtime.DisposeAsync();
    }

    [Fact]
    public async Task RuntimeInterruptsPromptlyWhenNativeSteeringIsRejected()
    {
        var turnStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start,
                new { thread = new { id = "thread-steer-fail" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new
                {
                    id = "turn-steer-fail",
                    status = "inProgress",
                    items = Array.Empty<object>()
                }
            });
            turnStarted.SetResult();
            using var steer = await process.ReadClientMessageAsync();
            Assert.Equal("turn/steer",
                steer.RootElement.GetProperty("method").GetString());
            await process.WriteServerMessageAsync(new
            {
                id = steer.RootElement.GetProperty("id").GetInt64(),
                error = new { code = -1, message = "steering rejected" }
            });
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt",
                interrupt.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, interrupt, new { });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var coordinator = new RunSteeringCoordinator();
        var runId = Guid.NewGuid();
        using var steering = coordinator.Register(runId);
        var pending = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello", Steering: steering),
            timeout: TimeSpan.FromSeconds(5));
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await coordinator.TrySteerAsync(
            runId, "runtime-steer-fail", "replacement instruction"));

        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => pending);

        coordinator.Complete(runId);
        await runtime.DisposeAsync();
        Assert.True(factory.Process!.Disposed);
    }

    [Fact]
    public async Task RuntimeFailsClosedOnInterruptedTerminal()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-interrupted" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-interrupted", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-interrupted", turn = new { id = "turn-interrupted", status = "interrupted", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"), timeout: TimeSpan.FromSeconds(5)));
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    // An execution's timeout is the provider's one request timeout: it bounds every step of the execution
    // (initialize, thread/start, default reasoning discovery, turn/start, tool responses), not only the window a test
    // is about. With a short timeout under test, a loaded host can expire it on one of those first. That attempt shows
    // nothing about the window, so it is repeated with twice the timeout until the window itself is reached and
    // asserted. A test of discovery itself passes includeDiscovery: false.
    internal static bool IsExecutionSetupTimeout(Exception exception, bool includeDiscovery = true) => exception is TimeoutException
        && (System.Text.RegularExpressions.Regex.IsMatch(exception.Message,
                "^Codex app-server (request|notification) '(initialize|initialized|thread/start|turn/start)' exceeded")
            || exception.Message.StartsWith("Codex app-server server-request result response exceeded", StringComparison.Ordinal)
            || includeDiscovery && (exception.Message.StartsWith("Codex default reasoning discovery exceeded", StringComparison.Ordinal)
                || System.Text.RegularExpressions.Regex.IsMatch(exception.Message, "^Codex app-server request '(config/read|model/list)' exceeded")));

    internal static async Task WithDoublingExecutionTimeoutAsync(TimeSpan first, Func<TimeSpan, Task<bool>> attempt)
    {
        for (var timeout = first; ; timeout *= 2)
        {
            if (await attempt(timeout)) return;
            Assert.True(timeout < TimeSpan.FromSeconds(10), "the execution never got past its setup requests");
        }
    }

    [Fact]
    public async Task RuntimeTimeoutInterruptsAndCleansUp() => await WithDoublingExecutionTimeoutAsync(
        TimeSpan.FromMilliseconds(100), async timeout =>
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-timeout" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-timeout", status = "inProgress", items = Array.Empty<object>() } });
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, interrupt, new { });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var timedOut = await Assert.ThrowsAsync<TimeoutException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"), timeout: timeout));
        if (IsExecutionSetupTimeout(timedOut))
        {
            await runtime.DisposeAsync();
            return false;
        }
        Assert.Equal("Codex app-server did not make progress within its configured timeout.", timedOut.Message);
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
        return true;
    });

    [Fact]
    public async Task RuntimeCallerCancellationBoundsCancellationIgnoringDynamicToolAndCleansUp()
    {
        var toolRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverCompletes = new TaskCompletionSource<CodexAppServerProtocol.DynamicToolCallResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-tool-timeout" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-tool-timeout", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new
            {
                id = "request-timeout",
                method = "item/tool/call",
                @params = new
                {
                    threadId = "thread-tool-timeout",
                    turnId = "turn-tool-timeout",
                    callId = "call-timeout",
                    tool = "hang",
                    arguments = new { }
                }
            });
            toolRequested.SetResult();
            // The stopped turn is interrupted before the call it abandoned is answered: an answer first would start one
            // more model request.
            using var interrupt = await process.ReadClientMessageAsync();
            Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, interrupt, new { });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-tool-timeout", turn = new { id = "turn-tool-timeout", status = "interrupted", items = Array.Empty<object>() } } });
            using var abandoned = await process.ReadClientMessageAsync();
            Assert.Equal("request-timeout", abandoned.RootElement.GetProperty("id").GetString());
            Assert.Equal(-32600, abandoned.RootElement.GetProperty("error").GetProperty("code").GetInt64());
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        using var cancellation = new CancellationTokenSource();

        var pending = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"),
            (_, _) => neverCompletes.Task,
            TimeSpan.FromSeconds(5),
            cancellationToken: cancellation.Token);
        await toolRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Measured from the tool call, so setup time under load does not count toward the cancellation bound.
        var stopwatch = Stopwatch.StartNew();
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    [Fact]
    public async Task RuntimeProviderInactivityTimeoutIsPausedDuringHarnessToolExecution() => await WithDoublingExecutionTimeoutAsync(
        TimeSpan.FromMilliseconds(200), async timeout =>
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-slow-tool" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-slow-tool", status = "inProgress", items = Array.Empty<object>() }
            });
            await process.WriteServerMessageAsync(new
            {
                id = "request-slow-tool",
                method = "item/tool/call",
                @params = new
                {
                    threadId = "thread-slow-tool",
                    turnId = "turn-slow-tool",
                    callId = "call-slow-tool",
                    tool = "slow",
                    arguments = new { }
                }
            });
            using var response = await process.ReadClientMessageAsync();
            Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "thread-slow-tool",
                    turnId = "turn-slow-tool",
                    item = new { id = "answer-slow-tool", type = "agentMessage", text = "done" }
                }
            });
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId = "thread-slow-tool",
                    turn = new { id = "turn-slow-tool", status = "completed", items = Array.Empty<object>() }
                }
            });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        CodexAppServerResult result;
        try
        {
            result = await runtime.ExecuteAsync(
                CodexAppServerLaunchOptions.Default,
                ClientInfo,
                new CodexAppServerExecution("hello"),
                async (_, _) =>
                {
                    // Longer than the inactivity timeout: it must not count while Harness runs the tool.
                    await Task.Delay(timeout * 1.75);
                    return new CodexAppServerProtocol.DynamicToolCallResponse(
                        [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("ok")], true);
                },
                timeout: timeout);
        }
        catch (TimeoutException exception) when (IsExecutionSetupTimeout(exception))
        {
            await runtime.DisposeAsync();
            return false;
        }

        Assert.Equal("done", result.AssistantText);
        await runtime.DisposeAsync();
        return true;
    });

    [Fact]
    public async Task RuntimeFailsClosedOnMalformedDynamicToolRequest()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-malformed" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-malformed", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { id = 7, method = "item/tool/call", @params = new { threadId = "thread-malformed", turnId = "turn-malformed", tool = "lookup", arguments = new { } } });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal(7, response.RootElement.GetProperty("id").GetInt64());
            Assert.Equal(-32602, response.RootElement.GetProperty("error").GetProperty("code").GetInt64());
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"), (_, _) => throw new InvalidOperationException("must not run"),
            TimeSpan.FromSeconds(5)));
        Assert.Contains("tool call ID", error.Message, StringComparison.Ordinal);
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    [Fact]
    public async Task RuntimeRejectsDynamicToolIdentifiersThatCannotBePersisted()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-invalid-tool-id" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new
                {
                    id = "turn-invalid-tool-id",
                    status = "inProgress",
                    items = Array.Empty<object>()
                }
            });
            await process.WriteServerMessageAsync(new
            {
                id = 8,
                method = "item/tool/call",
                @params = new
                {
                    threadId = "thread-invalid-tool-id",
                    turnId = "turn-invalid-tool-id",
                    callId = " padded ",
                    @namespace = (string?)null,
                    tool = "lookup",
                    arguments = new { }
                }
            });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal(-32602, response.RootElement.GetProperty("error").GetProperty("code").GetInt64());
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default,
            ClientInfo,
            new CodexAppServerExecution("hello"),
            (_, _) => throw new InvalidOperationException("must not run"),
            TimeSpan.FromSeconds(5)));

        Assert.Contains("tool call ID", error.Message, StringComparison.Ordinal);
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    [Fact]
    public void RuntimeContentLimitsUseExactIncrementalUtf8AccountingAndRejectOverflow()
    {
        var content = new System.Text.StringBuilder();
        var bytes = CodexAppServerRuntime.AppendBoundedContent(content, "é", 0, 3, "assistant");
        bytes = CodexAppServerRuntime.AppendBoundedContent(content, "a", bytes, 3, "assistant");

        Assert.Equal(3, bytes);
        Assert.Equal("éa", content.ToString());
        var error = Assert.Throws<CodexAppServerProtocolException>(() =>
            CodexAppServerRuntime.AppendBoundedContent(content, "b", bytes, 3, "assistant"));
        Assert.Contains("3-byte UTF-8 limit", error.Message, StringComparison.Ordinal);
        Assert.Equal("éa", content.ToString());
    }

    [Fact]
    public void RuntimeCompletedItemReplacementIsValidatedBeforeMutation()
    {
        var content = new System.Text.StringBuilder("kept");

        var error = Assert.Throws<CodexAppServerProtocolException>(() =>
            CodexAppServerRuntime.ReplaceBoundedSuffix(content, 0, 0, "éé", 3, "assistant"));

        Assert.Contains("3-byte UTF-8 limit", error.Message, StringComparison.Ordinal);
        Assert.Equal("kept", content.ToString());
    }

    [Fact]
    public async Task RuntimeBoundsAssistantAndReasoningStreamsAtTheirProductionLimits()
    {
        const int chunkBytes = 512 * 1_024;
        var assistantChunk = new string('a', chunkBytes);
        var reasoningChunk = new string('r', chunkBytes);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-content-limits" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-content-limits", status = "inProgress", items = Array.Empty<object>() } });
            for (var offset = 0; offset < RunWorker.MaxAssistantContentBytes; offset += chunkBytes)
                await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-content-limits", turnId = "turn-content-limits", itemId = "assistant", delta = assistantChunk } });
            for (var offset = 0; offset < RunWorker.MaxReasoningContentBytes; offset += chunkBytes)
                await process.WriteServerMessageAsync(new { method = "item/reasoning/textDelta", @params = new { threadId = "thread-content-limits", turnId = "turn-content-limits", itemId = "reasoning", delta = reasoningChunk } });
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-content-limits", turn = new { id = "turn-content-limits", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            timeout: TimeSpan.FromSeconds(5));

        Assert.Equal(RunWorker.MaxAssistantContentBytes, System.Text.Encoding.UTF8.GetByteCount(result.AssistantText));
        Assert.Equal(RunWorker.MaxReasoningContentBytes, System.Text.Encoding.UTF8.GetByteCount(result.ReasoningText));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("text", "decoded text limit")]
    [InlineData("metadata", "metadata exceeded")]
    [InlineData("other-kind", "non-image message")]
    public async Task LargeAssistantCompletionUsesItsDecodedTextLimit(string? invalid, string? expectedError)
    {
        var contentLength = invalid switch
        {
            "text" => HarnessProviderLimits.MaxAssistantContentBytes + 1,
            "metadata" => HarnessProviderLimits.MaxAssistantContentBytes / 2,
            _ => HarnessProviderLimits.MaxAssistantContentBytes
        };
        var content = new string('\u0001', contentLength);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-content-frame" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-content-frame", status = "inProgress" } });
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "thread-content-frame",
                    turnId = "turn-content-frame",
                    item = new
                    {
                        id = "assistant",
                        type = invalid == "other-kind" ? "other" : "agentMessage",
                        text = content,
                        phase = invalid == "metadata" ? new string('x', CodexAppServerClient.MaxMessageBytes) : "final_answer"
                    }
                }
            });
            if (invalid is null)
                await process.WriteServerMessageAsync(new
                {
                    method = "turn/completed",
                    @params = new
                    {
                        threadId = "thread-content-frame",
                        turn = new
                        {
                            id = "turn-content-frame",
                            status = "completed",
                            itemsView = "summary",
                            items = new[] { new { id = "assistant", type = "agentMessage", text = content } }
                        }
                    }
                });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var execution = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            timeout: TimeSpan.FromSeconds(10));
        if (expectedError is null)
        {
            var result = await execution;
            Assert.Equal(content, result.AssistantText);
        }
        else
        {
            var failure = await Assert.ThrowsAnyAsync<CodexAppServerProtocolException>(() => execution);
            Assert.Contains(expectedError, failure.Message);
        }
    }

    [Theory]
    [InlineData("item/agentMessage/delta", "assistant")]
    [InlineData("item/reasoning/textDelta", "reasoning")]
    public async Task RuntimeFailsClosedWhenProducedContentExceedsLimit(string method, string label)
    {
        var maxBytes = label == "assistant"
            ? RunWorker.MaxAssistantContentBytes
            : RunWorker.MaxReasoningContentBytes;
        const int chunkBytes = 512 * 1_024;
        var chunk = new string('x', chunkBytes);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-overflow" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-overflow", status = "inProgress", items = Array.Empty<object>() } });
            for (var offset = 0; offset < maxBytes; offset += chunkBytes)
                await process.WriteServerMessageAsync(new { method, @params = new { threadId = "thread-overflow", turnId = "turn-overflow", itemId = "item-overflow", delta = chunk } });
            await process.WriteServerMessageAsync(new { method, @params = new { threadId = "thread-overflow", turnId = "turn-overflow", itemId = "item-overflow", delta = "x" } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAsync<CodexAppServerPartialProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            timeout: TimeSpan.FromSeconds(5)));

        Assert.Contains($"{label} content exceeded", error.Message, StringComparison.Ordinal);
        var partial = label == "assistant"
            ? error.PartialTurn.Content
            : error.PartialTurn.ReasoningContent;
        Assert.NotNull(partial);
        Assert.Equal(maxBytes, System.Text.Encoding.UTF8.GetByteCount(partial));
    }

    [Fact]
    public void ABoundedRemoteErrorKeepsWholeCharacters()
    {
        for (var padding = 940; padding < 945; padding++)
            Assert.True(TextBounds.IsPersistable(new CodexAppServerRemoteException(-32000,
                new string('x', padding) + string.Concat(Enumerable.Repeat("😀", 40))).Message));
    }

    // The content's byte limits bound a turn. How many deltas carry it does not: a long answer is tens of thousands.
    [Fact]
    public async Task RuntimeCompletesATurnOfManySmallDeltas()
    {
        const int deltas = 12_000;
        // A model writes slower than the runtime reads. The test server must too, or it fills the bounded notification queue.
        using var unread = new SemaphoreSlim(32);
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-long" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-long", status = "inProgress", items = Array.Empty<object>() } });
            for (var index = 0; index < deltas; index++)
            {
                await unread.WaitAsync();
                await process.WriteServerMessageAsync(new { method = "item/agentMessage/delta", @params = new { threadId = "thread-long", turnId = "turn-long", itemId = "answer", delta = "word" } });
            }
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-long", turn = new { id = "turn-long", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var result = await runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            timeout: TimeSpan.FromSeconds(30), onContentDelta: _ => { unread.Release(); return ValueTask.CompletedTask; });

        Assert.Equal(deltas * "word".Length, result.AssistantText.Length);
    }

    [Fact]
    public async Task RuntimeRejectsActionableRequestQueuedWithTerminalWithoutExecutingHandler()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-race" } });
            using var turn = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "thread-race", turn = new { id = "turn-race", status = "completed", items = Array.Empty<object>() } } });
            await process.WriteServerMessageAsync(new { id = "request-race", method = "item/tool/call", @params = new { threadId = "thread-race", turnId = "turn-race", callId = "call-race", tool = "unsafe", arguments = new { } } });
            await ReplyAsync(process, turn, new { turn = new { id = "turn-race", status = "inProgress", items = Array.Empty<object>() } });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal("request-race", response.RootElement.GetProperty("id").GetString());
            Assert.Equal(-32600, response.RootElement.GetProperty("error").GetProperty("code").GetInt64());
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var handlerCalled = false;
        var pending = runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new CodexAppServerExecution("hello"),
            (_, _) =>
            {
                handlerCalled = true;
                throw new InvalidOperationException("must not run");
            }, TimeSpan.FromSeconds(5));

        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => pending);

        Assert.Contains("at or after", error.Message, StringComparison.Ordinal);
        Assert.False(handlerCalled);
    }

    [Fact]
    public async Task RuntimeMultiplexesConcurrentExecutionsAndRoutesEachThreadIndependently()
    {
        var factory = RuntimeFactory(async process =>
        {
            var startedTurns = new HashSet<string>(StringComparer.Ordinal);
            while (startedTurns.Count < 2)
            {
                using var request = await process.ReadClientMessageAsync();
                var method = request.RootElement.GetProperty("method").GetString();
                var parameters = request.RootElement.GetProperty("params");
                if (method == "thread/start")
                {
                    var suffix = parameters.GetProperty("model").GetString() == "model-a" ? "a" : "b";
                    await ReplyAsync(process, request, new { thread = new { id = $"thread-{suffix}" } });
                    continue;
                }

                Assert.Equal("turn/start", method);
                var threadId = parameters.GetProperty("threadId").GetString()!;
                var turnId = threadId.Replace("thread", "turn", StringComparison.Ordinal);
                await ReplyAsync(process, request, new
                {
                    turn = new { id = turnId, status = "inProgress", items = Array.Empty<object>() }
                });
                startedTurns.Add(threadId);
            }

            foreach (var suffix in new[] { "b", "a" })
            {
                await process.WriteServerMessageAsync(new
                {
                    method = "item/completed",
                    @params = new
                    {
                        threadId = $"thread-{suffix}",
                        turnId = $"turn-{suffix}",
                        item = new { id = $"message-{suffix}", type = "agentMessage", text = $"answer-{suffix}" }
                    }
                });
                await process.WriteServerMessageAsync(new
                {
                    method = "turn/completed",
                    @params = new
                    {
                        threadId = $"thread-{suffix}",
                        turn = new { id = $"turn-{suffix}", status = "completed", items = Array.Empty<object>() }
                    }
                });
            }
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var first = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("first", Model: "model-a"), timeout: TimeSpan.FromSeconds(5));
        var second = runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("second", Model: "model-b"), timeout: TimeSpan.FromSeconds(5));

        var results = await Task.WhenAll(first, second);

        Assert.Equal("thread-a", results[0].ThreadId);
        Assert.Equal("answer-a", results[0].AssistantText);
        Assert.Equal("thread-b", results[1].ThreadId);
        Assert.Equal("answer-b", results[1].AssistantText);
        Assert.False(factory.Process!.Disposed);
        await runtime.DisposeAsync();
        Assert.True(factory.Process.Disposed);
    }

    [Fact]
    public async Task RuntimeRejectsDuplicateTerminalNotification()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-duplicate" } });
            using var turn = await process.ReadClientMessageAsync();
            var terminal = new { method = "turn/completed", @params = new { threadId = "thread-duplicate", turn = new { id = "turn-duplicate", status = "completed", items = Array.Empty<object>() } } };
            await process.WriteServerMessageAsync(terminal);
            await process.WriteServerMessageAsync(terminal);
            await ReplyAsync(process, turn, new { turn = new { id = "turn-duplicate", status = "inProgress", items = Array.Empty<object>() } });
            await process.ServerLifetime;
        });
        var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));

        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("hello"), timeout: TimeSpan.FromSeconds(5)));
        Assert.Contains("duplicate", error.Message, StringComparison.Ordinal);
    }

    private static FakeProcessFactory RuntimeFactory(
        Func<FakeProcess, Task> server,
        Action<JsonElement>? inspectInitialize = null,
        bool automaticDefaults = true) =>
        new(async process =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            inspectInitialize?.Invoke(initialize.RootElement);
            await ReplyAsync(process, initialize, new
            {
                userAgent = "codex-test",
                platformFamily = "unix",
                platformOs = "linux",
                codexHome = "/tmp/codex-home"
            });
            using var initialized = await process.ReadClientMessageAsync();
            Assert.Equal("initialized", initialized.RootElement.GetProperty("method").GetString());
            using var account = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", account.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, account, new
            {
                account = new { type = "chatgpt", email = "operator@example.test", planType = "plus" },
                requiresOpenaiAuth = true
            });
            process.AutomaticDefaults = automaticDefaults;
            await server(process);
        });

    private static void AssertIsolatedThreadConfig(JsonElement parameters)
    {
        var config = parameters.GetProperty("config");
        var falseKeys = new[]
        {
            "agents.enabled",
            "features.apps",
            "features.browser_use",
            "features.browser_use_external",
            "features.browser_use_full_cdp_access",
            "features.computer_use",
            "features.default_mode_request_user_input",
            "features.deferred_executor",
            "features.goals",
            "features.image_generation",
            "features.in_app_browser",
            "features.multi_agent_v2",
            "features.plugins",
            "features.remote_plugin",
            "features.request_permissions_tool",
            "features.shell_tool",
            "features.standalone_web_search",
            "features.tool_suggest",
            "features.unified_exec",
            "features.view_image",
            "tools.experimental_request_user_input.enabled",
            "tools.update_plan.enabled"
        };
        Assert.Equal(falseKeys.Length + 2, config.EnumerateObject().Count());
        Assert.All(falseKeys, key => Assert.False(config.GetProperty(key).GetBoolean()));
        Assert.Equal("disabled", config.GetProperty("web_search").GetString());
        Assert.Equal(0, config.GetProperty("project_doc_max_bytes").GetInt32());
    }

    private static Task ReplyAsync(FakeProcess process, JsonDocument request, object result) =>
        process.WriteServerMessageAsync(new
        {
            id = request.RootElement.GetProperty("id").GetInt64(),
            result = process.WithNativeThreadModel(request, result)
        });

    private sealed record ValueResult(string Value);

    private sealed class HangingProcess : ICodexAppServerProcess
    {
        public bool MayPersistCredentials => false;
        private readonly Stream _neverReading = new NeverCompletingReadStream();
        private readonly TaskCompletionSource _neverExits = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Stream StandardInput { get; } = Stream.Null;
        public Stream StandardOutput => _neverReading;
        public Stream StandardError => _neverReading;
        public bool HasExited => false;
        public int? ExitCode => null;
        internal bool KillCalled { get; private set; }
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _neverExits.Task;
        public void Kill() => KillCalled = true;
        public ValueTask DisposeAsync() => new(_neverExits.Task);
    }

    private sealed class CancellationIgnoringWriteProcess : ICodexAppServerProcess
    {
        public bool MayPersistCredentials => false;
        private readonly CancellationIgnoringWriteStream _input;
        private readonly CancellationAwareReadStream _output = new();
        private readonly TaskCompletionSource<int> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancellationIgnoringWriteProcess()
        {
            _input = new CancellationIgnoringWriteStream(this);
        }

        public Stream StandardInput => _input;
        public Stream StandardOutput => _output;
        public Stream StandardError => _output;
        public bool HasExited => _exit.Task.IsCompleted;
        public int? ExitCode => _exit.Task.IsCompletedSuccessfully ? _exit.Task.Result : null;
        internal TaskCompletionSource WriteStarted => _input.WriteStarted;
        internal Task DisposedTask => _disposed.Task;
        internal bool Disposed { get; private set; }
        internal bool FlushCompleted => _input.FlushCompleted;
        internal Exception? LifecycleFailure => _input.LifecycleFailure;

        internal void ReleaseWrite() => _input.Release();

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            _exit.Task.WaitAsync(cancellationToken);

        public void Kill() => _exit.TrySetResult(-1);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private sealed class CancellationIgnoringWriteStream(CancellationIgnoringWriteProcess owner) : Stream
        {
            private readonly TaskCompletionSource _release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal TaskCompletionSource WriteStarted { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool FlushCompleted { get; private set; }
            internal Exception? LifecycleFailure { get; private set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => FlushCompleted = true;
            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                try
                {
                    if (owner.Disposed)
                        throw new ObjectDisposedException(nameof(CancellationIgnoringWriteProcess));
                    FlushCompleted = true;
                    return Task.CompletedTask;
                }
                catch (Exception exception)
                {
                    LifecycleFailure = exception;
                    return Task.FromException(exception);
                }
            }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                WriteStarted.TrySetResult();
                await _release.Task;
            }
            internal void Release() => _release.TrySetResult();
        }
    }

    private sealed class CancellationAwareReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => 0, cancellationToken, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(ReadAsync(Array.Empty<byte>(), 0, 0, cancellationToken));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NeverCompletingReadStream : Stream
    {
        private readonly TaskCompletionSource<int> _neverReads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _neverReads.Task;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(_neverReads.Task);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingFakeProcessFactory(Func<int, FakeProcess, Task> server) : ICodexAppServerProcessFactory
    {
        private int _startCount;
        private readonly ConcurrentBag<FakeProcess> _processes = [];
        internal int StartCount => Volatile.Read(ref _startCount);
        internal IReadOnlyCollection<FakeProcess> Processes => _processes;
        internal TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
        {
            var ordinal = Interlocked.Increment(ref _startCount);
            var process = new FakeProcess(candidate => server(ordinal, candidate));
            _processes.Add(process);
            if (ordinal == 1) FirstStarted.TrySetResult();
            if (ordinal == 4) FourStarted.TrySetResult();
            return process;
        }
    }

    private sealed class UnsettledFakeProcessFactory(ICodexAppServerProcessFactory inner) : ICodexAppServerProcessFactory
    {
        internal int StartCount { get; private set; }
        internal UnsettledFakeProcess? Process { get; private set; }
        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
        {
            StartCount++;
            return Process = new UnsettledFakeProcess((FakeProcess)inner.Start(options));
        }
    }

    private sealed class AuthenticationFixtureProcessFactory(ICodexAppServerProcessFactory inner) : ICodexAppServerProcessFactory
    {
        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
        {
            var process = inner.Start(options);
            if (process is FakeProcess fake) fake.AuthenticationGracefulClosure = true;
            else if (process is UnsettledFakeProcess unsettled) unsettled.EnableAuthenticationGracefulClosure();
            return process;
        }
    }

    // Independent process oracle: Kill is only a request, and native exit and
    // disposal stay pending until the fixture explicitly releases this writer.
    private sealed class UnsettledFakeProcess(FakeProcess inner) : ICodexAppServerProcess
    {
        public bool MayPersistCredentials => inner.MayPersistCredentials;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Stream StandardInput => inner.StandardInput;
        public Stream StandardOutput => inner.StandardOutput;
        public Stream StandardError => inner.StandardError;
        private readonly TaskCompletionSource<int> _actualExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited => _actualExit.Task.IsCompleted;
        public int? ExitCode => _actualExit.Task.IsCompletedSuccessfully ? _actualExit.Task.Result : null;
        internal bool KillCalled { get; private set; }
        internal bool Disposed => _disposed.Task.IsCompletedSuccessfully;
        internal void EnableAuthenticationGracefulClosure() => inner.AuthenticationGracefulClosure = true;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _actualExit.Task.WaitAsync(cancellationToken);
        public void Kill() => KillCalled = true;
        public async ValueTask DisposeAsync()
        {
            await _release.Task;
            await inner.DisposeAsync();
            _disposed.TrySetResult();
        }
        internal async Task ReleaseAsync()
        {
            inner.Kill();
            _actualExit.TrySetResult(0);
            _release.TrySetResult();
            await _disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class CountingWriteStream(Stream inner) : Stream
    {
        private int _writes;
        internal int Writes => Volatile.Read(ref _writes);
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
        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _writes);
            inner.Write(buffer, offset, count);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writes);
            return inner.WriteAsync(buffer, cancellationToken);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class FakeProcessFactory(Func<FakeProcess, Task> server) : ICodexAppServerProcessFactory
    {
        internal CodexAppServerLaunchOptions? Options { get; private set; }
        internal FakeProcess? Process { get; private set; }

        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
        {
            Options = options;
            Process = new FakeProcess(server);
            return Process;
        }
    }

    private sealed partial class FakeProcess : ICodexAppServerProcess
    {
        public bool MayPersistCredentials => false;
        private readonly Pipe _clientInput = new();
        private readonly Pipe _serverOutput = new();
        private readonly Pipe _serverError = new();
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _serverLifetime = new();
        private readonly StreamReader _clientReader;
        private readonly Task _serverTask;
        internal CodexAccountStatus? AutomaticAccountStatus { get; set; }
        internal int AccountReadCount { get; private set; }
        internal bool AuthenticationGracefulClosure { get; set; }
        private readonly CountingWriteStream _input;
        // Writes the client has begun on stdin (each frame is one write).
        internal int InputWrites => _input.Writes;

        internal FakeProcess(Func<FakeProcess, Task> server)
        {
            StandardInput = _input = new CountingWriteStream(_clientInput.Writer.AsStream());
            StandardOutput = _serverOutput.Reader.AsStream();
            StandardError = _serverError.Reader.AsStream();
            _clientReader = new StreamReader(_clientInput.Reader.AsStream());
            _serverTask = RunServerAsync(server);
        }

        public Stream StandardInput { get; }
        public Stream StandardOutput { get; }
        public Stream StandardError { get; }
        public bool HasExited => _exit.Task.IsCompleted;
        public int? ExitCode => _exit.Task.IsCompletedSuccessfully ? _exit.Task.Result : null;
        internal bool KillCalled { get; private set; }
        internal bool Disposed { get; private set; }
        internal Task ServerLifetime => AuthenticationGracefulClosure
            ? WaitForClientClosureAsync()
            : Task.Delay(Timeout.InfiniteTimeSpan, _serverLifetime.Token);

        private async Task WaitForClientClosureAsync()
        {
            while (await _clientReader.ReadLineAsync(_serverLifetime.Token) is { } line)
            {
                using var message = JsonDocument.Parse(line);
                if (!await ReplyAutomaticDefaultAsync(message))
                    throw new InvalidOperationException("Unexpected native request while the fixture awaited process closure.");
            }
        }

        internal async Task<JsonDocument> ReadClientMessageAsync()
        {
            while (true)
            {
                var line = await _clientReader.ReadLineAsync(_serverLifetime.Token)
                    ?? throw new EndOfStreamException("Client stdin closed.");
                var message = JsonDocument.Parse(line);
                try
                {
                    if (message.RootElement.TryGetProperty("method", out var method)
                        && method.GetString() == "account/read" && AutomaticAccountStatus is { } account)
                    {
                        AccountReadCount++;
                        await ReplyAsync(this, message, new
                        {
                            account = account.Type is null ? null : new
                            {
                                type = account.Type,
                                email = account.Email,
                                planType = account.PlanType,
                                usesCodexManagedCredentials = account.UsesCodexManagedCredentials
                            },
                            requiresOpenaiAuth = account.RequiresOpenaiAuth
                        });
                        message.Dispose();
                        continue;
                    }
                    if (!await ReplyAutomaticDefaultAsync(message)) return message;
                }
                catch
                {
                    message.Dispose();
                    throw;
                }
                message.Dispose();
            }
        }

        internal async Task WriteServerMessageAsync(object message) =>
            await WriteRawServerLineAsync(JsonSerializer.Serialize(message));

        internal async Task WriteRawServerLineAsync(string line)
        {
            try
            {
                await _serverOutput.Writer.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
                await _serverOutput.Writer.FlushAsync();
            }
            // The client may legitimately kill/dispose this process (cancelling the lifetime
            // before completing the pipe) while a scripted server write is still pending.
            catch (InvalidOperationException) when (_serverLifetime.IsCancellationRequested)
            {
                throw new OperationCanceledException(_serverLifetime.Token);
            }
        }

        internal async Task WriteStderrAsync(string value)
        {
            await _serverError.Writer.WriteAsync(System.Text.Encoding.UTF8.GetBytes(value));
            await _serverError.Writer.FlushAsync();
        }

        internal async Task CloseStdoutAsync() => await _serverOutput.Writer.CompleteAsync();

        internal async Task ExitAsync(int exitCode)
        {
            await _serverOutput.Writer.CompleteAsync();
            await _serverError.Writer.CompleteAsync();
            _exit.TrySetResult(exitCode);
        }

        public async Task WaitForExitAsync(CancellationToken cancellationToken) =>
            await _exit.Task.WaitAsync(cancellationToken);

        public void Kill()
        {
            KillCalled = true;
            _serverLifetime.Cancel();
            _exit.TrySetResult(-1);
        }

        public async ValueTask DisposeAsync()
        {
            if (Disposed) return;
            Disposed = true;
            _serverLifetime.Cancel();
            _exit.TrySetResult(-1);
            await _clientInput.Writer.CompleteAsync();
            await _serverOutput.Writer.CompleteAsync();
            await _serverError.Writer.CompleteAsync();
            try { await _serverTask; }
            catch (OperationCanceledException) when (_serverLifetime.IsCancellationRequested) { }
            _clientReader.Dispose();
            _serverLifetime.Dispose();
        }

        private async Task RunServerAsync(Func<FakeProcess, Task> server)
        {
            try
            {
                await server(this);
                if (AuthenticationGracefulClosure) await ExitAsync(0);
            }
            catch (OperationCanceledException) when (_serverLifetime.IsCancellationRequested) { }
            catch (EndOfStreamException) when (AuthenticationGracefulClosure)
            {
                // Native stdio EOF is normal shutdown even when the script
                // awaited the next RPC; no requested RPC result is fabricated.
                await ExitAsync(0);
            }
            catch (Exception exception)
            {
                _exit.TrySetException(exception);
                throw;
            }
        }
    }
}
