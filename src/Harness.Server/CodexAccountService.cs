using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record CodexAccountStatus(
    string? Type,
    string? Email,
    string? PlanType,
    bool? UsesCodexManagedCredentials,
    bool RequiresOpenaiAuth,
    string? RuntimeIdentity = null,
    long? AuthenticationGeneration = null);

internal static class CodexAccountAuthentication
{
    private const int MaxAccountFieldLength = 1_024;

    internal static async Task<CodexAccountStatus> ReadAsync(
        CodexAppServerConnection connection,
        CancellationToken cancellationToken = default)
    {
        var response = await connection.RequestAsync<CodexAppServerProtocol.GetAccountResponse>(
            CodexAppServerProtocol.AccountReadMethod,
            new CodexAppServerProtocol.GetAccountParams(false),
            cancellationToken: cancellationToken);
        Validate(response.Account);
        return new(
            response.Account?.Type,
            response.Account?.Email,
            response.Account?.PlanType,
            response.Account?.UsesCodexManagedCredentials,
            response.RequiresOpenaiAuth,
            connection.InstanceId);
    }

    internal static bool IsAuthenticated(this CodexAccountStatus status) =>
        status.Type is not null || !status.RequiresOpenaiAuth;

    private static void Validate(CodexAppServerProtocol.Account? account)
    {
        if (account is null) return;
        if (account.Email?.Length > MaxAccountFieldLength
            || account.PlanType?.Length > MaxAccountFieldLength
            || account.Email is not null && !TextBounds.IsPersistable(account.Email)
            || account.PlanType is not null && !TextBounds.IsPersistable(account.PlanType))
            throw new CodexAppServerProtocolException(
                "Codex app-server returned oversized account metadata.");
        var valid = account.Type switch
        {
            "apiKey" => account.Email is null && account.PlanType is null,
            "chatgpt" => account.PlanType is not null,
            "amazonBedrock" => account.Email is null && account.PlanType is null,
            _ => false
        };
        if (!valid)
            throw new CodexAppServerProtocolException(
                "Codex app-server returned an invalid non-secret account response.");
    }
}

internal sealed record CodexProviderHealth(ProviderHealthState State);

internal static class CodexProviderHealthProbe
{
    internal static async Task<CodexProviderHealth> ProbeAsync(
        ProviderConfig provider,
        ICodexAccountService accountService,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        try
        {
            var account = await accountService.ReadAccountAsync(timeout.Token);
            var authenticated = account.Type is not null || !account.RequiresOpenaiAuth;
            return new(authenticated
                ? ProviderHealthState.Reachable
                : ProviderHealthState.Unavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable();
        }
        catch (Exception exception) when (exception is
            CodexStartupAdmissionException
            or CodexAuthenticationRequiredException
            or CodexAppServerProtocolException
            or IOException
            or TimeoutException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            return Unavailable();
        }
    }

    private static CodexProviderHealth Unavailable() =>
        new(ProviderHealthState.Unavailable);
}

internal sealed record CodexDeviceCodeLogin(
    string LoginId,
    string VerificationUrl,
    string UserCode,
    DateTimeOffset ExpiresAt);

internal enum CodexLoginCompletionState
{
    Pending,
    Succeeded,
    Failed,
    Unavailable,
    Expired,
    Cancelled
}

internal sealed record CodexLoginCompletion(
    CodexLoginCompletionState State,
    DateTimeOffset ExpiresAt);

internal interface ICodexAccountService
{
    Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default);
    Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
        string? cursor = null,
        uint? limit = null,
        bool? includeHidden = null,
        CancellationToken cancellationToken = default);
    Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(CancellationToken cancellationToken = default);
    Task<CodexLoginCompletion> PollLoginCompletionAsync(
        string loginId,
        TimeSpan wait,
        CancellationToken cancellationToken = default);
    Task<CodexLoginCompletion> CancelLoginAsync(
        string loginId,
        CancellationToken cancellationToken = default);
    Task EraseAccountAsync(CancellationToken cancellationToken = default) =>
        throw new UnsupportedProviderCapabilityException(ProviderTypes.Codex, "Account erasure");
}

internal sealed class CodexLoginCapacityException : Exception
{
    internal CodexLoginCapacityException()
        : base("Too many Codex device-code login sessions are active.") { }
}

internal sealed class CodexLoginNotFoundException : Exception;

