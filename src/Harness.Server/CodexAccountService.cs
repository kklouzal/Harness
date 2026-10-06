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
    string? RuntimeIdentity = null);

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
    Expired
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
    TimeProvider timeProvider) : ICodexAccountService, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    private static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "1", "Harness");
    private static readonly TimeSpan LoginSessionLifetime = TimeSpan.FromMinutes(15);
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
    private readonly ConcurrentDictionary<string, byte> _expiredLoginIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _expiredLoginIdOrder = new();
    private readonly SemaphoreSlim _activeLoginSlots = new(MaxActiveLoginSessions, MaxActiveLoginSessions);
    private readonly SemaphoreSlim _retainedLoginSlots = new(MaxRetainedLoginSessions, MaxRetainedLoginSessions);
    private readonly object _loginAdmissionGate = new();
    private int _activeLoginAdmissions;
    private TaskCompletionSource? _loginAdmissionsDrained;
    private Task? _disposeTask;
    private Exception? _loginLifecycleFailure;
    private bool _disposed;

    public async Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var lease = await connectionHost.AcquireAsync(
            settings.LaunchOptions(), ClientInfo, cancellationToken: cancellationToken);
        try
        {
            var status = await CodexAccountAuthentication.ReadAsync(
                lease.Connection, cancellationToken);
            var authenticated = status.IsAuthenticated();
            lease.SetAuthenticationState(authenticated);
            if (!authenticated) lease.Invalidate();
            return status;
        }
        catch
        {
            lease.Invalidate();
            throw;
        }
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
        try
        {
            lease = await connectionHost.AcquireAsync(
                settings.LaunchOptions(), ClientInfo, cancellationToken: cancellationToken);
            var connection = lease.Connection;
            notifications = connection.CollectProtocolNotifications();
            var response = await connection.RequestAsync<CodexAppServerProtocol.ChatgptDeviceCodeLoginResponse>(
                CodexAppServerProtocol.AccountLoginStartMethod,
                new CodexAppServerProtocol.ChatgptDeviceCodeLoginParams(),
                cancellationToken: cancellationToken);
            ValidateDeviceCodeLogin(response);

            var expiresAt = timeProvider.GetUtcNow() + LoginSessionLifetime;
            lifetime = new OwnedCancellationSignal();
            var session = new LoginSession(
                response.LoginId,
                expiresAt,
                lease,
                notifications,
                lifetime);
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
            }
            return new(publicLoginId, response.VerificationUrl, response.UserCode, expiresAt);
        }
        catch
        {
            try
            {
                lifetime?.Dispose();
                notifications?.Dispose();
            }
            finally
            {
                try
                {
                    if (lease is not null)
                    {
                        lease.Invalidate();
                        await lease.DisposeAsync();
                    }
                }
                finally
                {
                    ReleaseLoginAdmission(releaseRetainedSlot: true);
                }
            }
            throw;
        }
    }

    public async Task<CodexLoginCompletion> PollLoginCompletionAsync(
        string loginId,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        if (loginId.Length > MaxLoginIdLength) throw new CodexLoginNotFoundException();
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        if (!_loginSessions.TryGetValue(loginId, out var session))
        {
            if (_expiredLoginIds.ContainsKey(loginId))
                return new(CodexLoginCompletionState.Expired, timeProvider.GetUtcNow());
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

    public async Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
        string? cursor = null,
        uint? limit = null,
        bool? includeHidden = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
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
                    .Select(session => session.ObserverTask ?? Task.CompletedTask));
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
        // This remains automatic even when nobody polls or reads notifications.
        // The observer joins this task before retiring the signal or session.
        session.Lifetime.Cancel();
    }

    private async Task ObserveLoginSessionAsync(string publicLoginId, LoginSession session)
    {
        await Task.Yield();
        CodexLoginCompletionState completionState;
        try
        {
            while (true)
            {
                var notification = (await session.Notifications.ReadAsync(session.Token)).Value;
                if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountLoginCompletedMethod,
                        StringComparison.Ordinal))
                    continue;
                var completed = DeserializeCompletion(notification.Params);
                if (!string.Equals(completed.LoginId, session.ProtocolLoginId, StringComparison.Ordinal)) continue;
                if (!completed.Success)
                {
                    completionState = CodexLoginCompletionState.Failed;
                    break;
                }
                var account = await CodexAccountAuthentication.ReadAsync(
                    session.Connection, session.Token);
                completionState = account.IsAuthenticated()
                    ? CodexLoginCompletionState.Succeeded
                    : CodexLoginCompletionState.Failed;
                break;
            }
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            completionState = CodexLoginCompletionState.Expired;
        }
        catch (Exception) { completionState = CodexLoginCompletionState.Unavailable; }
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
                RememberExpiredLoginId(publicLoginId);
                _retainedLoginSlots.Release();
            }
        }
        // Retirement is outside the membership gate and cannot race an active
        // cancellation into CTS.Dispose. The expiry task is already joined.
        session.Lifetime.Dispose();
        if (cleanupFailure is not null) RecordLoginLifecycleFailure(cleanupFailure);
    }

    private void RecordLoginLifecycleFailure(Exception failure)
    {
        lock (_loginAdmissionGate)
            _loginLifecycleFailure ??= new CodexAppServerProtocolException(
                "Codex device-code login lifecycle cleanup failed; the account service is unavailable.", failure);
    }

    private void RememberExpiredLoginId(string loginId)
    {
        _expiredLoginIds[loginId] = 0;
        _expiredLoginIdOrder.Enqueue(loginId);
        while (_expiredLoginIds.Count > MaxExpiredLoginIds
               && _expiredLoginIdOrder.TryDequeue(out var oldest))
            _expiredLoginIds.TryRemove(oldest, out _);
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

    private static void ValidateDeviceCodeLogin(
        CodexAppServerProtocol.ChatgptDeviceCodeLoginResponse response)
    {
        if (!string.Equals(response.Type, "chatgptDeviceCode", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(response.LoginId)
            || response.LoginId.Length > MaxLoginIdLength
            || !TextBounds.IsPersistable(response.LoginId)
            || string.IsNullOrWhiteSpace(response.VerificationUrl)
            || response.VerificationUrl.Length > MaxVerificationUrlLength
            || string.IsNullOrWhiteSpace(response.UserCode)
            || response.UserCode.Length > MaxUserCodeLength
            || !TextBounds.IsPersistable(response.UserCode)
            || !Uri.TryCreate(response.VerificationUrl, UriKind.Absolute, out var verificationUri)
            || verificationUri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(verificationUri.UserInfo))
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid device-code login response.");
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
            if (string.IsNullOrWhiteSpace(result.LoginId)
                || result.LoginId.Length > MaxLoginIdLength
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
        OwnedCancellationSignal lifetime)
    {
        internal string ProtocolLoginId { get; } = protocolLoginId;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal CodexAppServerConnectionLease Lease { get; } = lease;
        internal CodexAppServerConnection Connection => Lease.Connection;
        internal CodexAppServerNotificationCollector Notifications { get; } = notifications;
        internal OwnedCancellationSignal Lifetime { get; } = lifetime;
        internal CancellationToken Token { get; } = lifetime.Token;
        internal TaskCompletionSource<CodexLoginCompletion> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ObserverTask { get; set; }
        internal Task? ExpiryTask { get; set; }
    }
}
