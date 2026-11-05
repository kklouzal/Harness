using System.Text.Json;
using Xunit;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Fact]
    public async Task DiagnosticNormalExitDrainsCancellationHonoringLateStderrBeforeReturningFlags()
    {
        var clock = new ManualLoginClock();
        var factory = new DiagnosticLateStderrFactory(DiagnosticFalseAccountFactory());
        var scope = new TestCodexAuthenticationScopeStore();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        try
        {
            var operation = service.RunAsync();
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await factory.Error.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.AdvanceToExpiry();
            await factory.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(operation, Task.Delay(TimeSpan.FromMilliseconds(100)));
            Assert.False(operation.IsCompleted);
            Assert.False(factory.Process!.Disposed);
            Assert.False(factory.Process.KillCalled);
            Assert.False(factory.Error.Cancelled);
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => scope.AcquireInspectionAsync());
            factory.Error.Release();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("settled", result.State);
            Assert.True(result.NormalExitAndAllIoSettled);
            Assert.True(result.SawRefreshFailure);
            Assert.Equal(["expired"], result.RefreshFailureCodes);
            Assert.False(result.StderrTruncated);
            Assert.True(factory.Error.ReachedEof);
            Assert.False(factory.Error.Cancelled);
            Assert.True(factory.Process.Disposed);
            Assert.DoesNotContain("private-late-marker", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        }
        finally { factory.Error.Release(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticNativeStderrReadFailureMarksPartialCaptureAndKeepsQuarantine(bool disposedFailure)
    {
        var clock = new ManualLoginClock();
        var factory = new DiagnosticLateStderrFactory(DiagnosticFalseAccountFactory(), disposedFailure
            ? new ObjectDisposedException("private-stderr-marker") : new IOException("private-stderr-marker"));
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        try
        {
            var operation = service.RunAsync();
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.AdvanceToExpiry();
            await factory.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            factory.Error.Release();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("unavailable", result.State);
            Assert.False(result.NormalExitAndAllIoSettled);
            Assert.True(result.StderrTruncated);
            Assert.False(result.SawRefreshFailure);
            Assert.Empty(result.RefreshFailureCodes);
            Assert.False(factory.Error.ReachedEof);
            Assert.True(factory.Process!.Disposed);
            Assert.False(factory.Process.KillCalled);
            Assert.DoesNotContain("private-stderr-marker", JsonSerializer.Serialize(result), StringComparison.Ordinal);
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => host.AcquireAsync(
                CodexAppServerLaunchOptions.Default, ClientInfo));
        }
        finally
        {
            factory.Error.Release();
            await Assert.ThrowsAsync<AggregateException>(() => service.DisposeAsync().AsTask());
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => host.DisposeAsync().AsTask());
        }
    }

    private sealed class DiagnosticLateStderrFactory(PossibleWriterFixtureFactory inner, Exception? failure = null)
        : ICodexAppServerProcessFactory
    {
        internal DiagnosticLateStderrStream Error { get; } = new(failure);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DiagnosticLateStderrProcess? Process { get; private set; }
        public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
        {
            inner.ReleaseWriter.TrySetResult();
            return Process = new(inner.Start(options), this);
        }
    }

    private sealed class DiagnosticLateStderrProcess(ICodexAppServerProcess inner, DiagnosticLateStderrFactory owner)
        : ICodexAppServerProcess
    {
        public bool MayPersistCredentials => true;
        public Stream StandardInput => inner.StandardInput;
        public Stream StandardOutput => inner.StandardOutput;
        public Stream StandardError => owner.Error;
        public bool HasExited => inner.HasExited;
        public int? ExitCode => inner.ExitCode;
        internal bool Disposed { get; private set; }
        internal bool KillCalled { get; private set; }
        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            await inner.WaitForExitAsync(cancellationToken);
            owner.Exited.TrySetResult();
        }
        public void Kill() { KillCalled = true; inner.Kill(); }
        public void CloseStandardInput() => inner.CloseStandardInput();
        public async ValueTask DisposeAsync()
        {
            Assert.True(HasExited);
            Assert.True(owner.Error.Ended);
            await inner.DisposeAsync();
            owner.Error.Dispose();
            Disposed = true;
        }
    }

    private sealed class DiagnosticLateStderrStream(Exception? failure) : Stream
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _sent;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled { get; private set; }
        internal bool Ended { get; private set; }
        internal bool ReachedEof { get; private set; }
        internal void Release() => _release.TrySetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent) { Ended = ReachedEof = true; return 0; }
            Started.TrySetResult();
            try { await _release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { Cancelled = Ended = true; throw; }
            if (failure is not null) { Ended = true; throw failure; }
            var bytes = Encoding.UTF8.GetBytes("codex_login::auth::manager: Failed to refresh token refresh_token_expired private-late-marker\n");
            Assert.True(buffer.Length >= bytes.Length);
            bytes.AsSpan().CopyTo(buffer.Span);
            _sent = true;
            return bytes.Length;
        }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(-32603L, "workspace routing discovery unauthorized (401)", -32603L, "unauthorized")]
    [InlineData(777L, "private-native-error@example.test", null, null)]
    public async Task DiagnosticRpcFailureExportsOnlyPinnedCodesAndExactRoutingClasses(
        long nativeCode, string nativeMessage, long? expectedCode, string? expectedRouting)
    {
        var clock = new ManualLoginClock();
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(async process =>
        {
            using var before = await process.ReadClientMessageAsync();
            await process.WriteServerMessageAsync(new
            {
                id = before.RootElement.GetProperty("id").GetInt64(),
                error = new { code = nativeCode, message = nativeMessage }
            });
            using var after = await process.ReadClientMessageAsync();
            await ReplyAsync(process, after, new { account = (object?)null, requiresOpenaiAuth = true });
            await process.ServerLifetime;
        }));
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        var operation = service.RunAsync();
        await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.AdvanceToExpiry();
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("settled", result.State);
        Assert.Null(result.Before!.AccountPresent);
        Assert.Null(result.Before.RequiresOpenaiAuth);
        Assert.Null(result.Before.AccountType);
        Assert.Equal("nativeRpc", result.Before.ErrorClass);
        Assert.Equal(expectedCode, result.Before.RpcErrorCode);
        Assert.Equal(expectedRouting, result.Before.RoutingClass);
        Assert.False(result.After!.AccountPresent);
        Assert.DoesNotContain(nativeMessage, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.True(result.NormalExitAndAllIoSettled);
        Assert.False(factory.Process!.KillCalled);
    }

    [Fact]
    public async Task DiagnosticHoldsOneOwnerReadsBothStatesAndExportsNoPrivateMetadata()
    {
        var clock = new ManualLoginClock();
        var scope = new TestCodexAuthenticationScopeStore();
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(async process =>
        {
            using var before = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", before.RootElement.GetProperty("method").GetString());
            Assert.False(before.RootElement.GetProperty("params").GetProperty("refreshToken").GetBoolean());
            await process.WriteStderrAsync("codex_login::auth::manager: Failed to refresh token detail=refresh_token_reused private-native-marker\n");
            await ReplyAsync(process, before, new { account = (object?)null, requiresOpenaiAuth = true });
            using var after = await process.ReadClientMessageAsync();
            Assert.Equal("account/read", after.RootElement.GetProperty("method").GetString());
            Assert.False(after.RootElement.GetProperty("params").GetProperty("refreshToken").GetBoolean());
            await ReplyAsync(process, after, new
            {
                account = new { type = "chatgpt", email = "private-identifier@example.test", planType = "private-plan" },
                requiresOpenaiAuth = true
            });
            await process.ServerLifetime;
        }));
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        try
        {
            var operation = service.RunAsync();
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromSeconds(11), clock.DueTime);
            Assert.False(factory.InputClosed.Task.IsCompleted);
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => service.RunAsync());
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => scope.AcquireInspectionAsync());
            await Assert.ThrowsAsync<CodexLoginCapacityException>(() => scope.BeginLoginAsync());
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => host.AcquireAsync(
                CodexAppServerLaunchOptions.Default, ClientInfo));
            clock.AdvanceToExpiry();
            await factory.InputClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
            Assert.False(factory.Process!.KillCalled);
            factory.ReleaseWriter.TrySetResult();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("settled", result.State);
            Assert.True(result.HoldCompleted);
            Assert.True(result.NormalExitAndAllIoSettled);
            Assert.False(result.Before!.AccountPresent);
            Assert.True(result.Before.RequiresOpenaiAuth);
            Assert.True(result.After!.AccountPresent);
            Assert.Equal("chatgpt", result.After.AccountType);
            Assert.True(result.SawRefreshFailure);
            Assert.Equal(["reused"], result.RefreshFailureCodes);
            var json = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("private-identifier", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-plan", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-native-marker", json, StringComparison.Ordinal);
            Assert.True(factory.Process.Disposed);
            Assert.Equal(1, factory.StartCount);
            await using var restoredInspection = await scope.AcquireInspectionAsync();
        }
        finally { factory.ReleaseWriter.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticBusyScopeRejectsBeforeNativeStartup(bool managedLogin)
    {
        var scope = new TestCodexAuthenticationScopeStore();
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(process => process.ServerLifetime));
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), new ManualLoginClock());
        CodexAuthenticationAttempt? attempt = null;
        CodexAuthenticationUseLease? use = null;
        try
        {
            if (managedLogin) attempt = await scope.BeginLoginAsync();
            else use = await scope.AcquireUseAsync();
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => service.RunAsync());
            Assert.Equal(0, factory.StartCount);
            Assert.Null(factory.Process);
        }
        finally
        {
            if (use is not null) await use.DisposeAsync();
            if (attempt is not null) await scope.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unchanged);
        }
    }

    [Fact]
    public async Task DiagnosticHostBusyRejectsWithoutInterruptingAnAcceptedLease()
    {
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(process => process.ServerLifetime));
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var accepted = await host.AcquireAsync(CodexAppServerLaunchOptions.Default, ClientInfo);
        await using var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), new ManualLoginClock());
        await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => service.RunAsync());
        Assert.Equal(1, factory.StartCount);
        Assert.False(factory.Process!.KillCalled);
        Assert.False(factory.InputClosed.Task.IsCompleted);
    }

    [Fact]
    public async Task DiagnosticCallerAbortDoesNotReleaseItsFenceOrNativeOwner()
    {
        var clock = new ManualLoginClock();
        var scope = new TestCodexAuthenticationScopeStore();
        var factory = DiagnosticFalseAccountFactory();
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        using var caller = new CancellationTokenSource();
        var wait = service.RunAsync(caller.Token);
        await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(factory.InputClosed.Task.IsCompleted);
        await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => scope.AcquireInspectionAsync());
        clock.AdvanceToExpiry();
        var owned = PrivateField<Task<CodexAuthenticationDiagnosticResult>>(service, "_operation");
        Assert.Equal("settled", (await owned.WaitAsync(TimeSpan.FromSeconds(5))).State);
        Assert.False(factory.Process!.KillCalled);
        Assert.True(factory.Process.Disposed);
        await using var inspection = await scope.AcquireInspectionAsync();
    }

    [Fact]
    public async Task DiagnosticRevocationIsDeferredUntilItsHeldLeaseRetires()
    {
        var clock = new ManualLoginClock();
        var revoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(async process =>
        {
            using var before = await process.ReadClientMessageAsync();
            await ReplyAsync(process, before, new { account = (object?)null, requiresOpenaiAuth = true });
            await revoke.Task;
            await process.WriteServerMessageAsync(new { method = "account/updated", @params = new { authMode = (string?)null, planType = (string?)null } });
            using var after = await process.ReadClientMessageAsync();
            await ReplyAsync(process, after, new { account = (object?)null, requiresOpenaiAuth = true });
            await process.ServerLifetime;
        }));
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        try
        {
            var operation = service.RunAsync();
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            revoke.TrySetResult();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!PrivateField<bool>(host, "_retireRequested"))
            {
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("Revocation was not deferred.");
                await Task.Yield();
            }
            Assert.False(factory.InputClosed.Task.IsCompleted);
            Assert.False(operation.IsCompleted);
            Assert.False(factory.Process!.KillCalled);
            clock.AdvanceToExpiry();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(result.HoldCompleted);
            Assert.True(result.NormalExitAndAllIoSettled);
            Assert.False(result.SawRefreshFailure);
            Assert.Empty(result.RefreshFailureCodes);
            Assert.False(result.Before!.AccountPresent);
            Assert.False(result.After!.AccountPresent);
        }
        finally { revoke.TrySetResult(); }
    }

    [Fact]
    public async Task DiagnosticHostShutdownCancelsHoldAndJoinsItsOwnedRetirement()
    {
        var clock = new ManualLoginClock();
        var scope = new TestCodexAuthenticationScopeStore();
        var factory = DiagnosticFalseAccountFactory();
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        try
        {
            var operation = service.RunAsync();
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var shutdown = host.DisposeAsync().AsTask();
            await factory.InputClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(shutdown.IsCompleted);
            Assert.False(operation.IsCompleted);
            Assert.False(factory.Process!.KillCalled);
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => scope.AcquireInspectionAsync());
            factory.ReleaseWriter.TrySetResult();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("unavailable", result.State);
            Assert.False(result.HoldCompleted);
            Assert.Equal("serviceStopping", result.OperationErrorClass);
            Assert.True(result.NormalExitAndAllIoSettled);
            Assert.True(factory.Process.Disposed);
        }
        finally
        {
            factory.ReleaseWriter.TrySetResult();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task DiagnosticNonzeroRetirementReturnsUnavailableAndKeepsHostQuarantined()
    {
        var clock = new ManualLoginClock();
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(async process =>
        {
            for (var index = 0; index < 2; index++)
            {
                using var request = await process.ReadClientMessageAsync();
                await ReplyAsync(process, request, new { account = (object?)null, requiresOpenaiAuth = true });
            }
            await process.ServerLifetime;
            await process.ExitAsync(1);
        }));
        factory.ReleaseWriter.TrySetResult();
        var scope = new TestCodexAuthenticationScopeStore();
        var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        try
        {
            var operation = service.RunAsync();
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.AdvanceToExpiry();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("unavailable", result.State);
            Assert.False(result.NormalExitAndAllIoSettled);
            Assert.True(factory.Process!.Disposed);
            Assert.False(factory.Process.KillCalled);
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => host.AcquireAsync(
                CodexAppServerLaunchOptions.Default, ClientInfo));
            Assert.Equal(1, factory.StartCount);
            await using var inspection = await scope.AcquireInspectionAsync();
        }
        finally
        {
            await Assert.ThrowsAsync<AggregateException>(() => service.DisposeAsync().AsTask());
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => host.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task DiagnosticStartupAdmissionFailureIsFixedUnavailableBeforeNativeProcess()
    {
        var factory = DiagnosticFalseAccountFactory();
        var scope = new TestCodexAuthenticationScopeStore();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory), new DiagnosticRejectedStartupAdmission());
        await using var service = new CodexAuthenticationDiagnosticService(host, scope,
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), new ManualLoginClock());
        await using var app = new DiagnosticEndpointFactory(service);
        using var client = app.CreateClient();
        using var response = await client.PostAsync("/api/provider-plugins/codex/authentication/diagnostics", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var json = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(json);
        Assert.Equal("unavailable", body.RootElement.GetProperty("state").GetString());
        Assert.Equal("startupUnavailable", body.RootElement.GetProperty("operationErrorClass").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("before").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("after").ValueKind);
        Assert.False(body.RootElement.GetProperty("holdCompleted").GetBoolean());
        Assert.False(body.RootElement.GetProperty("normalExitAndAllIoSettled").GetBoolean());
        Assert.DoesNotContain("private-startup-marker", json, StringComparison.Ordinal);
        Assert.Equal(0, factory.StartCount);
        await using var inspection = await scope.AcquireInspectionAsync();
    }

    [Fact]
    public async Task DiagnosticMalformedInitializationIsFixedUnavailableAndJoinsNativeRetirement()
    {
        var factory = new PossibleWriterFixtureFactory(new FakeProcessFactory(async process =>
        {
            using var initialize = await process.ReadClientMessageAsync();
            await process.WriteStderrAsync("private-initialization-marker@example.test\n");
            await ReplyAsync(process, initialize, new { userAgent = 123 });
            await process.ServerLifetime;
        }));
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), new ManualLoginClock());
        await using var app = new DiagnosticEndpointFactory(service);
        using var client = app.CreateClient();
        using var response = await client.PostAsync("/api/provider-plugins/codex/authentication/diagnostics", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(json);
        Assert.Equal("nativeProtocol", body.RootElement.GetProperty("operationErrorClass").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("before").ValueKind);
        Assert.False(body.RootElement.GetProperty("holdCompleted").GetBoolean());
        Assert.DoesNotContain("private-initialization-marker", json, StringComparison.Ordinal);
        Assert.DoesNotContain("userAgent", json, StringComparison.Ordinal);
        Assert.True(factory.Process!.Disposed);
        Assert.False(factory.Process.KillCalled);
        Assert.True(factory.InputClosed.Task.IsCompletedSuccessfully);
        Assert.Equal(1, factory.StartCount);
    }

    [Fact]
    public async Task DiagnosticMalformedAccountObservationIsFixedAndKeepsItsOwnedRetirement()
    {
        var clock = new ManualLoginClock();
        var factory = new PossibleWriterFixtureFactory(InitializedFactory(async process =>
        {
            using var before = await process.ReadClientMessageAsync();
            await ReplyAsync(process, before, new { account = (object?)null, requiresOpenaiAuth = "private-account-marker" });
            using var after = await process.ReadClientMessageAsync();
            await ReplyAsync(process, after, new { account = (object?)null, requiresOpenaiAuth = true });
            await process.ServerLifetime;
        }));
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        var operation = service.RunAsync();
        await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(factory.InputClosed.Task.IsCompleted);
        clock.AdvanceToExpiry();
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("nativeProtocol", result.Before!.ErrorClass);
        Assert.Null(result.Before.AccountPresent);
        Assert.Null(result.Before.RequiresOpenaiAuth);
        Assert.Null(result.Before.AccountType);
        Assert.False(result.After!.AccountPresent);
        Assert.True(result.HoldCompleted);
        Assert.True(result.NormalExitAndAllIoSettled);
        Assert.DoesNotContain("private-account-marker", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.True(factory.Process!.Disposed);
        Assert.False(factory.Process.KillCalled);
    }

    private sealed class DiagnosticRejectedStartupAdmission : ICodexStartupAdmission
    {
        public Task AdmitAsync(CancellationToken cancellationToken = default) =>
            Task.FromException(new CodexStartupAdmissionException("private-startup-marker executable version/home is unavailable."));
    }

    [Fact]
    public async Task DiagnosticEndpointReturnsOnlyFixedBeforeAfterAndSettlementFields()
    {
        var clock = new ManualLoginClock();
        var factory = DiagnosticFalseAccountFactory();
        factory.ReleaseWriter.TrySetResult();
        await using var host = new CodexAppServerConnectionHost(new CodexAppServerClient(factory));
        await using var service = new CodexAuthenticationDiagnosticService(host, new TestCodexAuthenticationScopeStore(),
            new("/unused", "/unused", CodexSettings.DefaultRequiredVersion), clock);
        await using var app = new DiagnosticEndpointFactory(service);
        using var client = app.CreateClient();
        var request = client.PostAsync("/api/provider-plugins/codex/authentication/diagnostics", null);
        await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var busy = await client.PostAsync("/api/provider-plugins/codex/authentication/diagnostics", null))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
            Assert.Equal("no-store", busy.Headers.CacheControl?.ToString());
        }
        clock.AdvanceToExpiry();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var json = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(json);
        Assert.Equal(["after", "before", "holdCompleted", "normalExitAndAllIoSettled", "operationErrorClass", "refreshFailureCodes",
            "sawRefreshFailure", "state", "stderrTruncated"], body.RootElement.EnumerateObject().Select(item => item.Name).Order());
        Assert.Equal("settled", body.RootElement.GetProperty("state").GetString());
        Assert.False(body.RootElement.GetProperty("before").GetProperty("accountPresent").GetBoolean());
        Assert.False(body.RootElement.GetProperty("after").GetProperty("accountPresent").GetBoolean());
        Assert.DoesNotContain("email", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("planType", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("auth.json", json, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DiagnosticEndpointFactory(CodexAuthenticationDiagnosticService service) : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>();
            NativeAdapters.UseInProcessWorker(services, new InProcessNativeWorker(diagnose: service.RunAsync));
            services.RemoveAll<CurrentIdentity>();
            services.AddSingleton(new CurrentIdentity(TestApplicationFactory.User));
        });
    }

    private static PossibleWriterFixtureFactory DiagnosticFalseAccountFactory() =>
        new(InitializedFactory(async process =>
        {
            for (var index = 0; index < 2; index++)
            {
                using var request = await process.ReadClientMessageAsync();
                await ReplyAsync(process, request, new { account = (object?)null, requiresOpenaiAuth = true });
            }
            await process.ServerLifetime;
        }));
}
