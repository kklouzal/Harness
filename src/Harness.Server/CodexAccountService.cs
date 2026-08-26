using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record CodexAccountStatus(
    string? Type,
    string? Email,
    string? PlanType,
    bool? UsesCodexManagedCredentials,
    bool RequiresOpenaiAuth);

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
    CodexAppServerClient client,
    CodexSettings settings,
    TimeProvider timeProvider) : ICodexAccountService, IAsyncDisposable
{
    private static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "1", "Harness");
    private static readonly TimeSpan LoginSessionLifetime = TimeSpan.FromMinutes(15);
    private const int MaxActiveLoginSessions = 4;
    private const int MaxRetainedLoginSessions = 32;
    private const int MaxExpiredLoginIds = 64;
    private const int PublicLoginIdBytes = 32;
    private const int MaxLoginIdLength = 256;
    private const int MaxAccountFieldLength = 1_024;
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
    private bool _disposed;

    public async Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var connection = await ConnectAsync(cancellationToken);
        var response = await connection.RequestAsync<CodexAppServerProtocol.GetAccountResponse>(
            CodexAppServerProtocol.AccountReadMethod,
            new CodexAppServerProtocol.GetAccountParams(false),
            cancellationToken: cancellationToken);
        ValidateAccount(response.Account);
        return new(response.Account?.Type, response.Account?.Email, response.Account?.PlanType,
            response.Account?.UsesCodexManagedCredentials, response.RequiresOpenaiAuth);
    }

    public async Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_loginAdmissionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_activeLoginSlots.Wait(0)) throw new CodexLoginCapacityException();
            if (!_retainedLoginSlots.Wait(0))
            {
                _activeLoginSlots.Release();
                throw new CodexLoginCapacityException();
            }
            _activeLoginAdmissions++;
        }

        CodexAppServerConnection? connection = null;
        CodexAppServerNotificationCollector? notifications = null;
        try
        {
            connection = await ConnectAsync(cancellationToken);
            notifications = connection.CollectProtocolNotifications();
            var response = await connection.RequestAsync<CodexAppServerProtocol.ChatgptDeviceCodeLoginResponse>(
                CodexAppServerProtocol.AccountLoginStartMethod,
                new CodexAppServerProtocol.ChatgptDeviceCodeLoginParams(),
                cancellationToken: cancellationToken);
            ValidateDeviceCodeLogin(response);

            var expiresAt = timeProvider.GetUtcNow() + LoginSessionLifetime;
            var lifetime = new CancellationTokenSource(LoginSessionLifetime, timeProvider);
            var session = new LoginSession(
                response.LoginId,
                expiresAt,
                connection,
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
            }

            session.ObserverTask = ObserveLoginSessionAsync(publicLoginId, session);
            connection = null;
            notifications = null;
            return new(publicLoginId, response.VerificationUrl, response.UserCode, expiresAt);
        }
        catch
        {
            try
            {
                notifications?.Dispose();
            }
            finally
            {
                try
                {
                    if (connection is not null) await connection.DisposeAsync();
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
        if (wait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(wait));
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
        await using var connection = await ConnectAsync(cancellationToken);
        var response = await connection.RequestAsync<CodexAppServerProtocol.ModelListResponse>(
            CodexAppServerProtocol.ModelListMethod,
            new CodexAppServerProtocol.ModelListParams(cursor, limit, includeHidden),
            cancellationToken: cancellationToken);
        if (response.Data is null
            || response.Data.Count > MaxModelCount
            || response.NextCursor?.Length > MaxCursorLength
            || response.Data.Any(ModelIsInvalidOrExceedsBounds))
            throw new CodexAppServerProtocolException("Codex app-server returned invalid or oversized model metadata.");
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
            return new(_disposeTask = DisposeCoreAsync(sessions, admissionsDrained));
        }
    }

    private static async Task DisposeCoreAsync(LoginSession[] sessions, Task admissionsDrained)
    {
        foreach (var session in sessions) session.Lifetime.Cancel();
        try
        {
            await Task.WhenAll(sessions
                .Select(session => session.ObserverTask ?? Task.CompletedTask));
        }
        finally
        {
            await admissionsDrained;
        }
    }

    private async Task ObserveLoginSessionAsync(string publicLoginId, LoginSession session)
    {
        try
        {
            while (true)
            {
                var notification = (await session.Notifications.ReadAsync(session.Lifetime.Token)).Value;
                if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountLoginCompletedMethod,
                        StringComparison.Ordinal))
                    continue;
                var completed = DeserializeCompletion(notification.Params);
                if (!string.Equals(completed.LoginId, session.ProtocolLoginId, StringComparison.Ordinal)) continue;
                session.Completion.TrySetResult(new(
                    completed.Success ? CodexLoginCompletionState.Succeeded : CodexLoginCompletionState.Failed,
                    session.ExpiresAt));
                break;
            }
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            session.Completion.TrySetResult(new(CodexLoginCompletionState.Expired, session.ExpiresAt));
        }
        catch (Exception)
        {
            session.Completion.TrySetResult(new(CodexLoginCompletionState.Unavailable, session.ExpiresAt));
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
                await session.Connection.DisposeAsync();
            }
        }
        catch (Exception exception)
        {
            cleanupFailure = exception;
        }
        finally
        {
            ReleaseLoginAdmission(releaseRetainedSlot: false);
        }

        var remaining = session.ExpiresAt - timeProvider.GetUtcNow();
        if (remaining > TimeSpan.Zero)
        {
            try { await Task.Delay(remaining, timeProvider, session.Lifetime.Token); }
            catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested) { }
        }
        session.Lifetime.Cancel();
        if (_loginSessions.TryRemove(new KeyValuePair<string, LoginSession>(publicLoginId, session)))
        {
            RememberExpiredLoginId(publicLoginId);
            _retainedLoginSlots.Release();
        }
        session.Lifetime.Dispose();
        if (cleanupFailure is not null) ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
    }

    private void RememberExpiredLoginId(string loginId)
    {
        _expiredLoginIds[loginId] = 0;
        _expiredLoginIdOrder.Enqueue(loginId);
        while (_expiredLoginIds.Count > MaxExpiredLoginIds
               && _expiredLoginIdOrder.TryDequeue(out var oldest))
            _expiredLoginIds.TryRemove(oldest, out _);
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

    private Task<CodexAppServerConnection> ConnectAsync(CancellationToken cancellationToken) =>
        client.ConnectAsync(settings.LaunchOptions(), ClientInfo, cancellationToken: cancellationToken);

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
            || string.IsNullOrWhiteSpace(response.VerificationUrl)
            || response.VerificationUrl.Length > MaxVerificationUrlLength
            || string.IsNullOrWhiteSpace(response.UserCode)
            || response.UserCode.Length > MaxUserCodeLength
            || !Uri.TryCreate(response.VerificationUrl, UriKind.Absolute, out var verificationUri)
            || verificationUri.Scheme != Uri.UriSchemeHttps)
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid device-code login response.");
    }

    private static void ValidateAccount(CodexAppServerProtocol.Account? account)
    {
        if (account is null) return;
        if (account.Email?.Length > MaxAccountFieldLength
            || account.PlanType?.Length > MaxAccountFieldLength)
            throw new CodexAppServerProtocolException("Codex app-server returned oversized account metadata.");
        var valid = account.Type switch
        {
            "apiKey" => account.Email is null && account.PlanType is null,
            "chatgpt" => account.PlanType is not null,
            "amazonBedrock" => account.Email is null && account.PlanType is null,
            _ => false
        };
        if (!valid)
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid non-secret account response.");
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
                             new JsonSerializerOptions(JsonSerializerDefaults.Web))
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

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(
        Volatile.Read(ref _disposed), this);

    private sealed class LoginSession(
        string protocolLoginId,
        DateTimeOffset expiresAt,
        CodexAppServerConnection connection,
        CodexAppServerNotificationCollector notifications,
        CancellationTokenSource lifetime)
    {
        internal string ProtocolLoginId { get; } = protocolLoginId;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal CodexAppServerConnection Connection { get; } = connection;
        internal CodexAppServerNotificationCollector Notifications { get; } = notifications;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal TaskCompletionSource<CodexLoginCompletion> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ObserverTask { get; set; }
    }
}
