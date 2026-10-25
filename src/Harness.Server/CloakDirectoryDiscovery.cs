using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed partial class CloakBridgeProcess
{
    private readonly Dictionary<Guid, TaskCompletionSource<CloakDirectoryResult>> _pendingDirectory = [];
    private static readonly JsonSerializerOptions DirectoryJson = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict };
    private sealed record CloakDirectoryResult(JsonElement? Data, bool Retryable, string? Error);

    internal async Task<ChannelDirectorySnapshot> ReadDirectoryAsync(string scopeId, CancellationToken token)
    {
        var data = await DirectoryOperationAsync("directory_channels", scopeId, null, null, token);
        if (!data.TryGetProperty("channels", out var channels) || channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 10_000)
            throw new ChannelProtocolException("Cloak returned an invalid channel directory count.");
        ChannelDirectorySnapshot? result;
        try { result = data.Deserialize<ChannelDirectorySnapshot>(DirectoryJson); }
        catch (JsonException exception) { throw new ChannelProtocolException("Cloak returned invalid channel directory metadata.", exception); }
        if (result is null || result.ScopeId != scopeId || result.ObservedAt.Kind == DateTimeKind.Unspecified
            || result.Channels is null || result.Channels.Count > 10_000)
            throw new ChannelProtocolException("Cloak returned invalid channel directory metadata.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in result.Channels)
        {
            if (item is null || !DirectoryText(item.NativeConversationId, 500, false) || !ids.Add(item.NativeConversationId)
                || !DirectoryText(item.Name, 500, true) || item.ParentId is not null && !DirectoryText(item.ParentId, 500, false)
                || item.AvailabilityNote is not null && !DirectoryText(item.AvailabilityNote, 1_000, true))
                throw new ChannelProtocolException("Cloak returned invalid channel directory metadata.");
            var expected = item.NativeType switch { 0 => "text", 1 => "voice", 4 => "forum", _ => "unsupported" };
            if (item.Kind is not ("text" or "voice" or "forum" or "unsupported") || item.CanBind != (item.Kind != "unsupported")
                || item.CanBind && (item.Kind != expected || item.ParentId is null || item.ParentId == item.NativeConversationId
                    || Guid.TryParse(item.ParentId, out var parent) && Guid.TryParse(item.NativeConversationId, out var id) && parent == id))
                throw new ChannelProtocolException("Cloak returned inconsistent channel directory types.");
        }
        return result with { ObservedAt = result.ObservedAt.ToUniversalTime(), Channels = Array.AsReadOnly(result.Channels.ToArray()) };
    }

    internal async Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(string scopeId, string query, string? channelId, CancellationToken token)
    {
        var data = await DirectoryOperationAsync("directory_users", scopeId, query, channelId, token);
        if (!data.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Array || users.GetArrayLength() > 25)
            throw new ChannelProtocolException("Cloak returned an invalid member directory count.");
        ChannelDirectoryUsers? result;
        try { result = data.Deserialize<ChannelDirectoryUsers>(DirectoryJson); }
        catch (JsonException exception) { throw new ChannelProtocolException("Cloak returned invalid member directory metadata.", exception); }
        if (result is null || result.ScopeId != scopeId || result.Query != query || result.MatchPolicy != "prefix"
            || result.ObservedAt.Kind == DateTimeKind.Unspecified || result.Users is null || result.Users.Count > 25)
            throw new ChannelProtocolException("Cloak returned invalid member directory metadata.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in result.Users)
            if (item is null || !DirectoryText(item.NativeUserId, 500, false) || !ids.Add(item.NativeUserId)
                || item.Username is not null && !DirectoryText(item.Username, 500, true)
                || item.DisplayName is not null && !DirectoryText(item.DisplayName, 500, true)
                || item.Nickname is not null && !DirectoryText(item.Nickname, 500, true)
                || item.AvatarUrl is not null && (!DirectoryText(item.AvatarUrl, 2048, false)
                    || !Uri.TryCreate(item.AvatarUrl, UriKind.Absolute, out var avatar) || avatar.Scheme is not ("https" or "http") || avatar.UserInfo.Length != 0))
                throw new ChannelProtocolException("Cloak returned invalid member directory metadata.");
        return result with { ObservedAt = result.ObservedAt.ToUniversalTime(), Users = Array.AsReadOnly(result.Users.ToArray()) };
    }

    private static bool DirectoryText(string? value, int maximum, bool empty) => value is not null
        && value.Length <= maximum && (empty || !string.IsNullOrWhiteSpace(value)) && TextBounds.IsPersistable(value);

    private async Task<JsonElement> DirectoryOperationAsync(string type, string scopeId, string? query, string? channelId, CancellationToken token)
    {
        using var operation = EnterOperation(token);
        token = operation.Token;
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<CloakDirectoryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = false;
        lock (_gate)
        {
            CheckPendingAdmission();
            if (_pendingDirectory.Count >= 4) throw new ChannelAuthenticationUnavailableException("Cloak directory admission is exhausted.");
            _pendingDirectory.Add(id, completion);
        }
        try
        {
            await WriteAsync(new { type, operationId = id, scopeId, query, channelId }, token, () => dispatched = true);
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            if (result.Data is { } data) return data;
            throw result.Retryable
                ? new ChannelAuthenticationUnavailableException(result.Error ?? "Cloak directory discovery is unavailable.")
                : new ChannelManagementValidationException(result.Error ?? "The requested Cloak directory is unavailable.");
        }
        catch (TimeoutException exception)
        { throw new ChannelAuthenticationUnavailableException("Cloak directory discovery did not finish before its timeout.", exception); }
        finally
        {
            // Cancellation/timeout does not cancel an upstream fetchChannels.
            // Retain its bounded admission until the actual result or process exit.
            if (!dispatched || completion.Task.IsCompleted) lock (_gate) _pendingDirectory.Remove(id);
        }
    }

    private static bool TryReadDirectoryResult(JsonElement value, out Guid id, out CloakDirectoryResult? result)
    {
        id = Guid.Empty; result = null;
        if (!value.TryGetProperty("operationId", out var operation) || operation.ValueKind != JsonValueKind.String
            || !Guid.TryParse(operation.GetString(), out id)
            || !value.TryGetProperty("succeeded", out var succeeded) || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("retryable", out var retryable) || retryable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        if (!succeeded.GetBoolean())
        {
            var error = value.TryGetProperty("error", out var text) && text.ValueKind == JsonValueKind.String
                ? CloakBridgeLauncher.Bound(text.GetString()!, 1_000) : "Cloak directory discovery failed.";
            result = new(null, retryable.GetBoolean(), error); return true;
        }
        if (!value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return false;
        result = new(data.Clone(), false, null); return true;
    }
}
