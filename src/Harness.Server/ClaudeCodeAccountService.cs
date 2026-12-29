using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal interface IClaudeCodeAccountService
{
    Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(CancellationToken cancellationToken = default);
    Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken = default);
    Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(string loginId, TimeSpan wait,
        CancellationToken cancellationToken = default);
    Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(string loginId,
        CancellationToken cancellationToken = default);
    Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(string loginId, string authorizationCode,
        CancellationToken cancellationToken = default);
    Task EraseAccountAsync(CancellationToken cancellationToken = default) =>
        throw new UnsupportedProviderCapabilityException(ClaudeCodeProviderAdapter.ProviderTypeName, "Account erasure");
    Task<long?> FenceExternalSignInAsync(CancellationToken cancellationToken = default) =>
        throw new UnsupportedProviderCapabilityException(ClaudeCodeProviderAdapter.ProviderTypeName, "A sign-in fence");
    void ReleaseExternalSignInFence(long generation) =>
        throw new UnsupportedProviderCapabilityException(ClaudeCodeProviderAdapter.ProviderTypeName, "A sign-in fence");
}

internal interface IClaudeCodeAuthenticationProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void Kill();
}

internal sealed class ClaudeCodeAuthenticationStartupException(
    IClaudeCodeAuthenticationProcess process, Exception cause, int? associatedProcessId = null) : ProviderUnavailableException(
        "Claude native startup failed after a process-start attempt.", cause)
{
    internal IClaudeCodeAuthenticationProcess Process { get; } = process;
    internal int? AssociatedProcessId { get; } = associatedProcessId;
    internal bool ContainmentVerified { get; set; }
}

