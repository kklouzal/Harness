using System.Diagnostics;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ClaudeCodeAuthenticationTests
{
    private const string NativeUrl = "https://claude.com/cai/oauth/authorize?state=owned-state&code_challenge=synthetic";
    private const string Header = "Opening browser to sign in…\nIf the browser didn't open, visit: " + NativeUrl + "\nPaste code here if prompted > ";

    [Fact]
    public async Task UnauthenticatedStatusUsesPinnedNativeCommandsAndPrivateControlledHome()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var status = await service.ReadAuthenticationAsync();
        Assert.False(status.Authenticated);
        Assert.Equal("none", status.AccountType);
        Assert.Equal(new[] { "--version", "auth status" }, fixture.Commands);
        Assert.All(fixture.Starts, start =>
        {
            Assert.Equal(fixture.Home, start.Environment["HOME"]);
            Assert.Equal(Path.Combine(fixture.Home, "config"), start.Environment["CLAUDE_CONFIG_DIR"]);
            Assert.False(start.Environment.ContainsKey("ANTHROPIC_API_KEY"));
            Assert.False(start.Environment.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
        });
    }

    // A burst of runs each checks the native account. Callers that arrive while a read
    // is in flight share it instead of queueing one native read each behind the gate.
    [Fact]
    public async Task ConcurrentStatusReadsShareTheReadInFlight()
    {
        using var fixture = new Fixture { Authenticated = true };
        ScriptedProcess? held = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.FactoryOverride = start =>
        {
            var command = string.Join(' ', start.ArgumentList);
            if (command == "--version") return ScriptedProcess.Completed(ClaudeCodeSettings.DefaultRequiredVersion + "\n", 0);
            held = new ScriptedProcess("{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"email\":\"synthetic@example.test\",\"subscriptionType\":\"max\"}");
            started.TrySetResult();
            return held;
        };
        await using var service = fixture.Service();
        var first = service.ReadAuthenticationAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var joined = Enumerable.Range(0, 7).Select(_ => service.ReadAuthenticationAsync()).ToArray();
        held!.Finish(0);
        foreach (var status in await Task.WhenAll([first, .. joined]))
            Assert.True(status.Authenticated);
        Assert.Equal(["--version", "auth status"], fixture.Commands);

        // A later read is a fresh native read, not a cached answer.
        fixture.FactoryOverride = null;
        Assert.True((await service.ReadAuthenticationAsync()).Authenticated);
        Assert.Equal(4, fixture.Commands.Count);
    }

    [Theory]
    [InlineData("{}", 1)]
    [InlineData("{\"loggedIn\":false,\"authMethod\":\"none\"}", 0)]
    [InlineData("{\"loggedIn\":true,\"authMethod\":\"none\"}", 0)]
    [InlineData("{\"loggedIn\":true,\"authMethod\":\"future\"}", 0)]
    [InlineData("{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"email\":\"bad\\u0000value\"}", 0)]
    [InlineData("{\"loggedIn\":false,\"authMethod\":\"none\"} trailing", 1)]
    [InlineData("[]", 1)]
    [InlineData("{\"loggedIn\":false,\"loggedIn\":false,\"authMethod\":\"none\"}", 1)]
    [InlineData("{\"loggedIn\":false,\"authMethod\":\"none\",\"\\uD800\":0}", 1)]
    public async Task MalformedNativeStatusFailsClosed(string payload, int exit)
    {
        using var fixture = new Fixture { StatusPayload = payload, StatusExit = exit };
        await using var service = fixture.Service();
        await Assert.ThrowsAsync<ProviderProtocolException>(() => service.ReadAuthenticationAsync());
    }

    [Fact]
    public async Task WrongBinaryVersionCannotStartLogin()
    {
        using var fixture = new Fixture { Version = "2.1.295 (Claude Code)" };
        await using var service = fixture.Service();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        Assert.Null(fixture.Login);
    }

    [Fact]
    public async Task QualifiedVersionFailureBeforeLoginDoesNotInvalidateExistingScope()
    {
        using var fixture = new Fixture { Version = "2.1.295 (Claude Code)" };
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission);
        Assert.Equal(0, admission.RequireAvailableGeneration());
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        Assert.Equal(0, admission.RequireAvailableGeneration());
        Assert.Equal(new[] { "--version" }, fixture.Commands);
    }

    [Fact]
    public async Task UnknownNativeSpawnFailureCannotRestoreAReadyScopeOrAdmitAnotherWriter()
    {
        using var fixture = new Fixture { LoginStartFailure = new IOException("Synthetic ambiguous spawn failure.") };
        var admission = new ClaudeCodeAccountAdmission();
        var service = fixture.Service(admission: admission);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        Assert.True(admission.IsQuarantined);
        Assert.Equal(0, admission.Generation);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOwnedStartupRetainsTheProcessUntilActualExitForLoginAndFiniteCommands(bool login)
    {
        using var fixture = new Fixture();
        var admission = new ClaudeCodeAccountAdmission();
        var process = new ScriptedProcess("") { HoldKill = true };
        fixture.FactoryOverride = start =>
        {
            if (login && start.ArgumentList.SequenceEqual(["--version"]))
                return ScriptedProcess.Completed(ClaudeCodeSettings.DefaultRequiredVersion, 0);
            throw new ClaudeCodeAuthenticationStartupException(process, new IOException("Synthetic post-spawn startup failure."));
        };
        var service = fixture.Service(admission: admission, cleanup: TimeSpan.FromMilliseconds(20));
        if (login) await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        else await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.ReadAuthenticationAsync());
        Assert.True(admission.IsQuarantined);
        Assert.False(process.Disposed);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        process.Finish(137);
        await process.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRedirectConstructorFailureAfterSpawnIsKilledAndJoinedThroughOwnedStartup(bool login)
    {
        using var fixture = new Fixture();
        var admission = new ClaudeCodeAccountAdmission();
        ClaudeCodeAuthenticationStartupException? observed = null;
        fixture.FactoryOverride = start =>
        {
            if (login && start.ArgumentList.SequenceEqual(["--version"]))
                return ScriptedProcess.Completed(ClaudeCodeSettings.DefaultRequiredVersion, 0);
            var actual = new ProcessStartInfo("/usr/bin/python3")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new FailingDecoderEncoding()
            };
            actual.ArgumentList.Add("-c");
            actual.ArgumentList.Add("import time; time.sleep(60)");
            try { return ClaudeCodeAccountService.StartProcess(actual); }
            catch (ClaudeCodeAuthenticationStartupException failure) { observed = failure; throw; }
        };
        await using var service = fixture.Service(admission: admission, cleanup: TimeSpan.FromSeconds(5));
        if (login) await Assert.ThrowsAsync<ClaudeCodeAuthenticationStartupException>(() => service.StartAuthenticationAsync());
        else await Assert.ThrowsAsync<ClaudeCodeAuthenticationStartupException>(() => service.ReadAuthenticationAsync());
        Assert.NotNull(observed);
        Assert.True(observed.ContainmentVerified);
        Assert.True(observed.AssociatedProcessId is > 0);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(observed.AssociatedProcessId!.Value));
        Assert.False(admission.IsQuarantined);
        if (login) Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        else Assert.Equal(0, admission.RequireAvailableGeneration());
    }

    [Fact]
    public async Task ActualNativeWrapperClosesAllRetainedRedirectedStreamsAfterTheirConsumersJoin()
    {
        var start = new ProcessStartInfo("/usr/bin/python3")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("import sys; value=sys.stdin.readline(); sys.stdout.write(value); sys.stderr.write('settled')");
        var process = ClaudeCodeAccountService.StartProcess(start);
        var input = process.StandardInput;
        var output = process.StandardOutput;
        var error = process.StandardError;
        var handles = new[] { RetainedHandle(input), RetainedHandle(output), RetainedHandle(error) };
        using var capturedOutput = new MemoryStream();
        using var capturedError = new MemoryStream();
        var outputDone = output.CopyToAsync(capturedOutput);
        var errorDone = error.CopyToAsync(capturedError);
        try
        {
            await input.WriteAsync(Encoding.UTF8.GetBytes("synthetic input\n"));
            await input.FlushAsync();
            await Task.WhenAll(process.WaitForExitAsync(CancellationToken.None), outputDone, errorDone).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("synthetic input\n", Encoding.UTF8.GetString(capturedOutput.ToArray()));
            Assert.Equal("settled", Encoding.UTF8.GetString(capturedError.ToArray()));
        }
        finally
        {
            if (process.ExitCode is null)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            await Task.WhenAll(outputDone, errorDone).WaitAsync(TimeSpan.FromSeconds(5));
            await process.DisposeAsync();
        }
        Assert.All(handles, handle => Assert.True(handle.IsClosed));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await input.WriteAsync(new byte[] { 1 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await output.ReadExactlyAsync(new byte[1]));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await error.ReadExactlyAsync(new byte[1]));

        static SafeHandle RetainedHandle(Stream stream) => stream switch
        {
            FileStream file => file.SafeFileHandle,
            PipeStream pipe => pipe.SafePipeHandle,
            _ => throw new InvalidOperationException("The actual pinned runtime returned an unexpected redirected stream implementation.")
        };
    }

    [Fact]
    public async Task ExpiredSubmissionReleasesInputAdmissionBeforeAwaitingNativeTerminalSettlement()
    {
        using var fixture = new Fixture();
        var clock = new ManualClock();
        await using var service = fixture.Service(clock: clock);
        var challenge = await service.StartAuthenticationAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        var completion = await service.SubmitAuthenticationCodeAsync(challenge.LoginId, "unused#owned-state")
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(ProviderAuthenticationCompletionState.Expired, completion.State);
        Assert.Empty(fixture.Login!.Input.Text);
        Assert.True(fixture.Login.Disposed);
    }

    [Fact]
    public async Task PendingInputConsumerRetainsStreamOwnershipUntilItsActualCompletion()
    {
        using var fixture = new Fixture();
        var service = fixture.Service(cleanup: TimeSpan.FromMilliseconds(20));
        var challenge = await service.StartAuthenticationAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Login!.Input.OnWriteAsync = _ => release.Task;
        var submission = service.SubmitAuthenticationCodeAsync(challenge.LoginId, "synthetic#owned-state");
        await fixture.Login.Input.WriteStarted.Task;
        Assert.Equal(ProviderAuthenticationCompletionState.Unavailable,
            (await service.CancelAuthenticationAsync(challenge.LoginId)).State);
        Assert.False(fixture.Login.Disposed);
        release.TrySetResult();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => submission);
        await fixture.Login.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task NativeSuccessCannotPublishReadyBeforeOwnedInputFlushSettles()
    {
        using var fixture = new Fixture();
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission, cleanup: TimeSpan.FromSeconds(1));
        var challenge = await service.StartAuthenticationAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Login!.Input.OnFlushAsync = () =>
        {
            fixture.Authenticated = true;
            fixture.Login.Finish(0);
            entered.TrySetResult();
            return release.Task;
        };
        var submission = service.SubmitAuthenticationCodeAsync(challenge.LoginId, "synthetic#owned-state");
        await entered.Task;
        Assert.Equal(0, admission.Generation);
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        release.TrySetResult();
        await submission;
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(1, admission.RequireAvailableGeneration());
    }

    [Fact]
    public async Task BrowserHandoffHasNativeUrlNoInventedDeviceCodeAndOpaqueId()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        Assert.Equal(ProviderAuthenticationFlowKind.BrowserAuthorizationCode, challenge.FlowKind);
        Assert.Null(challenge.UserCode);
        Assert.Equal(NativeUrl, challenge.VerificationUrl);
        Assert.Equal(43, challenge.LoginId.Length);
        Assert.Equal(ProviderAuthenticationCompletionState.Pending,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.Zero)).State);
        Assert.Equal(new[] { "--version", "auth login" }, fixture.Commands);
        var completion = await service.CancelAuthenticationAsync(challenge.LoginId);
        Assert.Equal(ProviderAuthenticationCompletionState.Cancelled, completion.State);
        Assert.Equal(1, fixture.Login!.KillCount);
        Assert.True(fixture.Login.Disposed);
    }

    [Fact]
    public async Task CodeIsForwardedOnlyToOwnedStdinAndSuccessIsVerifiedFromNativeStatus()
    {
        using var fixture = new Fixture { AuthenticateOnInput = true };
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        await service.SubmitAuthenticationCodeAsync(challenge.LoginId, "synthetic-code#owned-state");
        var completion = await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1));
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded, completion.State);
        Assert.Equal("synthetic-code#owned-state\n", fixture.Login!.Input.Text);
        Assert.Equal(new[] { "--version", "auth login", "auth status" }, fixture.Commands);
        Assert.DoesNotContain(fixture.Starts.SelectMany(start => start.ArgumentList), argument => argument.Contains("synthetic-code", StringComparison.Ordinal));
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await service.CancelAuthenticationAsync(challenge.LoginId)).State);
        Assert.Equal(0, fixture.Login.KillCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("code")]
    [InlineData("code#wrong-state")]
    [InlineData("code#owned-state#extra")]
    [InlineData("#owned-state")]
    [InlineData("code#")]
    [InlineData("code#owned-state\n")]
    [InlineData(" code#owned-state")]
    [InlineData("code #owned-state")]
    [InlineData("code\u0000#owned-state")]
    [InlineData("codé#owned-state")]
    public async Task RejectedCodeNeverReachesNativeStdin(string code)
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        await Assert.ThrowsAsync<ProviderAuthenticationCodeRejectedException>(() =>
            service.SubmitAuthenticationCodeAsync(challenge.LoginId, code));
        Assert.Empty(fixture.Login!.Input.Text);
        Assert.Equal(ProviderAuthenticationCompletionState.Pending,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.Zero)).State);
    }

    [Fact]
    public async Task OversizedCodeAndDuplicateSubmissionAreRejectedWithoutASecondWrite()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        await Assert.ThrowsAsync<ProviderAuthenticationCodeRejectedException>(() => service.SubmitAuthenticationCodeAsync(
            challenge.LoginId, new string('x', 4_096) + "#owned-state"));
        await service.SubmitAuthenticationCodeAsync(challenge.LoginId, "synthetic-code#owned-state");
        await Assert.ThrowsAsync<ProviderAuthenticationCodeRejectedException>(() => service.SubmitAuthenticationCodeAsync(
            challenge.LoginId, "second-code#owned-state"));
        Assert.Equal("synthetic-code#owned-state\n", fixture.Login!.Input.Text);
    }

    [Fact]
    public async Task NativeExitZeroWithoutAuthenticatedStatusIsNotSuccess()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        fixture.Login!.Finish(0);
        Assert.Equal(ProviderAuthenticationCompletionState.Failed,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
    }

    [Fact]
    public async Task FailedNativeLoginPreservesExistingAccountAndNeverLogsOut()
    {
        using var fixture = new Fixture { Authenticated = true };
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        fixture.Login!.Finish(1);
        Assert.Equal(ProviderAuthenticationCompletionState.Failed,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.True((await service.ReadAuthenticationAsync()).Authenticated);
        Assert.DoesNotContain(fixture.Commands, command => command.Contains("logout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ActiveLoginPreventsAnotherNativeWriterUntilCancellationCompletes()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var first = await service.StartAuthenticationAsync();
        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => service.StartAuthenticationAsync());
        Assert.Equal(1, fixture.Commands.Count(command => command == "auth login"));
        await service.CancelAuthenticationAsync(first.LoginId);
        var second = await service.StartAuthenticationAsync();
        Assert.NotEqual(first.LoginId, second.LoginId);
    }

    [Fact]
    public async Task ConcurrentCancellationCoalescesActualKillAndTerminalResult()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.CancelAuthenticationAsync(challenge.LoginId)));
        Assert.All(results, result => Assert.Equal(ProviderAuthenticationCompletionState.Cancelled, result.State));
        Assert.Equal(1, fixture.Login!.KillCount);
    }

    [Fact]
    public async Task CallerAbortDoesNotReleaseWriterBeforeOwnedCleanup()
    {
        using var fixture = new Fixture { HoldKill = true };
        var service = fixture.Service(cleanup: TimeSpan.FromSeconds(1));
        var challenge = await service.StartAuthenticationAsync();
        using var caller = new CancellationTokenSource();
        var cancellation = service.CancelAuthenticationAsync(challenge.LoginId, caller.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellation);
        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => service.StartAuthenticationAsync());
        fixture.Login!.Finish(137);
        Assert.Equal(ProviderAuthenticationCompletionState.Cancelled,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UnconfirmedPhysicalCleanupQuarantinesNativeAccount()
    {
        using var fixture = new Fixture { HoldKill = true };
        var service = fixture.Service(cleanup: TimeSpan.FromMilliseconds(20));
        var challenge = await service.StartAuthenticationAsync();
        Assert.Equal(ProviderAuthenticationCompletionState.Unavailable,
            (await service.CancelAuthenticationAsync(challenge.LoginId)).State);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.StartAuthenticationAsync());
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.ReadAuthenticationAsync());
        Assert.False(fixture.Login!.Disposed);
        fixture.Login!.Finish(137);
        await fixture.Login.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task ExpiryTerminatesNativeLoginAndAllowsAReplacement()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service(lifetime: TimeSpan.FromMilliseconds(100));
        var challenge = await service.StartAuthenticationAsync();
        var completion = await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1));
        Assert.Equal(ProviderAuthenticationCompletionState.Expired, completion.State);
        Assert.Equal(1, fixture.Login!.KillCount);
        await service.StartAuthenticationAsync();
    }

    [Fact]
    public async Task UnknownLoginIdsNeverAccessNativeInput()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.PollAuthenticationAsync("unknown", TimeSpan.Zero));
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.CancelAuthenticationAsync("unknown"));
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.SubmitAuthenticationCodeAsync("unknown", "code#state"));
        Assert.Empty(fixture.Commands);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\u0000id")]
    [InlineData("oversized")]
    public async Task InvalidOpaqueIdsHaveTheSameNotFoundOutcomeWithoutNativeEffects(string id)
    {
        if (id == "oversized") id = new string('x', 257);
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.PollAuthenticationAsync(id, TimeSpan.Zero));
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.CancelAuthenticationAsync(id));
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.SubmitAuthenticationCodeAsync(id, "code#state"));
        Assert.Empty(fixture.Commands);
    }

    [Fact]
    public async Task DisposalCancelsAndReapsNativeLogin()
    {
        using var fixture = new Fixture();
        var service = fixture.Service();
        await service.StartAuthenticationAsync();
        await Task.WhenAll(service.DisposeAsync().AsTask(), service.DisposeAsync().AsTask());
        Assert.Equal(1, fixture.Login!.KillCount);
        Assert.True(fixture.Login.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartAuthenticationAsync());
    }

    [Fact]
    public async Task DisposalBeforeSessionPublicationStillReapsTheStartedNativeProcess()
    {
        using var fixture = new Fixture();
        var service = fixture.Service();
        Task? disposal = null;
        fixture.OnLoginStart = () => disposal = service.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartAuthenticationAsync());
        await disposal!;
        Assert.Equal(1, fixture.Login!.KillCount);
        Assert.True(fixture.Login.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalRunsReentrantAndThrowingInputCancellationCallbacksOutsideItsGate(bool callbackThrows)
    {
        using var fixture = new Fixture();
        var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        var callbacks = 0;
        fixture.Login!.Input.OnWriteAsync = async token =>
        {
            using var registration = token.Register(() =>
            {
                Task.Run(async () => await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                    service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.Zero))).GetAwaiter().GetResult();
                Interlocked.Increment(ref callbacks);
                if (callbackThrows) throw new InvalidOperationException("Synthetic cancellation callback failure.");
            });
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var submission = service.SubmitAuthenticationCodeAsync(challenge.LoginId, "code#owned-state");
        await fixture.Login.Input.WriteStarted.Task;
        if (callbackThrows) await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
        else await service.DisposeAsync();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => submission);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, fixture.Login.KillCount);
        Assert.True(fixture.Login.Disposed);
    }

    [Fact]
    public async Task LoginCannotBeginUntilExistingNativeReadersActuallyReleaseTheirLeases()
    {
        using var fixture = new Fixture();
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission);
        var reader = await admission.AcquireSharedAsync(CancellationToken.None);
        var login = service.StartAuthenticationAsync();
        Assert.False(login.IsCompleted);
        Assert.Empty(fixture.Commands);
        var laterReader = admission.AcquireSharedAsync(CancellationToken.None);
        Assert.False(laterReader.IsCompleted);
        reader.Dispose();
        var challenge = await login;
        Assert.False(laterReader.IsCompleted);
        await service.CancelAuthenticationAsync(challenge.LoginId);
        using var replacementReader = await laterReader;
    }

    [Fact]
    public async Task WriterAdmissionTimeoutHasNoNativeLoginSideEffects()
    {
        using var fixture = new Fixture();
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission, command: TimeSpan.FromMilliseconds(50));
        using var reader = await admission.AcquireSharedAsync(CancellationToken.None);
        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => service.StartAuthenticationAsync());
        Assert.Empty(fixture.Commands);
        Assert.False(admission.IsQuarantined);
    }

    [Fact]
    public async Task AuthenticationCleanupUncertaintyAlsoQuarantinesNativeRuntimeReaders()
    {
        using var fixture = new Fixture { HoldKill = true };
        var admission = new ClaudeCodeAccountAdmission();
        var service = fixture.Service(admission: admission, cleanup: TimeSpan.FromMilliseconds(20));
        var challenge = await service.StartAuthenticationAsync();
        await service.CancelAuthenticationAsync(challenge.LoginId);
        Assert.True(admission.IsQuarantined);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => admission.AcquireSharedAsync(CancellationToken.None));
        Assert.False(fixture.Login!.Disposed);
        fixture.Login!.Finish(137);
        await fixture.Login.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task ParentExitWithoutPipeSettlementRetainsTheOwnedProcessHandle()
    {
        using var fixture = new Fixture { HoldErrorDrain = true };
        var service = fixture.Service(cleanup: TimeSpan.FromMilliseconds(20));
        var challenge = await service.StartAuthenticationAsync();
        fixture.Login!.Finish(1);
        Assert.Equal(ProviderAuthenticationCompletionState.Unavailable,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.False(fixture.Login.Disposed);
        fixture.Login.ReleaseErrorDrain();
        await fixture.Login.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task SuccessfulSameEmailReplacementAdvancesGenerationAndFailureOrCancelKeepsIt()
    {
        using var fixture = new Fixture { Authenticated = true, AuthenticateOnInput = true };
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission);
        var first = await service.StartAuthenticationAsync();
        await service.SubmitAuthenticationCodeAsync(first.LoginId, "first#owned-state");
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await service.PollAuthenticationAsync(first.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(1, admission.Generation);
        var second = await service.StartAuthenticationAsync();
        await service.SubmitAuthenticationCodeAsync(second.LoginId, "second#owned-state");
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await service.PollAuthenticationAsync(second.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(2, admission.Generation);
        var failed = await service.StartAuthenticationAsync();
        fixture.Login!.Finish(1);
        Assert.Equal(ProviderAuthenticationCompletionState.Failed,
            (await service.PollAuthenticationAsync(failed.LoginId, TimeSpan.FromSeconds(1))).State);
        var cancelled = await service.StartAuthenticationAsync();
        await service.CancelAuthenticationAsync(cancelled.LoginId);
        Assert.Equal(2, admission.Generation);
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(137)]
    public async Task PossibleSameEmailCredentialCommitBeforeUnsuccessfulExitLeavesScopeUnresolved(int exit)
    {
        using var fixture = new Fixture { Authenticated = true };
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission);
        var challenge = await service.StartAuthenticationAsync();
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        // The independent native-state fixture represents a committed replacement
        // with the same displayed email; exit status cannot prove token identity.
        fixture.Authenticated = true;
        fixture.Login!.Finish(exit);
        Assert.Equal(ProviderAuthenticationCompletionState.Failed,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.True((await service.ReadAuthenticationAsync()).Authenticated);
        Assert.Equal(0, admission.Generation);
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
    }

    [Fact]
    public async Task HeldCancellationAfterPossibleCredentialCommitCannotRestorePriorScope()
    {
        using var fixture = new Fixture { Authenticated = true, HoldKill = true };
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission, cleanup: TimeSpan.FromSeconds(1));
        var challenge = await service.StartAuthenticationAsync();
        fixture.Authenticated = true;
        var cancelling = service.CancelAuthenticationAsync(challenge.LoginId);
        Assert.False(cancelling.IsCompleted);
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        fixture.Login!.Finish(137);
        Assert.Equal(ProviderAuthenticationCompletionState.Cancelled, (await cancelling).State);
        Assert.True((await service.ReadAuthenticationAsync()).Authenticated);
        Assert.Equal(0, admission.Generation);
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
    }

    [Fact]
    public async Task VerifiedSameEmailReauthenticationResolvesAnEarlierFailedScope()
    {
        using var fixture = new Fixture { Authenticated = true, AuthenticateOnInput = true };
        var admission = new ClaudeCodeAccountAdmission();
        await using var service = fixture.Service(admission: admission);
        var failed = await service.StartAuthenticationAsync();
        fixture.Login!.Finish(1);
        await service.PollAuthenticationAsync(failed.LoginId, TimeSpan.FromSeconds(1));
        Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        var replacement = await service.StartAuthenticationAsync();
        await service.SubmitAuthenticationCodeAsync(replacement.LoginId, "replacement#owned-state");
        Assert.Equal(ProviderAuthenticationCompletionState.Succeeded,
            (await service.PollAuthenticationAsync(replacement.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(1, admission.RequireAvailableGeneration());
    }

    [Fact]
    public async Task StderrOverflowStopsLoginWithoutWaitingForStdoutToClose()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        await fixture.Login!.WriteErrorAsync(new string('x', 65_537));
        Assert.Equal(ProviderAuthenticationCompletionState.Unavailable,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(1, fixture.Login.KillCount);
        Assert.True(fixture.Login.Disposed);
    }

    [Fact]
    public async Task InvalidUtf8StopsLoginWithoutExposingNativeBytes()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var challenge = await service.StartAuthenticationAsync();
        await fixture.Login!.WriteOutputAsync([0xff]);
        Assert.Equal(ProviderAuthenticationCompletionState.Unavailable,
            (await service.PollAuthenticationAsync(challenge.LoginId, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(1, fixture.Login.KillCount);
    }

    [Fact]
    public async Task TerminalSessionRetentionIsBoundedAndOldIdsCannotSubmitCodes()
    {
        using var fixture = new Fixture();
        await using var service = fixture.Service();
        var first = await service.StartAuthenticationAsync();
        await service.CancelAuthenticationAsync(first.LoginId);
        for (var i = 0; i < 32; i++)
        {
            var next = await service.StartAuthenticationAsync();
            await service.CancelAuthenticationAsync(next.LoginId);
        }
        await Assert.ThrowsAsync<ProviderAuthenticationSessionNotFoundException>(() => service.SubmitAuthenticationCodeAsync(
            first.LoginId, "code#owned-state"));
        Assert.Empty(fixture.Login!.Input.Text);
    }

    [Fact]
    public async Task PrivateNativeStatusProbeDoesNotStartARealLogin()
    {
        var executable = Environment.GetEnvironmentVariable("HARNESS_TEST_CLAUDE_NATIVE_PATH");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "Set HARNESS_TEST_CLAUDE_NATIVE_PATH to the pinned unmodified native binary for the metadata-only probe.");
        using var fixture = new Fixture();
        await using var service = new ClaudeCodeAccountService(
            new ClaudeCodeSettings(executable!, fixture.Home, ClaudeCodeSettings.DefaultRequiredVersion), TimeProvider.System,
            new ClaudeCodeAccountAdmission());
        var status = await service.ReadAuthenticationAsync();
        Assert.False(status.Authenticated);
        Assert.Equal("none", status.AccountType);
        Assert.Null(status.DisplayIdentifier);
    }

    [Fact]
    public void FragmentedAnsiAndHyperlinksPreserveOnlyTheNativeHandoffUrl()
    {
        var parser = new ClaudeCodeAuthenticationTerminal();
        var header = Header.Replace(NativeUrl, "\u001b]8;;" + NativeUrl + "\u001b\\\u001b[4m" + NativeUrl + "\u001b[0m\u001b]8;;\u001b\\", StringComparison.Ordinal);
        Span<char> fragment = stackalloc char[1];
        foreach (var character in header) { fragment[0] = character; parser.Append(fragment); }
        Assert.Equal(NativeUrl, parser.VerificationUrl);
        Assert.Equal("owned-state", parser.AuthorizationState);
    }

    [Fact]
    public void ParserWaitsForCompleteNativePromptAndDoesNotExposeEarlierUrls()
    {
        var parser = new ClaudeCodeAuthenticationTerminal();
        parser.Append("unrelated https://example.com\nIf the browser didn't open, visit: " + NativeUrl + "\n");
        Assert.Null(parser.VerificationUrl);
        parser.Append("Paste code here if prompted > ");
        Assert.Equal(NativeUrl, parser.VerificationUrl);
    }

    [Fact]
    public void NativeCodeEchoAfterHandoffIsDrainedWithoutRetainingTerminalText()
    {
        var parser = new ClaudeCodeAuthenticationTerminal();
        parser.Append(Header);
        parser.Append("synthetic-code#owned-state\nLogin successful.\n");
        var text = typeof(ClaudeCodeAuthenticationTerminal).GetField("_text", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.Empty(((StringBuilder)text!.GetValue(parser)!).ToString());
        Assert.Equal(NativeUrl, parser.VerificationUrl);
        Assert.Equal("owned-state", parser.AuthorizationState);
    }

    [Theory]
    [InlineData("http://claude.com/cai/oauth/authorize?state=owned")]
    [InlineData("https://user:password@claude.com/cai/oauth/authorize?state=owned")]
    [InlineData("https://claude.com/cai/oauth/authorize")]
    [InlineData("https://claude.com/cai/oauth/authorize?state=")]
    [InlineData("https://claude.com/cai/oauth/authorize?state=one&state=two")]
    [InlineData("https://claude.com/cai/oauth/authorize?state=owned#fragment")]
    [InlineData("https://claude.com/cai/oauth/authorize?state=%0A")]
    [InlineData("https://claude.com/cai/oauth/authorize?state=%23")]
    [InlineData("https://example.com/cai/oauth/authorize?state=owned")]
    [InlineData("https://claude.com/other/path?state=owned")]
    [InlineData("https://claude.com:8443/cai/oauth/authorize?state=owned")]
    [InlineData("https://platform.claude.com/oauth/authorize?state=owned")]
    public void InvalidNativeHandoffFailsClosed(string url)
    {
        var parser = new ClaudeCodeAuthenticationTerminal();
        Assert.Throws<ProviderProtocolException>(() => parser.Append(
            "If the browser didn't open, visit: " + url + "\nPaste code here if prompted > "));
    }

    [Fact]
    public void NativeTerminalHasACumulativeBoundAndRejectsControlBytes()
    {
        var parser = new ClaudeCodeAuthenticationTerminal();
        parser.Append(new string('a', 65_536));
        Assert.Throws<ProviderProtocolException>(() => parser.Append("a"));
        Assert.Throws<ProviderProtocolException>(() => new ClaudeCodeAuthenticationTerminal().Append("\u0000"));
    }

    private sealed class Fixture : IDisposable
    {
        internal string Home { get; } = Path.Combine(Path.GetTempPath(), "harness-claude-auth-" + Guid.NewGuid().ToString("N"));
        internal List<ProcessStartInfo> Starts { get; } = [];
        internal List<string> Commands { get; } = [];
        internal string Version { get; init; } = ClaudeCodeSettings.DefaultRequiredVersion;
        internal string? StatusPayload { get; init; }
        internal int? StatusExit { get; init; }
        internal bool Authenticated { get; set; }
        internal bool AuthenticateOnInput { get; init; }
        internal bool HoldKill { get; init; }
        internal bool HoldErrorDrain { get; init; }
        internal Action? OnLoginStart { get; set; }
        internal Exception? LoginStartFailure { get; init; }
        internal Func<ProcessStartInfo, IClaudeCodeAuthenticationProcess>? FactoryOverride { get; set; }
        internal ScriptedProcess? Login { get; private set; }

        internal ClaudeCodeAccountService Service(TimeSpan? cleanup = null, TimeSpan? lifetime = null,
            ClaudeCodeAccountAdmission? admission = null, TimeSpan? command = null, TimeProvider? clock = null) => new(
            new ClaudeCodeSettings("/synthetic/claude", Home, ClaudeCodeSettings.DefaultRequiredVersion), clock ?? TimeProvider.System,
            admission ?? new ClaudeCodeAccountAdmission(), Start, commandTimeout: command, cleanupTimeout: cleanup, loginLifetime: lifetime);

        private IClaudeCodeAuthenticationProcess Start(ProcessStartInfo start)
        {
            Starts.Add(start);
            var command = string.Join(' ', start.ArgumentList);
            Commands.Add(command);
            if (FactoryOverride is not null) return FactoryOverride(start);
            if (command == "--version") return ScriptedProcess.Completed(Version + "\n", 0);
            if (command == "auth status") return ScriptedProcess.Completed(StatusPayload ?? (Authenticated
                ? "{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"email\":\"synthetic@example.test\",\"subscriptionType\":\"max\"}"
                : "{\"loggedIn\":false,\"authMethod\":\"none\"}"), StatusExit ?? (Authenticated ? 0 : 1));
            Assert.Equal("auth login", command);
            if (LoginStartFailure is not null) throw LoginStartFailure;
            Login = new ScriptedProcess(Header) { HoldKill = HoldKill, HoldErrorDrain = HoldErrorDrain };
            if (AuthenticateOnInput) Login.Input.OnFlush = () => { Authenticated = true; Login.Finish(0); };
            OnLoginStart?.Invoke();
            return Login;
        }

        public void Dispose()
        {
            Login?.Finish(137);
            Login?.ReleaseErrorDrain();
            if (Directory.Exists(Home)) Directory.Delete(Home, true);
        }
    }

    private sealed class ScriptedProcess : IClaudeCodeAuthenticationProcess
    {
        private readonly Pipe _output = new(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: long.MaxValue, resumeWriterThreshold: long.MaxValue));
        private readonly Pipe _error = new(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: long.MaxValue, resumeWriterThreshold: long.MaxValue));
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CapturingInput Input { get; } = new();
        internal bool HoldKill { get; init; }
        internal bool HoldErrorDrain { get; init; }
        internal int KillCount { get; private set; }
        internal bool Disposed { get; private set; }
        internal TaskCompletionSource DisposedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Stream StandardInput => Input;
        public Stream StandardOutput { get; }
        public Stream StandardError { get; }
        public int? ExitCode { get; private set; }

        internal ScriptedProcess(string initialOutput)
        {
            StandardOutput = _output.Reader.AsStream();
            StandardError = _error.Reader.AsStream();
            _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(initialOutput)).GetAwaiter().GetResult();
        }

        internal static ScriptedProcess Completed(string output, int code)
        {
            var process = new ScriptedProcess(output);
            process.Finish(code);
            return process;
        }

        internal void Finish(int code)
        {
            if (_exited.Task.IsCompleted) return;
            ExitCode = code;
            _output.Writer.Complete();
            if (!HoldErrorDrain) _error.Writer.Complete();
            _exited.TrySetResult();
        }

        internal async Task WriteErrorAsync(string output) =>
            await _error.Writer.WriteAsync(Encoding.UTF8.GetBytes(output));
        internal async Task WriteOutputAsync(byte[] output) => await _output.Writer.WriteAsync(output);
        internal void ReleaseErrorDrain() => _error.Writer.Complete();

        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exited.Task.WaitAsync(cancellationToken);
        public void Kill() { KillCount++; if (!HoldKill) Finish(137); }
        public ValueTask DisposeAsync() { Disposed = true; DisposedSignal.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private sealed class CapturingInput : MemoryStream
    {
        internal Action? OnFlush { get; set; }
        internal Func<Task>? OnFlushAsync { get; set; }
        internal Func<CancellationToken, Task>? OnWriteAsync { get; set; }
        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Text => Encoding.UTF8.GetString(ToArray());
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            // Publish readiness after the fixture registered its cancellation
            // callback, so disposal exercises that callback on every schedule.
            var pending = OnWriteAsync?.Invoke(cancellationToken);
            WriteStarted.TrySetResult();
            if (pending is not null) await pending;
        }
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OnFlush?.Invoke();
            if (OnFlushAsync is not null) await OnFlushAsync();
        }
    }

    private sealed class FailingDecoderEncoding : UTF8Encoding
    {
        public override Decoder GetDecoder() => throw new IOException("Synthetic redirect decoder construction failure.");
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now += duration;
    }
}
