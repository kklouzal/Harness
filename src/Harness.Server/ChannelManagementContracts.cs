using System.Text.Json;

internal enum ChannelAuthenticationState
{
    NotRequired,
    Unconfigured,
    Authenticated,
    Invalid
}

internal static class ChannelAuthenticationStates
{
    internal static string ToStorage(this ChannelAuthenticationState state) => state switch
    {
        ChannelAuthenticationState.NotRequired => "not_required",
        ChannelAuthenticationState.Unconfigured => "unconfigured",
        ChannelAuthenticationState.Authenticated => "authenticated",
        ChannelAuthenticationState.Invalid => "invalid",
        _ => throw new InvalidOperationException("Unknown channel authentication state.")
    };

    internal static ChannelAuthenticationState Parse(string value) => value switch
    {
        "not_required" => ChannelAuthenticationState.NotRequired,
        "unconfigured" => ChannelAuthenticationState.Unconfigured,
        "authenticated" => ChannelAuthenticationState.Authenticated,
        "invalid" => ChannelAuthenticationState.Invalid,
        _ => throw new InvalidOperationException("Stored channel authentication state is invalid.")
    };

    internal static string ToApi(this ChannelAuthenticationState state) => state switch
    {
        ChannelAuthenticationState.NotRequired => "notRequired",
        ChannelAuthenticationState.Unconfigured => "unconfigured",
        ChannelAuthenticationState.Authenticated => "authenticated",
        ChannelAuthenticationState.Invalid => "invalid",
        _ => throw new InvalidOperationException("Unknown channel authentication state.")
    };

    internal static bool IsReady(this ChannelAuthenticationState state) =>
        state is ChannelAuthenticationState.NotRequired or ChannelAuthenticationState.Authenticated;
}

/// <summary>
/// A connection as a caller read it. <paramref name="StateNamespace"/> only locates adapter state on disk; it
/// grants nothing and names no owner. <paramref name="ConnectionGeneration"/>, when read from the row, makes
/// this context stale once the connection is fenced: its late callbacks reach no route.
/// </summary>
internal sealed record ChannelAccountContext(
    Guid Id,
    Guid StateNamespace,
    string Type,
    JsonElement Configuration,
    long? ConnectionGeneration = null);

internal sealed record ChannelAuthenticationStatus(
    bool Authenticated,
    string? DisplayName = null);

internal static class ChannelAuthenticationContract
{
    internal static ChannelAuthenticationStatus Validate(
        ChannelAuthenticationStatus? status)
    {
        if (status is null
            || status.DisplayName is { } displayName
                && (string.IsNullOrWhiteSpace(displayName)
                    || displayName != displayName.Trim()
                    || displayName.Length > 500
                    || !TextBounds.IsPersistable(displayName)))
            throw new ChannelProtocolException(
                "Channel plugin returned invalid authentication metadata.");
        return status;
    }
}

internal sealed record ChannelNativeAddress(
    string? ScopeId,
    string ConversationId,
    string? ThreadId);

internal static class ChannelManagementValidation
{
    internal const int MaxNameLength = 100;
    internal const int MaxDisplayNameLength = 500;
    internal const int MaxBindingDisplayNameLength = 200;
    internal const int MaxNativeIdentifierLength = 500;
    internal const int MaxAllowedUsers = 1_000;

    internal static string ValidateRequiredText(
        string? value,
        string label,
        int maximum)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized) || !TextBounds.IsPersistable(normalized) || normalized.Length > maximum)
            throw new ChannelManagementValidationException(
                $"{label} must contain 1 to {maximum} characters after trimming.");
        return normalized;
    }

    internal static string? ValidateOptionalText(
        string? value,
        string label,
        int maximum)
    {
        if (value is null) return null;
        return ValidateRequiredText(value, label, maximum);
    }

    internal static string ValidateNativeIdentifier(string? value, string label) =>
        ValidateRequiredText(value, label, MaxNativeIdentifierLength);

    internal static ChannelNativeAddress ValidateNativeAddress(ChannelNativeAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return new(
            ValidateOptionalText(address.ScopeId, "Native scope ID", MaxNativeIdentifierLength),
            ValidateNativeIdentifier(address.ConversationId, "Native conversation ID"),
            ValidateOptionalText(address.ThreadId, "Native thread ID", MaxNativeIdentifierLength));
    }
}

internal sealed class ChannelManagementValidationException(string message)
    : ArgumentException(message);

internal sealed class ChannelProtocolException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

internal sealed class ChannelAuthenticationUnavailableException(
    string message,
    Exception? inner = null) : Exception(message, inner);

internal sealed class ChannelActivityNotRecoverableException(string message)
    : Exception(message);

internal sealed class ChannelQuestionRetirementNotRecoverableException(string message)
    : Exception(message);

internal sealed class ChannelAttachmentUnavailableException(
    string message,
    bool retryable,
    Exception? inner = null) : Exception(message, inner)
{
    internal bool Retryable { get; } = retryable;
}

internal sealed class ChannelAttachmentLimitException(string message)
    : Exception(message);

/// <summary>
/// One inbound file is over Harness's per-file limit (<see cref="AttachmentLimits.MediaCeilingBytes"/>):
/// the message is still delivered, and the turn names the file as not attached.
/// <paramref name="byteLength"/> is the observed size when the adapter knows it.
/// </summary>
internal sealed class ChannelAttachmentTooLargeException(string message, long? byteLength = null)
    : Exception(message)
{
    internal long? ByteLength { get; } = byteLength;
}