// One workspace account, owned by the native CLI. The gate spans login, native
// credential publication, and the fresh status probe; no successor can write the
// account home until its predecessor has actually terminated and drained IO.
internal sealed class ClaudeCodeAccountService(
    ClaudeCodeSettings settings,
    TimeProvider timeProvider,
    ClaudeCodeAccountAdmission accountAdmission,
    Func<ProcessStartInfo, IClaudeCodeAuthenticationProcess>? processFactory = null,
    TimeSpan? commandTimeout = null,
    TimeSpan? cleanupTimeout = null,
    TimeSpan? loginLifetime = null) : IClaudeCodeAccountService, IAsyncDisposable
{
    internal const int MaxAuthorizationCodeLength = 4_096;
    private const int MaxOutputBytes = 65_536;
    private const int MaxRetainedSessions = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Func<ProcessStartInfo, IClaudeCodeAuthenticationProcess> _processFactory = processFactory ?? StartProcess;
    private readonly TimeSpan _commandTimeout = Positive(commandTimeout, TimeSpan.FromSeconds(30));
    private readonly TimeSpan _cleanupTimeout = Positive(cleanupTimeout, TimeSpan.FromSeconds(30));
    private readonly TimeSpan _loginLifetime = Positive(loginLifetime, TimeSpan.FromMinutes(15));
    private readonly ClaudeCodeAccountAdmission _accountAdmission = accountAdmission;
    private readonly SemaphoreSlim _nativeAccountGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _stateGate = new();
    private readonly Dictionary<string, LoginSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<IClaudeCodeAuthenticationProcess, PendingSettlement> _unsettled = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;
    private bool _quarantined;
    private Task? _disposeTask;

    // Every run's continuation-scope check reads the native status (two native spawns
    // under the one native account gate, about 0.4-0.7 s together on the audit host).
    // Serialized, the k-th of k concurrent callers waited k reads within its own 30 s
    // budget, so a burst of runs could fail as "unavailable" although the account was
    // fine. Concurrent callers now share the one read in flight: its result reflects the
    // native state after each joined caller arrived, and no login or account change can
    // interleave with it (both need the gate and the exclusive account admission).
    private Task<ProviderAuthenticationStatus>? _statusRead;

    /// <summary>Sign-ins still open, each of which pins the Pod (spec 13.3) until it settles or expires.</summary>
    internal int PendingLoginCount { get { lock (_stateGate) return _sessions.Values.Count(session => !session.Completion.Task.IsCompleted); } }
    /// <summary>Login processes whose retirement is not yet proved: possibly live credential writers.</summary>
    internal int UnsettledWriterCount { get { lock (_stateGate) return _unsettled.Count; } }

    public async Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(CancellationToken cancellationToken = default)
    {
        CheckAvailable();
        Task<ProviderAuthenticationStatus> shared;
        lock (_stateGate) shared = _statusRead ??= ReadSharedAuthenticationAsync();
        return await shared.WaitAsync(cancellationToken);
    }

    private async Task<ProviderAuthenticationStatus> ReadSharedAuthenticationAsync()
    {
        await Task.Yield();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            timeout.CancelAfter(_commandTimeout);
            try
            {
                await _nativeAccountGate.WaitAsync(timeout.Token);
                try
                {
                    CheckAvailable();
                    using var reader = await _accountAdmission.AcquireSharedAsync(timeout.Token);
                    await VerifyVersionAsync(timeout.Token);
                    return await ReadNativeStatusAsync(timeout.Token);
                }
                finally { _nativeAccountGate.Release(); }
            }
            catch (OperationCanceledException)
            {
                throw Unavailable();
            }
            catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or DecoderFallbackException)
            {
                throw Unavailable(exception);
            }
        }
        finally
        {
            lock (_stateGate) _statusRead = null;
        }
    }

    /// <summary>
    /// The same gate and exclusive lease as a sign-in, so a pending login refuses it and running turns hold it off until the wait
    /// runs out. The durable marker precedes the deletion: an interruption reads back as unresolved.
    /// </summary>
    public async Task EraseAccountAsync(CancellationToken cancellationToken = default)
    {
        CheckAvailable();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_nativeAccountGate.Wait(0))
            throw new ProviderAuthenticationCapacityException(new InvalidOperationException("A native Claude account operation is active."));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            timeout.CancelAfter(_commandTimeout);
            IDisposable writer;
            try { writer = await _accountAdmission.AcquireExclusiveAsync(timeout.Token); }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && !_shutdown.IsCancellationRequested)
            {
                throw new ProviderAuthenticationCapacityException(exception);
            }
            using (writer)
            {
                settings.PrepareHome();
                _accountAdmission.BeginManagedLogin();
                try { NativeHomeErasure.Erase(settings.HomePath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _accountAdmission.LeaveManagedLoginUnresolved();
                    throw new ProviderUnavailableException("The Claude account could not be completely erased. Sign in or try again.", exception);
                }
                _accountAdmission.CompleteManagedLogin();
            }
        }
        finally { _nativeAccountGate.Release(); }
    }

    /// <summary>
    /// A sign-in is about to run in another Pod on this home (OD9). Every Claude process here holds a shared lease until it settles, so taking the
    /// exclusive one proves none is left, and the durable mark written under it is what each later admission reads. The lease is not kept: the mark
    /// is the fence, and it needs no live connection or later call from anyone to hold. Returns the generation it fenced, or null if already unresolved.
    /// </summary>
    public async Task<long?> FenceExternalSignInAsync(CancellationToken cancellationToken = default)
    {
        CheckAvailable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        timeout.CancelAfter(_commandTimeout);
        try
        {
            await _nativeAccountGate.WaitAsync(timeout.Token);
            try
            {
                using var writer = await _accountAdmission.AcquireExclusiveAsync(timeout.Token);
                return _accountAdmission.FenceExternalSignIn();
            }
            finally { _nativeAccountGate.Release(); }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            throw new ProviderAuthenticationCapacityException(exception);
        }
    }

    public void ReleaseExternalSignInFence(long generation) => _accountAdmission.ReleaseExternalSignInFence(generation);

    public async Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken = default)
    {
        CheckAvailable();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_nativeAccountGate.Wait(0))
            throw new ProviderAuthenticationCapacityException(new InvalidOperationException("A native Claude account operation is active."));
        LoginSession? session = null;
        IClaudeCodeAuthenticationProcess? startedProcess = null;
        IDisposable? writer = null;
        var possibleCredentialWrite = false;
        var published = false;
        try
        {
            CheckAvailable();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            timeout.CancelAfter(_commandTimeout);
            try { writer = await _accountAdmission.AcquireExclusiveAsync(timeout.Token); }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && !_shutdown.IsCancellationRequested)
            {
                throw new ProviderAuthenticationCapacityException(exception);
            }
            await VerifyVersionAsync(timeout.Token);
            lock (_stateGate) RetireOldSessions();
            CheckAvailable();
            var launch = settings.StartInfo(["auth", "login"]);
            _accountAdmission.BeginManagedLogin();
            possibleCredentialWrite = true;
            startedProcess = await StartOwnedAsync(launch);
            session = new LoginSession(NewLoginId(), timeProvider.GetUtcNow().Add(_loginLifetime), startedProcess, writer);
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _sessions.Add(session.Id, session);
                // Disposal cannot observe a published session without its real
                // owned operation. The observer owns admission from this point.
                session.Operation = ObserveLoginAsync(session);
                published = true;
            }
            try { return await session.Challenge.Task.WaitAsync(timeout.Token); }
            catch
            {
                RequestStop(session, ProviderAuthenticationCompletionState.Cancelled);
                await session.Operation;
                cancellationToken.ThrowIfCancellationRequested();
                throw Unavailable();
            }
        }
        catch (Exception exception)
        {
            // Once published, ObserveLoginAsync exclusively owns this admission.
            if (!published)
            {
                if (possibleCredentialWrite) _accountAdmission.LeaveManagedLoginUnresolved();
                if (possibleCredentialWrite && startedProcess is null
                    && exception is not ClaudeCodeAuthenticationStartupException { ContainmentVerified: true })
                    Quarantine(); // No returned ownership proves whether a failed spawn left a native writer.
                if (startedProcess is not null)
                {
                    var exit = startedProcess.WaitForExitAsync(CancellationToken.None);
                    var drains = Task.WhenAll(DrainBoundedAsync(startedProcess.StandardOutput), DrainBoundedAsync(startedProcess.StandardError));
                    var contained = false;
                    try { await ContainAsync(startedProcess, exit, drains); contained = true; }
                    catch (Exception cleanupFailure)
                    {
                        Quarantine();
                        exception = Unavailable(new AggregateException(exception, cleanupFailure));
                    }
                    try
                    {
                        if (contained) await startedProcess.DisposeAsync();
                        else RetainUnsettled(startedProcess, exit, drains, false);
                    }
                    catch (Exception cleanupFailure)
                    {
                        Quarantine();
                        RetainUnsettled(startedProcess, exit, drains, false);
                        exception = Unavailable(new AggregateException(exception, cleanupFailure));
                    }
                }
                writer?.Dispose();
                _nativeAccountGate.Release();
            }
            if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested
                || exception is IOException or System.ComponentModel.Win32Exception or DecoderFallbackException)
                throw Unavailable(exception);
            ExceptionDispatchInfo.Capture(exception).Throw();
            throw;
        }
    }

    public async Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(string loginId, TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        if (wait < TimeSpan.Zero || wait > TimeSpan.FromSeconds(25)) throw new ArgumentOutOfRangeException(nameof(wait));
        var session = Find(loginId);
        if (timeProvider.GetUtcNow() >= session.ExpiresAt && !session.Completion.Task.IsCompleted)
            RequestStop(session, ProviderAuthenticationCompletionState.Expired);
        if (wait > TimeSpan.Zero && !session.Completion.Task.IsCompleted)
        {
            await Task.WhenAny(session.Completion.Task, Task.Delay(wait, timeProvider, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }
        return session.Completion.Task.IsCompleted
            ? await session.Completion.Task : new(ProviderAuthenticationCompletionState.Pending, session.ExpiresAt);
    }

    public async Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(string loginId,
        CancellationToken cancellationToken = default)
    {
        var session = Find(loginId);
        // Caller disconnect only stops waiting. The owned operation must still
        // kill/reap/drain before its account-writer admission can be released.
        RequestStop(session, timeProvider.GetUtcNow() >= session.ExpiresAt
            ? ProviderAuthenticationCompletionState.Expired : ProviderAuthenticationCompletionState.Cancelled);
        return await session.Completion.Task.WaitAsync(cancellationToken);
    }

    public async Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(string loginId, string authorizationCode,
        CancellationToken cancellationToken = default)
    {
        var session = Find(loginId);
        await session.InputGate.WaitAsync(cancellationToken);
        var ownsInputGate = true;
        try
        {
            if (session.Completion.Task.IsCompleted) return await session.Completion.Task;
            if (session.InputRetiring || session.Stop.IsCancellationRequested || timeProvider.GetUtcNow() >= session.ExpiresAt)
            {
                if (!session.InputRetiring)
                    RequestStop(session, timeProvider.GetUtcNow() >= session.ExpiresAt
                        ? ProviderAuthenticationCompletionState.Expired : ProviderAuthenticationCompletionState.Cancelled);
                ownsInputGate = false;
                session.InputGate.Release();
                return await session.Completion.Task.WaitAsync(cancellationToken);
            }
            if (!session.Challenge.Task.IsCompletedSuccessfully || session.Submitted)
                throw new ProviderAuthenticationCodeRejectedException();
            ClaudeCodeAuthenticationTerminal.ValidateCode(authorizationCode, session.Terminal.AuthorizationState!);
            var bytes = StrictUtf8.GetBytes(authorizationCode + "\n");
            try
            {
                // Never retain the pasted authorization code in session state,
                // logs, provider configuration, or the database.
                session.Submitted = true;
                using var inputTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stop.Token);
                inputTimeout.CancelAfter(_commandTimeout);
                await session.Process.StandardInput.WriteAsync(bytes, inputTimeout.Token);
                await session.Process.StandardInput.FlushAsync(inputTimeout.Token);
            }
            catch (Exception exception)
            {
                RequestStop(session, ProviderAuthenticationCompletionState.Cancelled);
                if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested
                    || exception is IOException or ObjectDisposedException)
                    throw Unavailable(exception);
                throw;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return await PollAuthenticationAsync(loginId, TimeSpan.Zero, cancellationToken);
        }
        finally { if (ownsInputGate) session.InputGate.Release(); }
    }

    private async Task ObserveLoginAsync(LoginSession session)
    {
        var output = PumpTerminalAsync(session);
        var errors = DrainBoundedAsync(session.Process.StandardError);
        var drains = Task.WhenAll(output, errors);
        var exit = session.Process.WaitForExitAsync(CancellationToken.None);
        using var lifetime = new CancellationTokenSource();
        var expiry = Task.Delay(_loginLifetime, timeProvider, lifetime.Token);
        var stop = Task.Delay(Timeout.InfiniteTimeSpan, session.Stop.Token);
        var outputFailure = FailureOnlyAsync(output, lifetime.Token);
        var errorFailure = FailureOnlyAsync(errors, lifetime.Token);
        var terminal = ProviderAuthenticationCompletionState.Unavailable;
        var contained = false;
        try
        {
            var first = await Task.WhenAny(exit, outputFailure, errorFailure, expiry, stop);
            if (first == outputFailure || first == errorFailure) await first;
            if (first != exit)
            {
                terminal = first == expiry ? ProviderAuthenticationCompletionState.Expired : session.RequestedStopState;
                await ContainAsync(session.Process, exit, drains);
                contained = true;
            }
            else
            {
                await exit;
                await drains.WaitAsync(_cleanupTimeout);
                contained = true;
                // An exit and a stop request can complete together; which one WhenAny
                // observes first is scheduling. A requested stop decides the outcome.
                terminal = session.Stop.IsCancellationRequested
                    ? session.RequestedStopState : ProviderAuthenticationCompletionState.Failed;
            }
            // A native success racing cancellation wins. Its published account
            // is preserved and freshly read before reporting success.
            if (session.Process.ExitCode == 0)
            {
                using var statusTimeout = new CancellationTokenSource(_commandTimeout);
                if ((await ReadNativeStatusAsync(statusTimeout.Token)).Authenticated)
                {
                    terminal = ProviderAuthenticationCompletionState.Succeeded;
                }
                else terminal = ProviderAuthenticationCompletionState.Failed;
            }
        }
        catch
        {
            terminal = ProviderAuthenticationCompletionState.Unavailable;
            if (!contained)
            {
                try { await ContainAsync(session.Process, exit, drains); contained = true; }
                catch { Quarantine(); }
            }
        }
        finally
        {
            lifetime.Cancel();
            session.RetireInput();
            var input = JoinInputAsync(session);
            var allIo = Task.WhenAll(drains, input);
            if (contained)
            {
                try { await input.WaitAsync(_cleanupTimeout); }
                catch { Quarantine(); contained = false; terminal = ProviderAuthenticationCompletionState.Unavailable; }
            }
            if (contained)
            {
                try { await session.Process.DisposeAsync(); }
                catch
                {
                    Quarantine();
                    RetainUnsettled(session.Process, exit, allIo, false);
                    terminal = ProviderAuthenticationCompletionState.Unavailable;
                }
            }
            else RetainUnsettled(session.Process, exit, allIo, true);
            if (session.CancellationFailure is not null) terminal = ProviderAuthenticationCompletionState.Unavailable;
            if (terminal == ProviderAuthenticationCompletionState.Succeeded)
            {
                try { _accountAdmission.CompleteManagedLogin(); }
                catch { Quarantine(); terminal = ProviderAuthenticationCompletionState.Unavailable; }
            }
            if (terminal != ProviderAuthenticationCompletionState.Succeeded)
                _accountAdmission.LeaveManagedLoginUnresolved();
            // Fail closed if physical cleanup could not be established. The
            // quarantined service refuses every subsequent native operation.
            if (contained) _nativeAccountGate.Release();
            else Quarantine();
            session.AccountWriter.Dispose();
            session.Challenge.TrySetException(Unavailable());
            session.Completion.TrySetResult(new(terminal, session.ExpiresAt));
        }
    }

    private async Task PumpTerminalAsync(LoginSession session)
    {
        using var reader = new StreamReader(session.Process.StandardOutput, StrictUtf8, false, 1_024, true);
        var buffer = new char[1_024];
        int count;
        while ((count = await reader.ReadAsync(buffer)) != 0)
        {
            session.Terminal.Append(buffer.AsSpan(0, count));
            if (session.Terminal.VerificationUrl is { } url)
                session.Challenge.TrySetResult(new(session.Id, url, null, session.ExpiresAt,
                    ProviderAuthenticationFlowKind.BrowserAuthorizationCode));
        }
    }

    private static async Task JoinInputAsync(LoginSession session)
    {
        await session.InputGate.WaitAsync();
        session.InputGate.Release();
    }

    private async Task VerifyVersionAsync(CancellationToken cancellationToken)
    {
        var result = await RunCommandAsync(["--version"], cancellationToken);
        if (result.ExitCode != 0 || result.Output.Trim() != settings.RequiredVersion)
            throw new ProviderUnavailableException("The configured Claude native binary version is not supported.");
    }

    private async Task<ProviderAuthenticationStatus> ReadNativeStatusAsync(CancellationToken cancellationToken)
    {
        var result = await RunCommandAsync(["auth", "status"], cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(result.Output, new JsonDocumentOptions { MaxDepth = 16 });
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.EnumerateObject().Any(property =>
                    !ConfigurationJson.TryReadPropertyName(property, out var name) || !names.Add(name!)))
                throw new ProviderProtocolException("Claude returned ambiguous native authentication JSON.");
            return ProviderResultContract.Validate(ClaudeCodeProtocol.Authentication(document.RootElement, result.ExitCode));
        }
        catch (JsonException) { throw new ProviderProtocolException("Claude returned invalid native authentication JSON."); }
    }

    private async Task<(string Output, int ExitCode)> RunCommandAsync(IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var process = await StartOwnedAsync(settings.StartInfo(arguments));
        var output = ReadBoundedAsync(process.StandardOutput);
        var errors = DrainBoundedAsync(process.StandardError);
        var drains = Task.WhenAll(output, errors);
        var exit = process.WaitForExitAsync(CancellationToken.None);
        var contained = false;
        Exception? failure = null;
        (string Output, int ExitCode) result = default;
        try
        {
            await Task.WhenAll(exit, drains).WaitAsync(cancellationToken);
            contained = true;
            result = (StrictUtf8.GetString(await output), process.ExitCode ?? throw Unavailable());
        }
        catch (Exception exception)
        {
            failure = exception;
            try { await ContainAsync(process, exit, drains); contained = true; }
            catch (Exception cleanupFailure)
            {
                Quarantine();
                failure = Unavailable(new AggregateException(exception, cleanupFailure));
            }
        }
        finally
        {
            try
            {
                if (contained) await process.DisposeAsync();
                else RetainUnsettled(process, exit, drains, false);
            }
            catch (Exception cleanupFailure)
            {
                Quarantine();
                RetainUnsettled(process, exit, drains, false);
                failure = Unavailable(failure is null ? cleanupFailure : new AggregateException(failure, cleanupFailure));
            }
            if (!contained) Quarantine();
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }

    private static async Task FailureOnlyAsync(Task operation, CancellationToken cancellationToken)
    {
        await operation;
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private async Task<IClaudeCodeAuthenticationProcess> StartOwnedAsync(ProcessStartInfo launch)
    {
        try { return _processFactory(launch); }
        catch (ClaudeCodeAuthenticationStartupException failure)
        {
            // Redirect construction can throw after spawning/associating a
            // child. The factory's retained owner exists before that attempt.
            // No protocol IO consumer has been started before ownership returns.
            Task exit;
            try { exit = failure.Process.WaitForExitAsync(CancellationToken.None); }
            catch (Exception waitFailure) { exit = Task.FromException(waitFailure); }
            try
            {
                await ContainAsync(failure.Process, exit, Task.CompletedTask);
                await failure.Process.DisposeAsync();
                failure.ContainmentVerified = true;
            }
            catch (Exception cleanupFailure)
            {
                Quarantine();
                RetainUnsettled(failure.Process, exit, Task.CompletedTask, false);
                throw Unavailable(new AggregateException(failure, cleanupFailure));
            }
            throw;
        }
        catch
        {
            // An attempted factory call without returned ownership carries no
            // physical no-child proof, including finite version/status calls.
            Quarantine();
            throw;
        }
    }

    private void RetainUnsettled(IClaudeCodeAuthenticationProcess process, Task exit, Task drains, bool releaseNativeGate)
    {
        PendingSettlement pending;
        lock (_stateGate)
        {
            if (_unsettled.ContainsKey(process)) return;
            pending = new(process, exit, drains, releaseNativeGate);
            _unsettled.Add(process, pending);
        }
        _ = SettleWhenFinishedAsync(pending);
    }

    private async Task SettleWhenFinishedAsync(PendingSettlement pending)
    {
        try
        {
            await pending.Exit;
            try { await pending.Drains; }
            catch when (pending.Drains.IsCompleted) { /* A completed IO failure has no pending reader. */ }
            await SettlePendingAsync(pending, false);
        }
        catch (Exception failure)
        {
            pending.RecordFailure(failure);
            Quarantine();
        }
    }

    private async Task SettlePendingAsync(PendingSettlement pending, bool retryContainment)
    {
        await pending.CleanupGate.WaitAsync();
        try
        {
            if (pending.Settled) return;
            if (retryContainment)
                await ContainAsync(pending.Process, pending.Process.WaitForExitAsync(CancellationToken.None), pending.Drains);
            await pending.Process.DisposeAsync();
            pending.Settled = true;
            lock (_stateGate) _unsettled.Remove(pending.Process);
            if (pending.ReleaseNativeGate) _nativeAccountGate.Release();
        }
        finally { pending.CleanupGate.Release(); }
    }

    private async Task ContainAsync(IClaudeCodeAuthenticationProcess process, Task exit, Task drains)
    {
        try
        {
            if (!exit.IsCompleted) process.Kill();
            await exit.WaitAsync(_cleanupTimeout);
            // Closing all writers is required, including a child retaining a
            // redirected pipe. Parent exit alone does not establish cleanup.
            try { await drains.WaitAsync(_cleanupTimeout); }
            catch when (drains.IsCompleted) { /* A completed read failure retains no pending reader. */ }
        }
        catch { Quarantine(); throw Unavailable(); }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream)
    {
        using var output = new MemoryStream();
        var buffer = new byte[1_024];
        int count;
        while ((count = await stream.ReadAsync(buffer)) != 0)
        {
            if (count > MaxOutputBytes - output.Length)
                throw new ProviderProtocolException("Claude native authentication output exceeded its bound.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static async Task DrainBoundedAsync(Stream stream)
    {
        var buffer = new byte[1_024];
        var total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer)) != 0)
        {
            if (count > MaxOutputBytes - total)
                throw new ProviderProtocolException("Claude native authentication output exceeded its bound.");
            total += count;
        }
    }

    private LoginSession Find(string loginId)
    {
        if (string.IsNullOrEmpty(loginId) || loginId.Length > 256 || !TextBounds.IsPersistable(loginId))
            throw new ProviderAuthenticationSessionNotFoundException(new KeyNotFoundException());
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sessions.TryGetValue(loginId, out var session))
                throw new ProviderAuthenticationSessionNotFoundException(new KeyNotFoundException());
            return session;
        }
    }

    private void RetireOldSessions()
    {
        foreach (var session in _sessions.Values.Where(item => item.Completion.Task.IsCompleted && item.ExpiresAt <= timeProvider.GetUtcNow()).ToArray())
            _sessions.Remove(session.Id);
        if (_sessions.Count >= MaxRetainedSessions)
        {
            var oldest = _sessions.Values.Where(item => item.Completion.Task.IsCompleted).MinBy(item => item.ExpiresAt);
            if (oldest is null) throw new ProviderAuthenticationCapacityException(new InvalidOperationException("Native login retention is full."));
            _sessions.Remove(oldest.Id);
        }
    }

    private void CheckAvailable()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_quarantined || _accountAdmission.IsQuarantined) throw Unavailable();
        }
    }

    private void Quarantine()
    {
        _accountAdmission.Quarantine();
        lock (_stateGate) _quarantined = true;
    }

    private Exception? RequestStop(LoginSession session, ProviderAuthenticationCompletionState state)
    {
        try { session.RequestStop(state); }
        catch (Exception failure)
        {
            session.RecordCancellationFailure(failure);
            Quarantine();
        }
        return session.CancellationFailure;
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource owner;
        LoginSession[] sessions;
        lock (_stateGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = owner.Task;
            sessions = _sessions.Values.ToArray();
        }
        // Native stream cancellation callbacks can throw or reenter. Publish
        // ownership under the gate; invoke every callback and join outside it.
        _ = DisposeCoreAsync(owner, sessions);
        return new(owner.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource owner, LoginSession[] sessions)
    {
        List<Exception> failures = [];
        try
        {
            try { await _shutdown.CancelAsync(); }
            catch (Exception failure) { Quarantine(); failures.Add(failure); }
            foreach (var session in sessions)
            {
                if (RequestStop(session, ProviderAuthenticationCompletionState.Cancelled) is { } failure)
                    failures.Add(failure);
            }
            try { await Task.WhenAll(sessions.Select(item => item.Operation)); }
            catch (Exception failure) { Quarantine(); failures.Add(failure); }
            PendingSettlement[] unsettled;
            lock (_stateGate) unsettled = _unsettled.Values.ToArray();
            foreach (var pending in unsettled)
            {
                if (pending.Failure is { } earlierFailure) failures.Add(earlierFailure);
                try { await SettlePendingAsync(pending, true); }
                catch (Exception failure) { Quarantine(); failures.Add(failure); }
            }
            // A finite status/version command can also own this gate; failed
            // physical cleanup remains quarantined rather than a false join.
            if (_accountAdmission.IsQuarantined)
                failures.Add(Unavailable());
            else if (!await _nativeAccountGate.WaitAsync(_commandTimeout + _cleanupTimeout))
            {
                Quarantine();
                failures.Add(Unavailable());
            }
            else _nativeAccountGate.Release();
            if (failures.Count == 0) owner.TrySetResult();
            else owner.TrySetException(Unavailable(new AggregateException(failures)));
        }
        catch (Exception failure) { Quarantine(); owner.TrySetException(Unavailable(failure)); }
    }

    private static TimeSpan Positive(TimeSpan? supplied, TimeSpan fallback) => supplied is null ? fallback
        : supplied > TimeSpan.Zero ? supplied.Value : throw new ArgumentOutOfRangeException(nameof(supplied));
    private static string NewLoginId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static ProviderUnavailableException Unavailable(Exception? inner = null) => new("Claude native authentication is unavailable.", inner);

    internal static IClaudeCodeAuthenticationProcess StartProcess(ProcessStartInfo start)
    {
        var process = new Process { StartInfo = start };
        // Allocate the ownership wrapper before starting a child, so allocation
        // failure cannot strand a successfully started process without an owner.
        var native = new NativeProcess(process);
        try
        {
            NativeProcessSignals.Stamp(start);
            if (!process.Start()) throw Unavailable();
            native.MarkStarted();
            return native;
        }
        catch (Exception failure)
        {
            int? associated = null;
            try { if (process.Id > 0) associated = process.Id; }
            catch (InvalidOperationException) { /* Missing association is not physical no-child evidence. */ }
            throw new ClaudeCodeAuthenticationStartupException(native, failure, associated);
        }
    }

    private sealed class NativeProcess(Process process) : IClaudeCodeAuthenticationProcess
    {
        private readonly object _streamGate = new();
        private StreamWriter? _input;
        private StreamReader? _output;
        private StreamReader? _error;
        private bool _started;
        private Task? _disposal;

        internal void MarkStarted() { lock (_streamGate) _started = true; }
        public Stream StandardInput
        {
            get { lock (_streamGate) { ObjectDisposedException.ThrowIf(_disposal is not null, this); return (_input ??= process.StandardInput).BaseStream; } }
        }
        public Stream StandardOutput
        {
            get { lock (_streamGate) { ObjectDisposedException.ThrowIf(_disposal is not null, this); return (_output ??= process.StandardOutput).BaseStream; } }
        }
        public Stream StandardError
        {
            get { lock (_streamGate) { ObjectDisposedException.ThrowIf(_disposal is not null, this); return (_error ??= process.StandardError).BaseStream; } }
        }
        public int? ExitCode => process.HasExited ? process.ExitCode : null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);
        public void Kill() { if (!process.HasExited) _ = NativeProcessSignals.KillTree(process); }
        public ValueTask DisposeAsync()
        {
            lock (_streamGate) return new(_disposal ??= DisposeOwnedStreamsAsync());
        }

        private async Task DisposeOwnedStreamsAsync()
        {
            // Process.Dispose leaves publicly exposed redirected readers/writers
            // open. This owner closes every initialized stream after all actual
            // child and managed IO consumers have joined at the account boundary.
            List<Exception> failures = [];
            Capture(() => _input ??= process.StandardInput);
            Capture(() => _output ??= process.StandardOutput);
            Capture(() => _error ??= process.StandardError);
            if (_input is not null) await CloseAsync(_input.DisposeAsync);
            if (_output is not null) Close(_output.Dispose);
            if (_error is not null) Close(_error.Dispose);
            Close(process.Dispose);
            if (failures.Count != 0)
                throw new ProviderUnavailableException("Claude native redirected-stream cleanup failed.", new AggregateException(failures));
            return;

            void Capture(Action capture)
            {
                try { capture(); }
                catch (InvalidOperationException) when (!_started) { /* Failed startup may leave a redirect uninitialized. */ }
                catch (Exception failure) { failures.Add(failure); }
            }
            void Close(Action close)
            {
                try { close(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            async Task CloseAsync(Func<ValueTask> close)
            {
                try { await close(); }
                catch (Exception failure) { failures.Add(failure); }
            }
        }
    }

    private sealed class PendingSettlement(IClaudeCodeAuthenticationProcess process, Task exit, Task drains,
        bool releaseNativeGate)
    {
        internal IClaudeCodeAuthenticationProcess Process { get; } = process;
        internal Task Exit { get; } = exit;
        internal Task Drains { get; } = drains;
        internal bool ReleaseNativeGate { get; } = releaseNativeGate;
        internal SemaphoreSlim CleanupGate { get; } = new(1, 1);
        internal bool Settled { get; set; }
        private Exception? _failure;
        internal Exception? Failure => Volatile.Read(ref _failure);
        internal void RecordFailure(Exception failure) => Interlocked.CompareExchange(ref _failure, failure, null);
    }

    private sealed class LoginSession(string id, DateTimeOffset expiresAt, IClaudeCodeAuthenticationProcess process,
        IDisposable accountWriter)
    {
        internal string Id { get; } = id;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal IClaudeCodeAuthenticationProcess Process { get; } = process;
        internal IDisposable AccountWriter { get; } = accountWriter;
        internal ClaudeCodeAuthenticationTerminal Terminal { get; } = new();
        internal CancellationTokenSource Stop { get; } = new();
        internal SemaphoreSlim InputGate { get; } = new(1, 1);
        internal TaskCompletionSource<ProviderAuthenticationChallenge> Challenge { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ProviderAuthenticationCompletion> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Operation { get; set; } = Task.CompletedTask;
        internal bool Submitted { get; set; }
        private int _inputRetiring;
        internal bool InputRetiring => Volatile.Read(ref _inputRetiring) != 0;
        internal void RetireInput() => Volatile.Write(ref _inputRetiring, 1);
        private int _stopReason;
        private Exception? _cancellationFailure;
        internal Exception? CancellationFailure => Volatile.Read(ref _cancellationFailure);
        internal void RecordCancellationFailure(Exception failure) => Interlocked.CompareExchange(ref _cancellationFailure, failure, null);
        internal ProviderAuthenticationCompletionState RequestedStopState => Volatile.Read(ref _stopReason) == 2
            ? ProviderAuthenticationCompletionState.Expired : ProviderAuthenticationCompletionState.Cancelled;
        internal void RequestStop(ProviderAuthenticationCompletionState state)
        {
            Interlocked.CompareExchange(ref _stopReason, state == ProviderAuthenticationCompletionState.Expired ? 2 : 1, 0);
            Stop.Cancel();
        }
    }
}

// Public pinned CLI terminal contract. ANSI styling/hyperlinks may span reads;
// only the native handoff URL is exposed. No stderr or arbitrary terminal text
// is copied to a browser response or persisted.
internal sealed class ClaudeCodeAuthenticationTerminal
{
    private const string UrlPrefix = "If the browser didn't open, visit:\n";
    private const string Prompt = "Paste code here if prompted > ";
    private const int MaximumCharacters = 65_536;
    private readonly StringBuilder _text = new();
    private EscapeState _escape;
    private int _characters;
    internal string? VerificationUrl { get; private set; }
    internal string? AuthorizationState { get; private set; }

    internal void Append(ReadOnlySpan<char> input)
    {
        if (input.Length > MaximumCharacters - _characters)
            throw Failure();
        _characters += input.Length;
        if (VerificationUrl is not null) return;
        foreach (var c in input)
        {
            switch (_escape)
            {
                case EscapeState.Escape:
                    _escape = c switch { '[' => EscapeState.Csi, ']' => EscapeState.Osc, _ => throw Failure() };
                    break;
                case EscapeState.Csi:
                    if (c is >= '@' and <= '~') _escape = EscapeState.None;
                    else if (c is < ' ' or > '?') throw Failure();
                    break;
                case EscapeState.Osc:
                    if (c == '\a') _escape = EscapeState.None;
                    else if (c == '\u001b') _escape = EscapeState.OscEscape;
                    break;
                case EscapeState.OscEscape:
                    if (c != '\\') throw Failure();
                    _escape = EscapeState.None;
                    break;
                default:
                    if (c == '\u001b') _escape = EscapeState.Escape;
                    else if (c is '\n' or '\r' or '\t' || !char.IsControl(c)) _text.Append(c);
                    else throw Failure();
                    break;
            }
        }
        if (_escape != EscapeState.None) return;
        var text = _text.ToString();
        var start = text.IndexOf(UrlPrefix, StringComparison.Ordinal);
        if (start < 0) return;
        start += UrlPrefix.Length;
        var end = text.IndexOf('\n', start);
        if (end < 0 || !text.AsSpan(end).Contains(Prompt, StringComparison.Ordinal)) return;
        var url = text[start..end].TrimEnd('\r');
        if (url.Length is 0 or > 4_096 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.IdnHost != "claude.com" || uri.AbsolutePath != "/cai/oauth/authorize" || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.Fragment) || !TextBounds.IsPersistable(url)) throw Failure();
        var states = uri.Query.TrimStart('?').Split('&').Where(part => part.Split('=', 2)[0] == "state").ToArray();
        if (states.Length != 1 || states[0].Split('=', 2) is not [_, var state]
            || Uri.UnescapeDataString(state) is not { Length: > 0 and <= 1_024 } decoded
            || decoded.Any(c => c < '!' || c > '~' || c == '#')) throw Failure();
        VerificationUrl = url;
        AuthorizationState = decoded;
        _text.Clear();
    }

    internal static void ValidateCode(string code, string expectedState)
    {
        if (string.IsNullOrEmpty(code) || code.Length > ClaudeCodeAccountService.MaxAuthorizationCodeLength
            || code.Any(c => c < '!' || c > '~') || code.Split('#') is not [var authorization, var state]
            || authorization.Length == 0 || state.Length == 0 || state != expectedState)
            throw new ProviderAuthenticationCodeRejectedException();
    }

    private static ProviderProtocolException Failure() => new("Claude returned invalid native authentication terminal output.");
    private enum EscapeState { None, Escape, Csi, Osc, OscEscape }
}
