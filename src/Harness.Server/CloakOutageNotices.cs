using System.Globalization;
using System.Text.Json;

// The bridge's `notice` command (docs/channels.md#provider-outages): posts or deletes one plain provider-outage notice.
internal sealed partial class CloakBridgeProcess
{
    private readonly Dictionary<Guid, TaskCompletionSource<CloakNoticeResult>> _pendingNotices = [];

    internal sealed record CloakNoticeResult(bool Succeeded, bool Retryable, string? Error, string? MessageId = null, DateTime? SentAt = null);

    /// <summary>Posts the notice (content) and returns its receipt, or deletes the notice messageId (content null).</summary>
    internal async Task<ChannelOutageNoticePost?> OutageNoticeAsync(ChannelOutageNoticeTarget target, string? content,
        string? messageId, DateTime? sentAt, CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (target.ConversationKind is not ("direct" or "group")
            || target.ConversationKind == "group" && (target.Address.ScopeId is null || target.NativeTargetUserId is not null)
            || target.ConversationKind == "direct"
                && (target.Address.ScopeId is not null || target.Address.ThreadId is not null
                    || target.NativeGroupId is not null || target.NativeTargetUserId is null)
            || (content is null) == (messageId is null))
            throw new ChannelOutageNoticeNotRecoverableException("Cloak notice target is invalid.");
        var completion = new TaskCompletionSource<CloakNoticeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) { CheckPendingAdmission(); _pendingNotices.Add(operationId, completion); }
        try
        {
            await WriteAsync(new
            {
                type = "notice",
                operationId,
                action = content is null ? "delete" : "post",
                conversationKind = target.ConversationKind,
                scopeId = target.Address.ScopeId,
                conversationId = target.Address.ConversationId,
                threadId = target.Address.ThreadId,
                groupId = target.NativeGroupId,
                targetUserId = target.NativeTargetUserId,
                messageId,
                sentAt,
                content
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(TimeSpan.FromMinutes(1), cancellationToken);
            if (!result.Succeeded)
                throw result.Retryable
                    ? new ChannelProtocolException(result.Error ?? "Cloak could not update the outage notice.")
                    : new ChannelOutageNoticeNotRecoverableException(result.Error ?? "Cloak cannot update this outage notice.");
            if (content is null) return null;
            return result is { MessageId: { } id, SentAt: { } at } ? new(id, at)
                : throw new ChannelProtocolException("Cloak returned an outage notice without its message.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelProtocolException("Cloak did not report an outage-notice outcome before the timeout.", exception);
        }
        finally
        {
            lock (_gate) _pendingNotices.Remove(operationId);
        }
    }

    private void CompleteNotice(JsonElement value)
    {
        if (!TryReadNoticeResult(value, out var id, out var result)) return;
        TaskCompletionSource<CloakNoticeResult>? completion;
        lock (_gate) _pendingNotices.TryGetValue(id, out completion);
        completion?.TrySetResult(result);
    }

    // Under _gate, when the bridge stops: a post may or may not have reached Cloak; Core tries again.
    private void FailPendingNotices()
    {
        foreach (var completion in _pendingNotices.Values)
            completion.TrySetResult(new(false, true, "The Cloak bridge stopped before the outage notice was updated."));
    }

    internal static bool TryReadNoticeResult(JsonElement value, out Guid operationId, out CloakNoticeResult result)
    {
        result = new(false, true, null);
        if (!TryReadActivityResult(value, out operationId, out var outcome, "operationId")) return false;
        string? messageId = null;
        DateTime? sentAt = null;
        if (outcome.Succeeded && value.TryGetProperty("messageId", out var id))
        {
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 500 } text
                || text != text.Trim() || !TextBounds.IsPersistable(text)
                || !value.TryGetProperty("sentAt", out var at) || at.ValueKind != JsonValueKind.String
                || !DateTime.TryParse(at.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                return false;
            messageId = text;
            sentAt = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }
        result = new(outcome.Succeeded, outcome.Retryable, outcome.Error, messageId, sentAt);
        return true;
    }
}