internal sealed class CodexAccountService(
    CodexAppServerConnectionHost connectionHost,
    CodexSettings settings,
    TimeProvider timeProvider,
    ICodexAuthenticationScopeStore authenticationScope,
    TimeSpan? loginCancelTimeout = null) : ICodexAccountService, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    internal static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "1", "Harness");
    private static readonly TimeSpan LoginSessionLifetime = TimeSpan.FromMinutes(15);
    // Production uses the existing native request deadline. The optional
    // constructor override supports isolated diagnostic failure fixtures.
    private readonly TimeSpan _loginCancelTimeout = PositiveCancelTimeout(loginCancelTimeout);
    private const int MaxActiveLoginSessions = 1;
    private const int MaxRetainedLoginSessions = 32;
    private const int MaxExpiredLoginIds = 64;
    private const int PublicLoginIdBytes = 32;
    private const int MaxLoginIdLength = 256;
    private const int MaxVerificationUrlLength = 4_096;
    private const int MaxUserCodeLength = 256;
    private const int MaxCompletionFieldLength = 4_096;
    private const int MaxCursorLength = 4_096;
    private const int MaxModelCount = 1_000;
    private const int MaxModelFieldLength = 1_024;
    private const int MaxModelDescriptionLength = 16_384;
    private const int MaxModelCollectionCount = 256;
    private readonly ConcurrentDictionary<string, LoginSession> _loginSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CodexLoginCompletion> _retiredLoginIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _retiredLoginIdOrder = new();
    private readonly SemaphoreSlim _activeLoginSlots = new(MaxActiveLoginSessions, MaxActiveLoginSessions);
    private readonly SemaphoreSlim _retainedLoginSlots = new(MaxRetainedLoginSessions, MaxRetainedLoginSessions);
    private readonly object _loginAdmissionGate = new();
    private int _activeLoginAdmissions;
    private TaskCompletionSource? _loginAdmissionsDrained;
    private Task? _disposeTask;
    private Exception? _loginLifecycleFailure;
    private bool _disposed;

    /// <summary>Sign-ins still open, each of which pins the Pod (spec 13.3) until it settles or expires.</summary>
    internal int PendingLoginCount => _loginSessions.Values.Count(session => !session.Completion.Task.IsCompleted);

    /// <summary>
    /// The same fence as a sign-in: BeginLoginAsync refuses while any turn, read or login holds the scope, and its durable marker
    /// blocks new ones. So an interruption reads back as unresolved, never as an account that might still be there unnoticed.
    /// </summary>
    public async Task EraseAccountAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var attempt = await authenticationScope.BeginLoginAsync(cancellationToken);
        bool retired;
        try { retired = await connectionHost.RetireIdleAsync(cancellationToken); }
        catch
        {
            await authenticationScope.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unresolved);
            throw;
        }
        if (!retired)
        {
            await authenticationScope.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unchanged);
            throw new CodexLoginCapacityException();
        }
        try { NativeHomeErasure.Erase(settings.HomePath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await authenticationScope.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unresolved);
            throw new ProviderUnavailableException("The Codex account could not be completely erased. Sign in or try again.", exception);
        }
        await authenticationScope.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Succeeded);
    }

    public async Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var use = await authenticationScope.AcquireInspectionAsync(cancellationToken);
        var lease = await connectionHost.AcquireAsync(
            settings.LaunchOptions(), ClientInfo, cancellationToken: cancellationToken);
        try
        {
            var drops = lease.Connection.DroppedObserverMessageCount;
            var status = await CodexAccountAuthentication.ReadAsync(
                lease.Connection, cancellationToken);
            var authenticated = status.IsAuthenticated();
            lease.SetAuthenticationState(authenticated, drops);
            if (!authenticated) lease.Invalidate();
            return status with { AuthenticationGeneration = use.KnownGeneration };
        }
        catch (Exception primary)
        {
            lease.Invalidate();
            try { await lease.DisposeAsync(); }
            catch (Exception cleanup)
            {
                throw new CodexAppServerProtocolException("Codex account read and native retirement failed.",
                    new AggregateException(primary, cleanup));
            }
            throw;
        }
        finally { await lease.DisposeAsync(); }
    }

    public async Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_loginAdmissionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loginLifecycleFailure is not null) ExceptionDispatchInfo.Capture(_loginLifecycleFailure).Throw();
            AcquireLoginSlots(_activeLoginSlots, _retainedLoginSlots, cancellationToken);
            _activeLoginAdmissions++;
        }

        CodexAppServerConnectionLease? lease = null;
        CodexAppServerNotificationCollector? notifications = null;
        OwnedCancellationSignal? lifetime = null;
        string? publishedLoginId = null;
        string? nativeLoginId = null;
        CodexAuthenticationAttempt? scopeAttempt = null;
        var loginRequestMayBeAccepted = false;
        var authenticationPreparationCompleted = false;
        try
        {
            scopeAttempt = await authenticationScope.BeginLoginAsync(cancellationToken);
            lease = await connectionHost.AcquireAsync(
                settings.LaunchOptions(), ClientInfo, cancellationToken: cancellationToken,
                forAuthentication: true, credentialRetirementTimeout: _loginCancelTimeout);
            authenticationPreparationCompleted = true;
            var connection = lease.Connection;
            notifications = connection.CollectProtocolNotifications();
            connection.ProtectCredentialWriter();
            loginRequestMayBeAccepted = true;
            var response = await connection.RequestAsync<CodexAppServerProtocol.ChatgptDeviceCodeLoginResponse>(
                CodexAppServerProtocol.AccountLoginStartMethod,
                new CodexAppServerProtocol.ChatgptDeviceCodeLoginParams(),
                cancellationToken: cancellationToken);
            if (response.LoginId is not null && IsCanonicalNativeLoginId(response.LoginId))
                nativeLoginId = response.LoginId;
            var validatedLoginId = ValidateDeviceCodeLogin(response);

            var expiresAt = timeProvider.GetUtcNow() + LoginSessionLifetime;
            lifetime = new OwnedCancellationSignal();
            var session = new LoginSession(
                validatedLoginId,
                expiresAt,
                lease,
                notifications,
                lifetime,
                scopeAttempt);
            string publicLoginId;
            lock (_loginAdmissionGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                do
                {
                    publicLoginId = CreatePublicLoginId();
                } while (!_loginSessions.TryAdd(publicLoginId, session));
                // Publish both owned tasks before disposal can snapshot the session.
                // Their initial yield prevents callback/cleanup work under this gate.
                session.ExpiryTask = ExpireLoginSessionAsync(session);
                session.ObserverTask = ObserveLoginSessionAsync(publicLoginId, session);
                lifetime = null;
                lease = null;
                notifications = null;
                publishedLoginId = publicLoginId;
            }
            // A start that loses its caller after publication still owns native
            // cancellation. Never release its slot while its login writer lives.
            if (cancellationToken.IsCancellationRequested)
            {
                await CancelLoginAsync(publicLoginId, CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return new(publicLoginId, response.VerificationUrl, response.UserCode, expiresAt);
        }
        catch (Exception primaryFailure)
        {
            if (publishedLoginId is not null) throw;
            Exception? cleanupFailure = null;
            // Pinned login/start rejects with invalid_request/internal_error
            // before it installs the native writer. ParseError produces code 0
            // for malformed envelopes, which is deliberately not a rejection.
            var writerSettled = !loginRequestMayBeAccepted
                || primaryFailure is CodexAppServerRemoteException { Code: -32600 or -32603 }
                || lease is not null && HasExitedBeforeDisposal(lease.Connection);
            if (!writerSettled && nativeLoginId is not null && lease is not null && notifications is not null)
            {
                try
                {
                    var succeeded = await SettleUnpublishedLoginAsync(lease.Connection, nativeLoginId, notifications);
                    if (scopeAttempt is not null)
                    {
                        await authenticationScope.CompleteLoginAsync(scopeAttempt,
                            succeeded ? CodexAuthenticationOutcome.Succeeded : CodexAuthenticationOutcome.Unresolved);
                        scopeAttempt = null;
                    }
                    writerSettled = true;
                }
                catch (Exception failure) { cleanupFailure = failure; }
            }
            if (!writerSettled && !IsDisposing())
                RecordLoginLifecycleFailure(cleanupFailure is null
                    ? primaryFailure
                    : new AggregateException(primaryFailure, cleanupFailure));
            if (scopeAttempt is not null)
            {
                var unchanged = !loginRequestMayBeAccepted && authenticationPreparationCompleted
                    || primaryFailure is CodexAppServerRemoteException { Code: -32600 or -32603 };
                try
                {
                    await authenticationScope.CompleteLoginAsync(scopeAttempt,
                        unchanged ? CodexAuthenticationOutcome.Unchanged : CodexAuthenticationOutcome.Unresolved);
                    if (unchanged) lease?.Connection.ReleaseCredentialWriterProtection();
                }
                catch (Exception failure)
                {
                    cleanupFailure = CombineFailures(cleanupFailure, failure);
                    RecordLoginLifecycleFailure(failure);
                }
            }
            try
            {
                lifetime?.Dispose();
                notifications?.Dispose();
            }
            catch (Exception failure)
            {
                cleanupFailure = CombineFailures(cleanupFailure, failure);
                RecordLoginLifecycleFailure(failure);
            }
            finally
            {
                try
                {
                    if (lease is not null)
                    {
                        if (primaryFailure is not CodexLoginCapacityException) lease.Invalidate();
                        await lease.DisposeAsync();
                    }
                }
                catch (Exception failure)
                {
                    cleanupFailure = CombineFailures(cleanupFailure, failure);
                    RecordLoginLifecycleFailure(failure);
                }
                finally
                {
                    ReleaseLoginAdmission(releaseRetainedSlot: true);
                }
            }
            if (cleanupFailure is not null)
                throw new CodexAppServerProtocolException("Codex login start and owned cleanup failed.",
                    new AggregateException(primaryFailure, cleanupFailure));
            throw;
        }
    }

    private async Task<bool> SettleUnpublishedLoginAsync(
        CodexAppServerConnection connection,
        string nativeLoginId,
        CodexAppServerNotificationCollector notifications)
    {
        var response = await connection.RequestAsync<CodexAppServerProtocol.CancelLoginResponse>(
            CodexAppServerProtocol.AccountLoginCancelMethod,
            new CodexAppServerProtocol.CancelLoginParams(nativeLoginId), timeout: _loginCancelTimeout);
        ValidateCancelResponse(response);
        using var timeout = new CancellationTokenSource(_loginCancelTimeout);
        while (true)
        {
            var observed = await notifications.ReadAsync(timeout.Token);
            notifications.AcknowledgeNotification(observed.Sequence);
            var notification = observed.Value;
            if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountLoginCompletedMethod, StringComparison.Ordinal))
                continue;
            var completion = DeserializeCompletion(notification.Params);
            if (!string.Equals(completion.LoginId, nativeLoginId, StringComparison.Ordinal)) continue;
            if (completion.Success)
            {
                await WaitForManagedAccountUpdateAsync(notifications, timeout.Token);
                var account = await CodexAccountAuthentication.ReadAsync(connection, timeout.Token);
                if (!account.IsAuthenticated())
                    throw new CodexAppServerProtocolException("Codex login succeeded without a verified reloaded account.");
                connection.ReleaseCredentialWriterProtection();
            }
            else
                await connection.RetireCredentialWriterAsync().WaitAsync(_loginCancelTimeout);
            return completion.Success;
        }
    }

    public async Task<CodexLoginCompletion> PollLoginCompletionAsync(
        string loginId,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        lock (_loginAdmissionGate) ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        if (loginId.Length > MaxLoginIdLength) throw new CodexLoginNotFoundException();
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        // A login whose own failure made the account service unavailable has already
        // settled with that outcome; a poll racing the failure still reports it.
        if (_loginSessions.TryGetValue(loginId, out var settled) && settled.Completion.Task.IsCompletedSuccessfully)
            return await settled.Completion.Task;
        ThrowIfDisposed();
        if (!_loginSessions.TryGetValue(loginId, out var session))
        {
            if (_retiredLoginIds.TryGetValue(loginId, out var retired)) return retired;
            throw new CodexLoginNotFoundException();
        }

        if (session.Completion.Task.IsCompletedSuccessfully)
            return await session.Completion.Task;
        if (wait == TimeSpan.Zero)
            return new(CodexLoginCompletionState.Pending, session.ExpiresAt);

        try
        {
            return await session.Completion.Task.WaitAsync(wait, timeProvider, cancellationToken);
        }
        catch (TimeoutException)
        {
            return new(CodexLoginCompletionState.Pending, session.ExpiresAt);
        }
    }

    public async Task<CodexLoginCompletion> CancelLoginAsync(
        string loginId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<CodexLoginCompletion> cancellation;
        lock (_loginAdmissionGate)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(loginId) || loginId.Length > MaxLoginIdLength)
                throw new CodexLoginNotFoundException();
            if (!_loginSessions.TryGetValue(loginId, out var session))
            {
                if (_retiredLoginIds.TryGetValue(loginId, out var retired)) return retired;
                throw new CodexLoginNotFoundException();
            }
            session.RetainCompletionOnRetirement = true;
            cancellation = session.CancelTask ??= CancelLoginCoreAsync(session);
        }
        // HTTP cancellation only stops this wait. The published owned task
        // finishes native cancellation, admission settlement and retirement.
        return await cancellation.WaitAsync(cancellationToken);
    }

    private async Task<CodexLoginCompletion> CancelLoginCoreAsync(LoginSession session)
    {
        await Task.Yield();
        try
        {
            if (!session.Completion.Task.IsCompleted)
            {
                Volatile.Write(ref session.CancelRequested, 1);
                var response = await session.Connection.RequestAsync<CodexAppServerProtocol.CancelLoginResponse>(
                    CodexAppServerProtocol.AccountLoginCancelMethod,
                    new CodexAppServerProtocol.CancelLoginParams(session.ProtocolLoginId),
                    timeout: _loginCancelTimeout);
                ValidateCancelResponse(response);
                // The native acknowledgment only signals its token. Wait for
                // our owned completion after graceful exit and fresh account
                // inspection; the native false notification does not join IO.
                await session.Completion.Task.WaitAsync(_loginCancelTimeout);
            }
        }
        catch (Exception exception)
        {
            // Bounded connection disposal can leave physical cleanup pending.
            // Poison admission first: no replacement may race that old writer.
            if (!HasExitedBeforeDisposal(session.Connection) && !IsDisposing())
                RecordLoginLifecycleFailure(exception);
            Volatile.Write(ref session.CancelUnavailable, 1);
            session.Lease.Invalidate();
            try { await session.Connection.DisposeAsync(); }
            catch (Exception cleanupFailure) { RecordLoginLifecycleFailure(cleanupFailure); }
        }
        finally
        {
            try { session.Lifetime.Cancel(); }
            catch (Exception exception) { RecordLoginLifecycleFailure(exception); }
        }
        await session.ObserverTask!;
        return Volatile.Read(ref session.CancelUnavailable) != 0
            ? new(CodexLoginCompletionState.Unavailable, session.ExpiresAt)
            : await session.Completion.Task;
    }

    public async Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
        string? cursor = null,
        uint? limit = null,
        bool? includeHidden = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var use = await authenticationScope.AcquireInspectionAsync(cancellationToken);
        if (cursor?.Length > MaxCursorLength) throw new ArgumentOutOfRangeException(nameof(cursor));
        if (limit is 0 or > 1_000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var lease = await connectionHost.AcquireAsync(
            settings.LaunchOptions(), ClientInfo,
            requireAuthentication: true,
            cancellationToken: cancellationToken);
        var response = await lease.Connection.RequestAsync<CodexAppServerProtocol.ModelListResponse>(
            CodexAppServerProtocol.ModelListMethod,
            new CodexAppServerProtocol.ModelListParams(cursor, limit, includeHidden),
            cancellationToken: cancellationToken);
        if (response.Data is null
            || response.Data.Count > MaxModelCount
            || response.NextCursor?.Length > MaxCursorLength
            || response.Data.Any(ModelIsInvalidOrExceedsBounds))
        {
            throw new CodexAppServerProtocolException("Codex app-server returned invalid or oversized model metadata.");
        }
        return response;
    }

    public ValueTask DisposeAsync()
    {
        lock (_loginAdmissionGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            var sessions = _loginSessions.Values.ToArray();
            var admissionsDrained = _activeLoginAdmissions == 0
                ? Task.CompletedTask
                : (_loginAdmissionsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            return new(_disposeTask = DisposeCoreAsync(
                sessions, admissionsDrained, connectionHost,
                _activeLoginSlots, _retainedLoginSlots));
        }
    }

    private async Task DisposeCoreAsync(
        LoginSession[] sessions,
        Task admissionsDrained,
        CodexAppServerConnectionHost connectionHost,
        SemaphoreSlim activeLoginSlots,
        SemaphoreSlim retainedLoginSlots)
    {
        // DisposeAsync publishes the coalesced task while holding the admission
        // gate; cancellation callbacks must not inherit that gate.
        await Task.Yield();
        try
        {
            foreach (var session in sessions)
            {
                try { session.Lifetime.Cancel(); }
                catch (Exception exception) { RecordLoginLifecycleFailure(exception); }
            }
            try
            {
                await Task.WhenAll(sessions
                    .SelectMany(session => new[]
                    {
                        session.ObserverTask ?? Task.CompletedTask,
                        session.CancelTask ?? Task.CompletedTask
                    }));
            }
            finally
            {
                try { await admissionsDrained; }
                finally { await connectionHost.DisposeAsync(); }
            }
        }
        finally
        {
            activeLoginSlots.Dispose();
            retainedLoginSlots.Dispose();
        }
        if (_loginLifecycleFailure is not null)
            ExceptionDispatchInfo.Capture(_loginLifecycleFailure).Throw();
    }

    private async Task ExpireLoginSessionAsync(LoginSession session)
    {
        await Task.Yield();
        var remaining = session.ExpiresAt - timeProvider.GetUtcNow();
        try
        {
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, timeProvider, session.Token);
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { return; }
        // Expiry owns supported native cancellation even without a browser.
        // Publish but do not await: the observer joins this expiry task, while
        // cancellation separately joins the observer after native settlement.
        lock (_loginAdmissionGate)
        {
            if (!_disposed && !session.Completion.Task.IsCompleted)
            {
                Volatile.Write(ref session.ExpiryRequested, 1);
                session.CancelTask ??= CancelLoginCoreAsync(session);
                return;
            }
        }
        session.Lifetime.Cancel();
    }

    private async Task ObserveLoginSessionAsync(string publicLoginId, LoginSession session)
    {
        await Task.Yield();
        CodexLoginCompletionState completionState;
        var writerSettled = false;
        Exception? observationFailure = null;
        try
        {
            while (true)
            {
                var observed = await session.Notifications.ReadAsync(session.Token);
                session.Notifications.AcknowledgeNotification(observed.Sequence);
                var notification = observed.Value;
                if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountLoginCompletedMethod,
                        StringComparison.Ordinal))
                    continue;
                var completed = DeserializeCompletion(notification.Params);
                if (!string.Equals(completed.LoginId, session.ProtocolLoginId, StringComparison.Ordinal)) continue;
                if (!completed.Success)
                {
                    completionState = Volatile.Read(ref session.ExpiryRequested) != 0
                        ? CodexLoginCompletionState.Expired
                        : Volatile.Read(ref session.CancelRequested) != 0
                            ? CodexLoginCompletionState.Cancelled
                            : CodexLoginCompletionState.Failed;
                    // A cancelled native future can detach spawn_blocking
                    // credential persistence. Only graceful process exit joins
                    // that writer; cached account metadata cannot prove rollback.
                    await session.Connection.RetireCredentialWriterAsync().WaitAsync(_loginCancelTimeout);
                    writerSettled = true;
                    session.ScopeCompletionAttempted = true;
                    await authenticationScope.CompleteLoginAsync(session.ScopeAttempt, CodexAuthenticationOutcome.Unresolved);
                    session.ScopeSettled = true;
                    // The old native cache can survive a cancelled persistence
                    // future. Inspect the newly initialized process after exit;
                    // this is account presence, not proof of rollback or scope.
                    _ = await ReadAccountAsync(session.Token);
                    break;
                }
                // Native 0.164.0 reloads before successful completion and then
                // publishes account/updated. Join that following observation
                // before publishing our reconciled account and generation.
                await WaitForManagedAccountUpdateAsync(session.Notifications, session.Token);
                var account = await CodexAccountAuthentication.ReadAsync(
                    session.Connection, session.Token);
                if (!account.IsAuthenticated())
                    throw new CodexAppServerProtocolException("Codex login succeeded without a verified reloaded account.");
                writerSettled = true;
                session.Connection.ReleaseCredentialWriterProtection();
                session.ScopeCompletionAttempted = true;
                await authenticationScope.CompleteLoginAsync(session.ScopeAttempt, CodexAuthenticationOutcome.Succeeded);
                session.ScopeSettled = true;
                completionState = CodexLoginCompletionState.Succeeded;
                break;
            }
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            completionState = CodexLoginCompletionState.Unavailable;
        }
        catch (Exception failure)
        {
            observationFailure = failure;
            completionState = CodexLoginCompletionState.Unavailable;
        }
        if (!writerSettled && !HasExitedBeforeDisposal(session.Connection) && !IsDisposing())
            RecordLoginLifecycleFailure(observationFailure ?? new CodexAppServerProtocolException(
                "Codex login observation ended without native writer settlement."));
        if (!session.ScopeSettled && !session.ScopeCompletionAttempted)
        {
            try
            {
                await authenticationScope.CompleteLoginAsync(session.ScopeAttempt, CodexAuthenticationOutcome.Unresolved);
            }
            catch (Exception failure)
            {
                RecordLoginLifecycleFailure(failure);
                completionState = CodexLoginCompletionState.Unavailable;
            }
        }
        Exception? cleanupFailure = null;
        try
        {
            try
            {
                session.Notifications.Dispose();
            }
            finally
            {
                if (completionState == CodexLoginCompletionState.Succeeded)
                    session.Lease.SetAuthenticationState(authenticated: true);
                else
                    session.Lease.Invalidate();
                await session.Lease.DisposeAsync();
            }
        }
        catch (Exception exception)
        {
            cleanupFailure = exception;
            completionState = CodexLoginCompletionState.Unavailable;
            session.Lease.Invalidate();
            try { await session.Lease.DisposeAsync(); }
            catch (Exception retryFailure) { cleanupFailure = new AggregateException(exception, retryFailure); }
        }
        finally
        {
            if (cleanupFailure is not null) RecordLoginLifecycleFailure(cleanupFailure);
            ReleaseLoginAdmission(releaseRetainedSlot: false);
        }
        session.Completion.TrySetResult(new(completionState, session.ExpiresAt));

        try { await session.ExpiryTask!; }
        catch (Exception exception)
        {
            cleanupFailure = cleanupFailure is null ? exception : new AggregateException(cleanupFailure, exception);
        }
        lock (_loginAdmissionGate)
        {
            if (_loginSessions.TryRemove(new KeyValuePair<string, LoginSession>(publicLoginId, session)))
            {
                RememberRetiredLoginId(publicLoginId, session.RetainCompletionOnRetirement
                    || completionState == CodexLoginCompletionState.Unavailable
                    ? new(completionState, session.ExpiresAt)
                    : new(CodexLoginCompletionState.Expired, session.ExpiresAt));
                _retainedLoginSlots.Release();
            }
        }
        // Retirement is outside the membership gate and cannot race an active
        // cancellation into CTS.Dispose. The expiry task is already joined.
        session.Lifetime.Dispose();
        if (cleanupFailure is not null) RecordLoginLifecycleFailure(cleanupFailure);
    }

    private static async Task WaitForManagedAccountUpdateAsync(
        CodexAppServerNotificationCollector notifications, CancellationToken cancellationToken)
    {
        while (true)
        {
            // This global observer owns the dequeued notification immediately;
            // unlike turn collection, it has no cross-lane ordering gate left
            // to settle before retiring the parallel sequence record.
            var observed = await notifications.ReadAsync(cancellationToken);
            notifications.AcknowledgeNotification(observed.Sequence);
            var notification = observed.Value;
            if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountUpdatedMethod, StringComparison.Ordinal))
                continue;
            if (notification.Params.ValueKind != JsonValueKind.Object
                || !notification.Params.TryGetProperty("authMode", out var mode)
                || mode.ValueKind != JsonValueKind.String
                || !string.Equals(mode.GetString(), "chatgpt", StringComparison.Ordinal))
                throw new CodexAppServerProtocolException("Codex managed login returned an invalid account update.");
            return;
        }
    }

    private static void ValidateCancelResponse(CodexAppServerProtocol.CancelLoginResponse response)
    {
        if (response.Status is not ("canceled" or "notFound"))
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid login cancellation response.");
    }

    private bool IsDisposing()
    {
        lock (_loginAdmissionGate) return _disposed;
    }

    private static bool HasExitedBeforeDisposal(CodexAppServerConnection connection)
    {
        try { return connection.HasExited; }
        // A retired Process handle cannot prove physical process termination.
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private static Exception CombineFailures(Exception? previous, Exception next) =>
        previous is null ? next : new AggregateException(previous, next);

    private void RecordLoginLifecycleFailure(Exception failure)
    {
        lock (_loginAdmissionGate)
            _loginLifecycleFailure = new CodexAppServerProtocolException(
                "Codex device-code login lifecycle cleanup failed; the account service is unavailable.",
                _loginLifecycleFailure is null
                    ? failure
                    : new AggregateException(_loginLifecycleFailure.InnerException!, failure));
    }

    private void RememberRetiredLoginId(string loginId, CodexLoginCompletion completion)
    {
        _retiredLoginIds[loginId] = completion;
        _retiredLoginIdOrder.Enqueue(loginId);
        while (_retiredLoginIds.Count > MaxExpiredLoginIds
               && _retiredLoginIdOrder.TryDequeue(out var oldest))
            _retiredLoginIds.TryRemove(oldest, out _);
    }

    // Both reservations become owned by a login admission together. In
    // particular, cancellation or disposal observed by the second Wait must
    // return the first slot before the admission counter is incremented.
    internal static void AcquireLoginSlots(
        SemaphoreSlim activeSlots, SemaphoreSlim retainedSlots, CancellationToken cancellationToken)
    {
        if (!activeSlots.Wait(0, cancellationToken)) throw new CodexLoginCapacityException();
        try
        {
            if (!retainedSlots.Wait(0, cancellationToken)) throw new CodexLoginCapacityException();
        }
        catch
        {
            activeSlots.Release();
            throw;
        }
    }

    private void ReleaseLoginAdmission(bool releaseRetainedSlot)
    {
        TaskCompletionSource? admissionsDrained = null;
        lock (_loginAdmissionGate)
        {
            if (releaseRetainedSlot) _retainedLoginSlots.Release();
            _activeLoginSlots.Release();
            if (--_activeLoginAdmissions == 0)
            {
                admissionsDrained = _loginAdmissionsDrained;
                _loginAdmissionsDrained = null;
            }
        }
        admissionsDrained?.TrySetResult();
    }

    private static string CreatePublicLoginId() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(PublicLoginIdBytes))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static TimeSpan PositiveCancelTimeout(TimeSpan? requested)
    {
        var timeout = requested ?? CodexAppServerClient.DefaultRequestTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        return timeout;
    }

    private static string ValidateDeviceCodeLogin(
        CodexAppServerProtocol.ChatgptDeviceCodeLoginResponse response)
    {
        var loginId = response.LoginId;
        if (!string.Equals(response.Type, "chatgptDeviceCode", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(loginId)
            || loginId.Length > MaxLoginIdLength
            || !TextBounds.IsPersistable(loginId)
            || !IsCanonicalNativeLoginId(loginId)
            || string.IsNullOrWhiteSpace(response.VerificationUrl)
            || response.VerificationUrl.Length > MaxVerificationUrlLength
            || string.IsNullOrWhiteSpace(response.UserCode)
            || response.UserCode.Length > MaxUserCodeLength
            || !TextBounds.IsPersistable(response.UserCode)
            || !Uri.TryCreate(response.VerificationUrl, UriKind.Absolute, out var verificationUri)
            || verificationUri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(verificationUri.UserInfo))
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid device-code login response.");
        return loginId;
    }

    private static bool ModelIsInvalidOrExceedsBounds(CodexAppServerProtocol.Model model) =>
        model is null
        || string.IsNullOrWhiteSpace(model.Id)
        || string.IsNullOrWhiteSpace(model.ModelName)
        || string.IsNullOrWhiteSpace(model.DisplayName)
        || model.Id.Length > MaxModelFieldLength
        || model.ModelName.Length > MaxModelFieldLength
        || model.DisplayName.Length > MaxModelFieldLength
        || model.Description is null
        || model.Description.Length > MaxModelDescriptionLength
        || model.Upgrade?.Length > MaxModelFieldLength
        || model.ModelSpecialty?.Length > MaxModelFieldLength
        || model.MultiAgentVersion?.Length > MaxModelFieldLength
        || model.DefaultServiceTier?.Length > MaxModelFieldLength
        || string.IsNullOrWhiteSpace(model.DefaultReasoningEffort)
        || model.DefaultReasoningEffort.Length > MaxModelFieldLength
        || model.SupportedReasoningEfforts is null
        || model.InputModalities is null
        || model.AdditionalSpeedTiers is null
        || model.ServiceTiers is null
        || model.SupportedReasoningEfforts.Count > MaxModelCollectionCount
        || model.InputModalities.Count > MaxModelCollectionCount
        || model.AdditionalSpeedTiers.Count > MaxModelCollectionCount
        || model.ServiceTiers.Count > MaxModelCollectionCount
        || model.SupportedReasoningEfforts.Any(option =>
            option is null
            || string.IsNullOrWhiteSpace(option.ReasoningEffort)
            || option.ReasoningEffort.Length > MaxModelFieldLength
            || option.Description is null
            || option.Description.Length > MaxModelDescriptionLength)
        || model.InputModalities.Any(value =>
            string.IsNullOrWhiteSpace(value) || value.Length > MaxModelFieldLength)
        || model.AdditionalSpeedTiers.Any(value =>
            string.IsNullOrWhiteSpace(value) || value.Length > MaxModelFieldLength)
        || model.ServiceTiers.Any(tier =>
            tier is null
            || string.IsNullOrWhiteSpace(tier.Id)
            || string.IsNullOrWhiteSpace(tier.Name)
            || tier.Description is null
            || tier.Id.Length > MaxModelFieldLength
            || tier.Name.Length > MaxModelFieldLength
            || tier.Description.Length > MaxModelDescriptionLength);

    private static CodexAppServerProtocol.AccountLoginCompletedNotification DeserializeCompletion(JsonElement value)
    {
        try
        {
            var result = value.Deserialize<CodexAppServerProtocol.AccountLoginCompletedNotification>(
                             JsonOptions)
                         ?? throw new JsonException("Notification was null.");
            if (result.LoginId is not null && !IsCanonicalNativeLoginId(result.LoginId)
                || result.Error?.Length > MaxCompletionFieldLength
                || result.OnboardingEntrypoint?.Length > MaxCompletionFieldLength)
                throw new JsonException("Completion notification exceeded its configured limits.");
            return result;
        }
        catch (JsonException exception)
        {
            throw new CodexAppServerProtocolException(
                "Codex app-server returned an invalid account/login/completed notification.", exception);
        }
    }

    private static bool IsCanonicalNativeLoginId(string value) =>
        Guid.TryParseExact(value, "D", out var loginId)
        && string.Equals(value, loginId.ToString("D"), StringComparison.Ordinal);

    private void ThrowIfDisposed()
    {
        lock (_loginAdmissionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loginLifecycleFailure is not null) ExceptionDispatchInfo.Capture(_loginLifecycleFailure).Throw();
        }
    }

    private sealed class LoginSession(
        string protocolLoginId,
        DateTimeOffset expiresAt,
        CodexAppServerConnectionLease lease,
        CodexAppServerNotificationCollector notifications,
        OwnedCancellationSignal lifetime,
        CodexAuthenticationAttempt scopeAttempt)
    {
        internal string ProtocolLoginId { get; } = protocolLoginId;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal CodexAppServerConnectionLease Lease { get; } = lease;
        internal CodexAppServerConnection Connection => Lease.Connection;
        internal CodexAppServerNotificationCollector Notifications { get; } = notifications;
        internal OwnedCancellationSignal Lifetime { get; } = lifetime;
        internal CancellationToken Token { get; } = lifetime.Token;
        internal CodexAuthenticationAttempt ScopeAttempt { get; } = scopeAttempt;
        internal TaskCompletionSource<CodexLoginCompletion> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ObserverTask { get; set; }
        internal Task? ExpiryTask { get; set; }
        internal Task<CodexLoginCompletion>? CancelTask { get; set; }
        internal bool RetainCompletionOnRetirement { get; set; }
        internal bool ScopeSettled { get; set; }
        internal bool ScopeCompletionAttempted { get; set; }
        internal int CancelRequested;
        internal int CancelUnavailable;
        internal int ExpiryRequested;
    }
}
