using System.Collections.Concurrent;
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
    string UserCode);

internal sealed class CodexAccountService(
    CodexAppServerClient client,
    CodexSettings settings) : IAsyncDisposable
{
    private static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "1", "Harness");
    private static readonly TimeSpan LoginSessionLifetime = TimeSpan.FromMinutes(15);
    private const int MaxActiveLoginSessions = 4;
    private const int MaxLoginIdLength = 256;
    private const int MaxAccountFieldLength = 1_024;
    private const int MaxVerificationUrlLength = 4_096;
    private const int MaxUserCodeLength = 256;
    private const int MaxCursorLength = 4_096;
    private const int MaxModelCount = 1_000;
    private const int MaxModelFieldLength = 1_024;
    private const int MaxModelDescriptionLength = 16_384;
    private const int MaxModelCollectionCount = 256;
    private readonly ConcurrentDictionary<string, LoginSession> _loginSessions = new(StringComparer.Ordinal);

    internal async Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        var response = await connection.RequestAsync<CodexAppServerProtocol.GetAccountResponse>(
            CodexAppServerProtocol.AccountReadMethod,
            new CodexAppServerProtocol.GetAccountParams(false),
            cancellationToken: cancellationToken);
        ValidateAccount(response.Account);
        return new(response.Account?.Type, response.Account?.Email, response.Account?.PlanType,
            response.Account?.UsesCodexManagedCredentials, response.RequiresOpenaiAuth);
    }

    internal async Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(
        CancellationToken cancellationToken = default)
    {
        if (_loginSessions.Count >= MaxActiveLoginSessions)
            throw new CodexAppServerProtocolException("Too many Codex device-code login sessions are active.");

        var connection = await ConnectAsync(cancellationToken);
        var notifications = connection.CollectProtocolNotifications();
        try
        {
            var response = await connection.RequestAsync<CodexAppServerProtocol.ChatgptDeviceCodeLoginResponse>(
                CodexAppServerProtocol.AccountLoginStartMethod,
                new CodexAppServerProtocol.ChatgptDeviceCodeLoginParams(),
                cancellationToken: cancellationToken);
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

            var session = new LoginSession(connection, notifications);
            if (!_loginSessions.TryAdd(response.LoginId, session))
                throw new CodexAppServerProtocolException("Codex app-server returned a duplicate device-code login ID.");
            _ = ExpireLoginSessionAsync(response.LoginId, session);
            return new(response.LoginId, response.VerificationUrl, response.UserCode);
        }
        catch
        {
            notifications.Dispose();
            await connection.DisposeAsync();
            throw;
        }
    }

    internal async Task<CodexAppServerProtocol.AccountLoginCompletedNotification> WaitForLoginCompletionAsync(
        string loginId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        if (loginId.Length > MaxLoginIdLength) throw new ArgumentOutOfRangeException(nameof(loginId));
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (!_loginSessions.TryRemove(loginId, out var session))
            throw new CodexAppServerProtocolException("Codex device-code login session was not found or is no longer active.");

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            while (true)
            {
                var notification = (await session.Notifications.ReadAsync(linked.Token)).Value;
                if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountLoginCompletedMethod,
                        StringComparison.Ordinal))
                    continue;
                var completed = DeserializeCompletion(notification.Params);
                if (string.Equals(completed.LoginId, loginId, StringComparison.Ordinal)) return completed;
            }
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested
                                                 && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Codex device-code login completion exceeded its configured timeout.");
        }
        finally
        {
            session.Notifications.Dispose();
            await session.Connection.DisposeAsync();
        }
    }

    internal async Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
        string? cursor = null,
        uint? limit = null,
        bool? includeHidden = null,
        CancellationToken cancellationToken = default)
    {
        if (cursor?.Length > MaxCursorLength) throw new ArgumentOutOfRangeException(nameof(cursor));
        if (limit is 0 or > 1_000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = await ConnectAsync(cancellationToken);
        var response = await connection.RequestAsync<CodexAppServerProtocol.ModelListResponse>(
            CodexAppServerProtocol.ModelListMethod,
            new CodexAppServerProtocol.ModelListParams(cursor, limit, includeHidden),
            cancellationToken: cancellationToken);
        if (response.Data.Count > MaxModelCount
            || response.NextCursor?.Length > MaxCursorLength
            || response.Data.Any(ModelExceedsBounds))
            throw new CodexAppServerProtocolException("Codex app-server returned oversized model metadata.");
        return response;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (loginId, session) in _loginSessions)
        {
            if (!_loginSessions.TryRemove(loginId, out _)) continue;
            session.Notifications.Dispose();
            await session.Connection.DisposeAsync();
        }
    }

    private async Task ExpireLoginSessionAsync(string loginId, LoginSession session)
    {
        await Task.Delay(LoginSessionLifetime);
        if (!_loginSessions.TryRemove(new KeyValuePair<string, LoginSession>(loginId, session))) return;
        session.Notifications.Dispose();
        await session.Connection.DisposeAsync();
    }

    private Task<CodexAppServerConnection> ConnectAsync(CancellationToken cancellationToken) =>
        client.ConnectAsync(settings.LaunchOptions(), ClientInfo, cancellationToken: cancellationToken);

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

    private static bool ModelExceedsBounds(CodexAppServerProtocol.Model model) =>
        model.Id.Length > MaxModelFieldLength
        || model.ModelName.Length > MaxModelFieldLength
        || model.DisplayName.Length > MaxModelFieldLength
        || model.Description.Length > MaxModelDescriptionLength
        || model.Upgrade?.Length > MaxModelFieldLength
        || model.ModelSpecialty?.Length > MaxModelFieldLength
        || model.MultiAgentVersion?.Length > MaxModelFieldLength
        || model.DefaultServiceTier?.Length > MaxModelFieldLength
        || model.SupportedReasoningEfforts.Count > MaxModelCollectionCount
        || model.InputModalities.Count > MaxModelCollectionCount
        || model.AdditionalSpeedTiers.Count > MaxModelCollectionCount
        || model.ServiceTiers.Count > MaxModelCollectionCount;

    private static CodexAppServerProtocol.AccountLoginCompletedNotification DeserializeCompletion(JsonElement value)
    {
        try
        {
            var result = value.Deserialize<CodexAppServerProtocol.AccountLoginCompletedNotification>(
                             new JsonSerializerOptions(JsonSerializerDefaults.Web))
                         ?? throw new JsonException("Notification was null.");
            if (result.LoginId?.Length > MaxLoginIdLength)
                throw new JsonException("Login ID exceeded its configured limit.");
            return result;
        }
        catch (JsonException exception)
        {
            throw new CodexAppServerProtocolException(
                "Codex app-server returned an invalid account/login/completed notification.", exception);
        }
    }

    private sealed record LoginSession(
        CodexAppServerConnection Connection,
        CodexAppServerNotificationCollector Notifications);
}
