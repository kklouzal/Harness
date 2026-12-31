using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class ChannelRuntimeWakeSignal : CoalescingWakeSignal;

internal sealed record CloakRuntimeAccount(
    ChannelAccountContext Context,
    long Revision,
    CloakAccountConfiguration Configuration);

internal sealed record CloakForumTarget(string ScopeId, string ConversationId);

internal static class CloakBridgeConfigurationLimits
{
    internal const int MaxTargets = 100;
}

internal sealed record CloakForumTargetSet(
    IReadOnlyList<CloakForumTarget> Targets,
    bool Overflowed);

internal sealed record CloakVoiceTargetConfiguration(
    string ScopeId,
    string ConversationId);

internal sealed record CloakVoiceConfiguration(
    string? FollowUserId,
    IReadOnlyList<CloakVoiceTargetConfiguration> Targets,
    bool TargetsOverflowed = false);

internal sealed record CloakBindingTarget(
    string? ScopeId,
    string ConversationId,
    string? ThreadId,
    string ConversationKind,
    string RoutingMode,
    string ChannelMode);

internal sealed record CloakBindingTargetSet(
    IReadOnlyList<CloakBindingTarget> Targets,
    bool Overflowed);

internal sealed record CloakBindingVisibilityObservation(
    string? ScopeId,
    string ConversationId,
    string? ThreadId,
    bool Available,
    string? Reason);

internal sealed record CloakBindingVisibilitySnapshot(
    IReadOnlyList<CloakBindingVisibilityObservation> Observations,
    DateTime ObservedAt);

internal static class CloakBindingVisibilityMapper
{
    internal static CloakBindingVisibilitySnapshot Parse(JsonElement value)
    {
        if (!value.TryGetProperty("observations", out var observations)
            || observations.ValueKind != JsonValueKind.Array
            || observations.GetArrayLength() > CloakBridgeConfigurationLimits.MaxTargets)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid binding-visibility observations.");
        if (!value.TryGetProperty("observedAt", out var observedAtValue)
            || observedAtValue.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(observedAtValue.GetString())
            || observedAtValue.GetString()!.Length > 100
            || !ChannelTimestamps.TryParseUtc(observedAtValue.GetString(), out var observedAt))
            throw new ChannelProtocolException(
                "Cloak bridge returned an invalid binding-visibility timestamp.");

        var parsed = new List<CloakBindingVisibilityObservation>(
            observations.GetArrayLength());
        var keys = new HashSet<(string? ScopeId, string ConversationId, string? ThreadId)>();
        foreach (var observation in observations.EnumerateArray())
        {
            if (observation.ValueKind != JsonValueKind.Object
                || !TryNullableString(observation, "scopeId", out var scopeId)
                || !TryRequiredString(observation, "conversationId", out var conversationId)
                || !TryNullableString(observation, "threadId", out var threadId)
                || !observation.TryGetProperty("available", out var availableValue)
                || availableValue.ValueKind is not (
                    JsonValueKind.True or JsonValueKind.False)
                || !TryNullableString(observation, "reason", out var reason))
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid binding-visibility observation.");
            var available = availableValue.GetBoolean();
            if (scopeId is null
                || reason == "subconversation_unavailable" && threadId is null)
                throw new ChannelProtocolException(
                    "Cloak bridge returned inconsistent binding-visibility topology.");
            if (available != (reason is null))
                throw new ChannelProtocolException(
                    "Cloak bridge returned inconsistent binding-visibility state.");
            if (reason is not (null or "visibility_unknown"
                    or "view_permission_missing"
                    or "conversation_unavailable"
                    or "conversation_type_mismatch"
                    or "subconversation_unavailable"))
                throw new ChannelProtocolException(
                    "Cloak bridge returned an unknown binding-visibility reason.");
            if (!keys.Add((scopeId, conversationId!, threadId)))
                throw new ChannelProtocolException(
                    "Cloak bridge returned duplicate binding-visibility observations.");
            parsed.Add(new(scopeId, conversationId!, threadId, available, reason));
        }
        return new(parsed.AsReadOnly(), observedAt);
    }

    private static bool TryRequiredString(
        JsonElement value,
        string name,
        out string? result)
    {
        result = null;
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String) return false;
        result = property.GetString();
        return IsValidString(result);
    }

    private static bool TryNullableString(
        JsonElement value,
        string name,
        out string? result)
    {
        result = null;
        if (!value.TryGetProperty(name, out var property)) return false;
        if (property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind != JsonValueKind.String) return false;
        result = property.GetString();
        return IsValidString(result);
    }

    private static bool IsValidString(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 500
        && value == value.Trim();
}

internal sealed record CloakDisconnectRecoveryResult(
    bool Complete,
    int RecoveredCount,
    string? Warning);

internal static class CloakDisconnectRecoveryMapper
{
    internal static CloakDisconnectRecoveryResult Parse(JsonElement value)
    {
        if (!value.TryGetProperty("complete", out var completeValue)
            || completeValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("recoveredCount", out var recoveredCountValue)
            || recoveredCountValue.ValueKind != JsonValueKind.Number
            || !recoveredCountValue.TryGetInt32(out var recoveredCount)
            || recoveredCount is < 0 or > 1_000
            || !value.TryGetProperty("warning", out var warningValue))
            throw new ChannelProtocolException(
                "Cloak bridge returned an invalid disconnect-recovery result.");
        var complete = completeValue.GetBoolean();
        string? warning = null;
        if (warningValue.ValueKind == JsonValueKind.String)
        {
            warning = warningValue.GetString();
            if (string.IsNullOrWhiteSpace(warning)
                || warning.Length > 1_000
                || warning != warning.Trim())
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid disconnect-recovery warning.");
        }
        else if (warningValue.ValueKind != JsonValueKind.Null)
            throw new ChannelProtocolException(
                "Cloak bridge returned an invalid disconnect-recovery warning.");
        if (complete != (warning is null))
            throw new ChannelProtocolException(
                "Cloak bridge returned inconsistent disconnect-recovery state.");
        return new(complete, recoveredCount, warning);
    }
}

internal sealed class CloakRuntimeControl(
    IServiceProvider services,
    ChannelRuntimeWakeSignal wakeSignal)
{
    internal void Signal() => wakeSignal.Signal();

    internal Task StopAccountAsync(Guid accountId, CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .StopAccountAsync(accountId, cancellationToken);

    internal Task<IAsyncDisposable> BeginAuthenticationSuspensionAsync(Guid accountId, CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>().BeginAuthenticationSuspensionAsync(accountId, cancellationToken);

    internal void RequireAuthenticationSuspension(Guid accountId) =>
        services.GetRequiredService<CloakRuntimeHost>().RequireAuthenticationSuspension(accountId);

    internal Task SetTypingAsync(
        Guid accountId,
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .SetTypingAsync(accountId, indicator, isTyping, cancellationToken);

    internal Task SetActivityAsync(
        Guid accountId,
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .SetActivityAsync(accountId, target, activity, cancellationToken);

    internal Task RetireQuestionAsync(
        Guid accountId,
        ChannelQuestionRetirement retirement,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .RetireQuestionAsync(accountId, retirement, cancellationToken);

    internal Task<ChannelOutageNoticePost?> OutageNoticeAsync(Guid accountId, ChannelOutageNoticeTarget target, string? content,
        string? messageId, DateTime? sentAt, CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .OutageNoticeAsync(accountId, target, content, messageId, sentAt, cancellationToken);

    internal Task DownloadAttachmentAsync(
        Guid accountId,
        ChannelAttachmentReference attachment,
        Func<long, Stream> openDestination,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .DownloadAttachmentAsync(
                accountId, attachment, openDestination, cancellationToken);

    internal Task<CloakChannelResolution> ResolveChannelAsync(
        Guid accountId,
        ChannelNativeAddress address,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .ResolveChannelAsync(accountId, address, cancellationToken);

    internal Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        Guid accountId,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .ReadVoiceSessionAsync(accountId, cancellationToken);

    internal Task<ChannelDirectorySnapshot> ReadDirectoryAsync(Guid accountId, string scopeId, CancellationToken token) =>
        services.GetRequiredService<CloakRuntimeHost>().ReadDirectoryAsync(accountId, scopeId, token);

    internal Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(Guid accountId, string scopeId, string query,
        string? channelId, CancellationToken token) =>
        services.GetRequiredService<CloakRuntimeHost>().SearchDirectoryUsersAsync(accountId, scopeId, query, channelId, token);

    internal Task<ChannelVoiceSession> JoinVoiceAsync(
        Guid accountId,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .JoinVoiceAsync(accountId, target, cancellationToken);

    internal Task<ChannelVoiceLeave> LeaveVoiceAsync(
        Guid accountId,
        ChannelVoiceTarget room,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .LeaveVoiceAsync(accountId, room, cancellationToken);
}

internal static class CloakInboundMapper
{
    internal static ChannelInboundEnvelope Parse(JsonElement value)
    {
        var kind = Required(value, "kind", 50);
        if (kind is not ("message" or "command"))
            throw new ChannelProtocolException(
                "Cloak bridge returned an unknown event kind.");
        var commandName = Optional(value, "commandName", CommandNames.MaximumLength);
        if (kind == "command" != (commandName is not null)
            || commandName is not null && !CommandNames.IsValid(commandName))
            throw new ChannelProtocolException(
                "Cloak bridge returned an invalid command name.");
        var conversationKind = Required(value, "conversationKind", 20);
        if (conversationKind is not ("direct" or "group"))
            throw new ChannelProtocolException(
                "Cloak bridge returned an unknown conversation kind.");
        var address = ChannelManagementValidation.ValidateNativeAddress(new(
            Optional(value, "scopeId", 500), Required(value, "conversationId", 500),
            Optional(value, "threadId", 500)));
        if (conversationKind == "direct" && address.ScopeId is not null
            || conversationKind == "group" && address.ScopeId is null)
            throw new ChannelProtocolException(
                "Cloak bridge returned inconsistent message topology.");
        var content = Optional(value, "content", kind == "message" ? 20_000 : ChannelCommandArgument.MaximumLength);
        if (kind == "message" && string.IsNullOrWhiteSpace(content)
            || kind == "command" && content is not null
                && (string.IsNullOrWhiteSpace(content) || content != content.Trim()))
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid event content.");
        DateTime? occurredAt = null;
        if (Optional(value, "occurredAt", 100) is { } occurredText)
        {
            if (!ChannelTimestamps.TryParseUtc(occurredText, out var occurred))
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid timestamp.");
            occurredAt = occurred;
        }
        Guid? questionId = null;
        if (Optional(value, "questionId", 50) is { } question)
        {
            if (kind != "message" || !Guid.TryParse(question, out var parsedQuestion) || parsedQuestion == Guid.Empty)
                throw new ChannelProtocolException("Cloak bridge returned an invalid question identity.");
            questionId = parsedQuestion;
        }
        return new(
            Required(value, "eventKey", 500), kind, conversationKind, address,
            Required(value, "userId", 500), Optional(value, "userDisplayName", 500),
            Required(value, "messageId", 500), Optional(value, "groupId", 500),
            content, occurredAt, RepliedTo: ReadReply(value),
            Mentions: ReadMentions(value),
            Attachments: ReadAttachments(value, address), QuestionId: questionId,
            CommandName: commandName, NativeUserName: Optional(value, "userName", 500));
    }

    private static ChannelNativeReply? ReadReply(JsonElement value)
    {
        if (!value.TryGetProperty("repliedTo", out var reply)
            || reply.ValueKind == JsonValueKind.Null) return null;
        if (reply.ValueKind != JsonValueKind.Object)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid reply metadata.");
        DateTime? occurredAt = null;
        if (Optional(reply, "occurredAt", 100) is { } occurredText)
        {
            if (!ChannelTimestamps.TryParseUtc(occurredText, out var parsed))
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid reply timestamp.");
            occurredAt = parsed;
        }
        return new(Required(reply, "messageId", 500),
            Required(reply, "userId", 500), occurredAt,
            Optional(reply, "content", 4_000), Optional(reply, "userDisplayName", 500),
            Optional(reply, "userName", 500));
    }

    private static IReadOnlyList<ChannelMentionTarget> ReadMentions(JsonElement value)
    {
        if (!value.TryGetProperty("mentions", out var mentions)
            || mentions.ValueKind == JsonValueKind.Null)
            return Array.Empty<ChannelMentionTarget>();
        if (mentions.ValueKind != JsonValueKind.Array || mentions.GetArrayLength() > 100)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid mentions.");
        return mentions.EnumerateArray().Select(mention =>
            new ChannelMentionTarget(Required(mention, "kind", 20),
                Optional(mention, "nativeId", 500))).ToArray();
    }

    private static IReadOnlyList<ChannelAttachmentReference> ReadAttachments(
        JsonElement value,
        ChannelNativeAddress address)
    {
        if (!value.TryGetProperty("attachments", out var attachments)
            || attachments.ValueKind == JsonValueKind.Null)
            return Array.Empty<ChannelAttachmentReference>();
        if (attachments.ValueKind != JsonValueKind.Array
            || attachments.GetArrayLength() > AttachmentLimits.MaxChannelAttachmentReferences)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid attachments.");
        return attachments.EnumerateArray().Select(attachment =>
            new ChannelAttachmentReference(
                Required(attachment, "nativeId", 500),
                Required(attachment, "fileName", 255),
                Required(attachment, "kind", 20),
                Optional(attachment, "mediaType", 200), null, address)).ToArray();
    }

    private static string Required(JsonElement value, string name, int maximum) =>
        Optional(value, name, maximum)
        ?? throw new ChannelProtocolException(
            $"Cloak bridge returned an invalid {name} field.");

    private static string? Optional(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid {name} field.");
        var result = property.GetString();
        if (string.IsNullOrWhiteSpace(result) || result.Length > maximum)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid {name} field.");
        return result;
    }
}

internal static class CloakTopologyMapper
{
    internal static ChannelTopologyEvent Parse(JsonElement value)
    {
        DateTime? occurredAt = null;
        if (Read(value, "occurredAt", 100) is { } occurredText)
        {
            if (!ChannelTimestamps.TryParseUtc(occurredText, out var parsed))
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid topology timestamp.");
            occurredAt = parsed;
        }
        return ChannelTopologyContract.Validate(new(
            Read(value, "eventKey", 500)
            ?? throw new ChannelProtocolException(
                "Cloak bridge returned no topology event key."),
            Read(value, "kind", 100)
            ?? throw new ChannelProtocolException(
                "Cloak bridge returned no topology event kind."),
            Read(value, "scopeId", 500),
            Read(value, "conversationId", 500),
            Read(value, "subconversationId", 500),
            Read(value, "groupId", 500), occurredAt));
    }

    private static string? Read(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(property.GetString())
            || property.GetString()!.Length > maximum)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid topology {name} field.");
        return property.GetString();
    }
}

internal static class CloakMessageMutationMapper
{
    internal static ChannelMessageMutationEnvelope Parse(JsonElement value)
    {
        var kind = Required(value, "kind", 20);
        if (kind is not ("edit" or "delete"))
            throw new ChannelProtocolException(
                "Cloak bridge returned an unknown message mutation kind.");
        var scopeId = Optional(value, "scopeId", 500);
        var conversationId = Required(value, "conversationId", 500);
        return ChannelMessageMutationContract.Validate(new(
            Required(value, "eventKey", 500),
            kind,
            Required(value, "messageId", 500),
            scopeId,
            conversationId,
            Optional(value, "content", 20_000),
            ReadAttachments(value)));
    }

    private static IReadOnlyList<ChannelMessageMutationAttachment> ReadAttachments(
        JsonElement value)
    {
        if (!value.TryGetProperty("attachments", out var attachments)
            || attachments.ValueKind == JsonValueKind.Null)
            return Array.Empty<ChannelMessageMutationAttachment>();
        if (attachments.ValueKind != JsonValueKind.Array
            || attachments.GetArrayLength() > AttachmentLimits.MaxChannelAttachmentReferences)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid edited-message attachments.");
        return attachments.EnumerateArray().Select(attachment =>
            new ChannelMessageMutationAttachment(
                Required(attachment, "nativeId", 500),
                Required(attachment, "fileName", 255),
                Required(attachment, "kind", 20),
                Optional(attachment, "mediaType", 200))).ToArray();
    }

    private static string Required(JsonElement value, string name, int maximum) =>
        Optional(value, name, maximum)
        ?? throw new ChannelProtocolException(
            $"Cloak bridge returned an invalid mutation {name} field.");

    private static string? Optional(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(property.GetString())
            || property.GetString()!.Length > maximum)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid mutation {name} field.");
        return property.GetString();
    }
}

internal sealed class CloakRuntimeHost(
    IConfiguration configuration,
    CloakAdapterSettings settings,
    DatabaseInitializationReadiness readiness,
    CloakCredentialStore credentials,
    ICloakBridgeLauncher bridge,
    ChannelInboxStore inbox,
    ChannelMessageMutationService messageMutations,
    ChannelOutboxStore outbox,
    ChannelTopologyStore topology,
    ChannelVoiceIngressQueue voiceIngress,
    ChannelVoiceContextStore voiceContexts,
    CloakSpoolOwnership spools,
    ChannelRuntimeWakeSignal wakeSignal,
    ILogger<CloakRuntimeHost> logger,
    ChannelVoiceActivityLog? voiceActivity = null,
    ChannelLifecycleWakeSignal? lifecycleWake = null,
    ChannelMcpElicitationCardWakeSignal? cardWake = null,
    ChannelBindingNameBackfillSignal? nameBackfill = null) : BackgroundService, IChannelRuntimeTransport, ICloakMediaTransport, ICloakBotStateWriter,
    IChannelVoicePlayer
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Serialize desired-state capture/start and acknowledged stop. Reader callbacks use only _gate.
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CloakAuthenticationSuspensions _authenticationSuspensions = new();
    private readonly Dictionary<Guid, RunningAccount> _running = [];
    private readonly Dictionary<Guid, VoiceMetadataCatalog> _voiceMetadata = [];
    private readonly Dictionary<Guid, RetryState> _retries = [];
    private readonly Dictionary<Guid, Dictionary<string, string>> _permissionWarnings = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid,
        (ChannelAccountContext Connection, Dictionary<string, ScopePermission> Scopes)> _scopePermissions = [];
    private readonly Dictionary<Guid, Dictionary<string, string>> _forumWarnings = [];
    private readonly Dictionary<Guid, HashSet<string>> _forumTargetKeys = [];
    private readonly Dictionary<Guid, string> _attachmentWarnings = [];
    private readonly Dictionary<Guid, string> _bindingWarnings = [];
    private readonly Dictionary<Guid,
        HashSet<(string? ScopeId, string ConversationId, string? ThreadId)>>
        _visibilityUnknowns = [];
    private readonly Dictionary<Guid, string> _recoveryWarnings = [];
    private readonly Dictionary<Guid, string> _durableErrors = [];
    private readonly Dictionary<Guid, string> _transportErrors = [];
    private readonly Dictionary<Guid, string> _voiceIngressWarnings = [];
    private readonly Dictionary<Guid, string> _voiceSpeechWarnings = [];
    // Accounts whose current connection has asked for its channel names (ChannelBindingNames.BackfillAsync): once per
    // connection, so a transport reconnect within it does not ask again. Cleared when a connection starts or stops.
    private readonly HashSet<Guid> _namesRequested = [];

    public string ChannelType => CloakChannelAdapter.Type;

    internal void Signal() => wakeSignal.Signal();

    /// <summary>
    /// What an Administrator reads (Settings → Channels) after an utterance could not be transcribed or admitted; cleared by
    /// the next utterance that is. <paramref name="reason"/> is the failure's own message, when there is one.
    /// </summary>
    internal Task ReportVoiceIngressAsync(ChannelAccountContext account, bool succeeded, string? reason = null) =>
        ReportVoiceWarningAsync(_voiceIngressWarnings, account.Id, account, succeeded ? null
            : $"A voice utterance could not be transcribed or admitted{VoiceWarningReason(reason)} It was dropped and is not replayed. If this repeats, check the default speech-to-text provider in Settings → Providers.");

    /// <summary>
    /// The same for a reply that could not be spoken (<paramref name="failure"/>), cleared by the next reply that plays
    /// (null). Without it a missing or failing text-to-speech provider leaves the bot silent with nothing shown anywhere.
    /// </summary>
    public Task ReportVoiceSpeechAsync(Guid accountId, string? failure) =>
        ReportVoiceWarningAsync(_voiceSpeechWarnings, accountId, null, failure is null ? null
            : $"A voice reply could not be spoken{VoiceWarningReason(failure)} Its text is in the conversation's transcript. If this repeats, check the default text-to-speech provider in Settings → Providers.");

    private static string VoiceWarningReason(string? reason)
    {
        reason = reason is null ? "" : CloakBridgeLauncher.Bound(reason.ReplaceLineEndings(" ").Trim(), 300);
        return reason.Length == 0 ? "." : $": {reason}{(reason[^1] is '.' or '!' or '?' ? "" : ".")}";
    }

    // account is the context the report was made under, when the reporter holds one: a replacement runtime's
    // warning is never set or cleared by its predecessor's late result.
    private async Task ReportVoiceWarningAsync(Dictionary<Guid, string> warnings, Guid accountId,
        ChannelAccountContext? account, string? warning)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_running.TryGetValue(accountId, out var current) || current.Stopping
                || account is not null && !ReferenceEquals(current.Context, account)) return;
            if (warning is null)
            {
                if (!warnings.Remove(accountId, out var previous)) return;
                try
                {
                    await WriteRuntimeWarningAsync(_connectionString, current.Context, RuntimeWarningLocked(accountId), CancellationToken.None);
                }
                catch
                {
                    // Keep this transition pending if storage failed. The next
                    // success must retry clearing the durable warning.
                    warnings[accountId] = previous;
                    throw;
                }
            }
            else
            {
                warnings[accountId] = warning;
                await WriteRuntimeWarningAsync(_connectionString, current.Context, RuntimeWarningLocked(accountId), CancellationToken.None);
            }
        }
        finally { _gate.Release(); }
    }

    internal void RequireAuthenticationSuspension(Guid accountId)
    {
        settings.RequireManagedProcessLifetime();
        _authenticationSuspensions.RequireActive(accountId);
    }

    internal async Task<IAsyncDisposable> BeginAuthenticationSuspensionAsync(Guid accountId, CancellationToken cancellationToken)
    {
        settings.RequireManagedProcessLifetime();
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            var identity = _authenticationSuspensions.Reserve(accountId);
            try { await StopAccountCoreAsync(accountId, cancellationToken); }
            catch { _authenticationSuspensions.Finish(accountId, identity, cleanupConfirmed: false); throw; }
            return new AuthenticationSuspension(this, accountId, identity);
        }
        finally { _lifecycleGate.Release(); }
    }

    private sealed class AuthenticationSuspension(CloakRuntimeHost owner, Guid account, Guid identity) : IAsyncDisposable
    {
        private readonly object _gate = new();
        private Task? _release;
        public ValueTask DisposeAsync()
        {
            lock (_gate) return new(_release ??= owner.ReleaseAuthenticationSuspensionAsync(account, identity));
        }
    }

    private async Task ReleaseAuthenticationSuspensionAsync(Guid accountId, Guid identity)
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            try
            {
                await bridge.CleanupHeldAccountAsync(accountId);
                await spools.JoinAccountAsync(accountId, CancellationToken.None);
                spools.ReopenAccount(accountId);
            }
            catch { _authenticationSuspensions.Finish(accountId, identity, cleanupConfirmed: false); throw; }
            _authenticationSuspensions.Finish(accountId, identity, cleanupConfirmed: true);
            wakeSignal.Signal();
        }
        finally { _lifecycleGate.Release(); }
    }

    internal async Task StopAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (_authenticationSuspensions.IsActive(accountId))
                throw new ChannelAuthenticationUnavailableException("Cloak authentication owns this account; stop cannot race its canonical keystore.");
            await StopAccountCoreAsync(accountId, cancellationToken);
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task StopAccountCoreAsync(Guid accountId, CancellationToken cancellationToken)
    {
        settings.RequireManagedProcessLifetime();
        voiceContexts.RemoveAccount(accountId);
        var failures = new List<Exception>();
        try { spools.CloseAccount(accountId); }
        catch (Exception exception) { failures.Add(exception); }
        try { voiceIngress.CancelAccount(accountId); }
        catch (Exception exception) { failures.Add(exception); }
        RunningAccount? running = null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _voiceMetadata.Remove(accountId);
            if (_running.TryGetValue(accountId, out var found))
            {
                running = found;
                _running[accountId] = found with { Ready = false, Stopping = true };
                voiceContexts.RemoveAccount(accountId);
            }
            _retries.Remove(accountId);
            _permissionWarnings.Remove(accountId);
            _forumWarnings.Remove(accountId);
            _forumTargetKeys.Remove(accountId);
            _attachmentWarnings.Remove(accountId);
            _bindingWarnings.Remove(accountId);
            _visibilityUnknowns.Remove(accountId);
            _recoveryWarnings.Remove(accountId);
            _durableErrors.Remove(accountId);
            _transportErrors.Remove(accountId);
            _voiceIngressWarnings.Remove(accountId);
            _voiceSpeechWarnings.Remove(accountId);
            _namesRequested.Remove(accountId);
        }
        finally { _gate.Release(); }
        // Native playback owns transferred leases. Join it before awaiting those
        // leases, while independently cancelled STT/TTS consumers may unwind.
        if (running is not null)
            try { await DisposeAccountProcessAsync(running); }
            catch (Exception exception) { failures.Add(exception); }
        try { await bridge.CleanupHeldAccountAsync(accountId); }
        catch (Exception exception) { failures.Add(exception); }
        try { await spools.JoinAccountAsync(accountId, cancellationToken); }
        catch (Exception exception) { failures.Add(exception); }
        if (failures.Count > 0)
            throw new ChannelAuthenticationUnavailableException("Cloak account cleanup is held until native and server consumers settle; account state was not cleared.", new AggregateException(failures));
        await _gate.WaitAsync(cancellationToken);
        try { _running.Remove(accountId); }
        finally { _gate.Release(); }
        // Physical cleanup is already proved. A later metadata failure must not
        // leak a server admission tombstone when no auth operation owns it.
        if (!_authenticationSuspensions.IsHeld(accountId)) spools.ReopenAccount(accountId);
        await MarkStoppedAsync(accountId, cancellationToken);
        wakeSignal.Signal();
    }

    private async Task DisposeAccountProcessAsync(RunningAccount running)
    {
        try { await running.Process.DisposeAsync(); }
        catch (Exception cleanup)
        {
            const string error = "Cloak adapter cleanup is unconfirmed; reconnect is blocked while the process remains owned. Retry stopping the account to retry cleanup.";
            await _gate.WaitAsync();
            try { _durableErrors[running.AccountId] = error; }
            finally { _gate.Release(); }
            try { await WriteStatusAsync(running.Context, "error", null, null, error, CancellationToken.None); }
            catch (Exception persistence) { throw new AggregateException("Cloak cleanup failed and its durable warning could not be written.", cleanup, persistence); }
            throw;
        }
    }

    public async Task<ChannelSendResult> SendAsync(
        Guid accountId,
        ChannelDelivery delivery,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new(ChannelSendOutcome.AccountUnavailable, "Cloak account is not connected.")
            : await process.SendAsync(delivery, cancellationToken);
    }

    // Work that found the account not connected waits for it without using attempts: sends deferred as AccountUnavailable,
    // and question cards waiting to be retired. Once it is ready again neither waits out its delay. A storage failure here
    // loses nothing: the sends are claimed after their delay. The connection's first ready also asks for its bindings'
    // missing channel names, which a background worker fills in.
    private async Task AccountReadyAsync(Guid accountId)
    {
        // The bridge drops the targets it is sent while it still logs in: they are sent again now.
        wakeSignal.Signal();
        cardWake?.AccountConnected(accountId);
        if (nameBackfill is not null)
        {
            bool first;
            await _gate.WaitAsync();
            try { first = _namesRequested.Add(accountId); }
            finally { _gate.Release(); }
            if (first) nameBackfill.AccountConnected(accountId);
        }
        try { await outbox.ReleaseAccountAsync(accountId, CancellationToken.None); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Cloak account {AccountId} is connected, but its deferred deliveries could not be released; they are retried after their delay",
                    accountId);
        }
    }

    internal async Task SetTypingAsync(
        Guid accountId,
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is not null)
            await process.SetTypingAsync(indicator, isTyping, cancellationToken);
    }

    private static ChannelVoiceActivityEntry UtteranceDrop(ChannelAccountContext account, CloakVoiceUtterance utterance,
        string outcome) =>
        new(null, account.Id, "utterance", utterance.StartedAt ?? utterance.OccurredAt ?? DateTime.UtcNow,
            utterance.ScopeId, utterance.ConversationId, utterance.NativeUserId, utterance.EndedAt,
            utterance.NativeMessageId, Detail: new { outcome, turn = utterance.Turn });

    // A bridge voice_event (bot_attached, bot_detached, receive_repair, key_update). Diagnostics only:
    // anything malformed is dropped.
    internal static ChannelVoiceActivityEntry? ReadVoiceEvent(ChannelAccountContext account, JsonElement value)
    {
        string? Text(string name, int maximum = 500) =>
            value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            && property.GetString() is { Length: > 0 } text && text.Length <= maximum ? text : null;
        var kind = Text("kind");
        if (kind is not ("bot_attached" or "bot_detached" or "receive_repair" or "key_update")) return null;
        var occurredAt = DateTime.TryParse(Text("occurredAt", 100), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed) ? parsed : DateTime.UtcNow;
        int? participants = value.TryGetProperty("participants", out var count) && count.ValueKind == JsonValueKind.Number
            && count.TryGetInt32(out var number) && number >= 0 ? number : null;
        var reason = Text("reason", 50);
        return new(null, account.Id, kind, occurredAt, Text("scopeId"), Text("conversationId"),
            Text("userId"), Detail: kind switch
            {
                "bot_attached" => new { participants },
                "receive_repair" => (object)new { reason },
                _ => null
            });
    }

    public async Task SetBotStateAsync(
        Guid accountId,
        string scopeId,
        bool thinking,
        int ttlSeconds,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is null)
            throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        await process.SetBotStateAsync(scopeId, thinking, ttlSeconds, cancellationToken);
    }

    internal async Task SetActivityAsync(
        Guid accountId,
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is null)
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        await process.SetActivityAsync(target, activity, cancellationToken);
    }

    internal async Task RetireQuestionAsync(
        Guid accountId,
        ChannelQuestionRetirement retirement,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is null)
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        await process.RetireQuestionAsync(retirement, cancellationToken);
    }

    internal async Task<ChannelOutageNoticePost?> OutageNoticeAsync(Guid accountId, ChannelOutageNoticeTarget target, string? content,
        string? messageId, DateTime? sentAt, CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        return await process.OutageNoticeAsync(target, content, messageId, sentAt, cancellationToken);
    }

    internal async Task DownloadAttachmentAsync(
        Guid accountId,
        ChannelAttachmentReference attachment,
        Func<long, Stream> openDestination,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAttachmentUnavailableException(
                "The Cloak account is not connected.", retryable: true);
        await process.DownloadAttachmentAsync(attachment, openDestination, cancellationToken);
    }

    internal async Task<CloakChannelResolution> ResolveChannelAsync(
        Guid accountId,
        ChannelNativeAddress address,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        return await process.ResolveChannelAsync(address, cancellationToken);
    }

    public async Task<CloakMediaUserResult> LookupMediaUserAsync(Guid accountId, ChannelVoiceTarget target, string query, CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        return await process.LookupMediaUserAsync(target, query, cancellationToken);
    }

    internal async Task<ChannelDirectorySnapshot> ReadDirectoryAsync(Guid accountId, string scopeId, CancellationToken token)
    {
        var process = await ReadReadyProcessAsync(accountId, token)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        var result = await process.ReadDirectoryAsync(scopeId, token);
        if (!ReferenceEquals(process, await ReadReadyProcessAsync(accountId, token)))
            throw new ChannelAuthenticationUnavailableException("The Cloak runtime changed during directory discovery.");
        return result;
    }

    internal async Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(Guid accountId, string scopeId,
        string query, string? channelId, CancellationToken token)
    {
        var process = await ReadReadyProcessAsync(accountId, token)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        var result = await process.SearchDirectoryUsersAsync(scopeId, query, channelId, token);
        if (!ReferenceEquals(process, await ReadReadyProcessAsync(accountId, token)))
            throw new ChannelAuthenticationUnavailableException("The Cloak runtime changed during member discovery.");
        return result;
    }

    public async Task<IReadOnlyList<CloakMediaStream>> ReadMediaStreamsAsync(
        Guid accountId, ChannelVoiceTarget target, CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        return await process.ReadMediaStreamsAsync(target, cancellationToken);
    }

    public async Task<JsonElement> MusicAsync(
        Guid accountId, string scopeId, IReadOnlyList<string> conversationIds, string requesterTag,
        CloakToolArguments arguments, string? requester, CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        return await process.MusicAsync(scopeId, conversationIds, requesterTag, arguments, requester, cancellationToken);
    }

    public async Task<CloakCaptureResult> CaptureMediaAsync(
        Guid accountId, ChannelVoiceTarget target, CloakToolArguments arguments, CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
        return await process.CaptureMediaAsync(target, arguments, cancellationToken);
    }

    internal async Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new("disconnected")
            : await process.ReadVoiceSessionAsync(cancellationToken);
    }

    public async Task<ChannelVoiceSession> ReadPlaybackSessionAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new("disconnected")
            : await process.ReadPlaybackSessionAsync(cancellationToken);
    }

    internal async Task<ChannelVoiceSession> JoinVoiceAsync(
        Guid accountId,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        return await process.JoinVoiceAsync(target, cancellationToken);
    }

    internal async Task<ChannelVoiceLeave> LeaveVoiceAsync(
        Guid accountId,
        ChannelVoiceTarget room,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new(false, new("disconnected"))
            : await process.LeaveVoiceAsync(room, cancellationToken);
    }

    // Ownership transfers at entry, including cancellation or an unavailable account.
    public async Task<CloakSpoolOwnership.Lease?> ReserveOwnedAudioAsync(
        Guid accountId, string audioPath, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_running.TryGetValue(accountId, out var running) || !running.Ready || running.Stopping
                || _authenticationSuspensions.IsHeld(accountId) || spools.IsAccountClosed(accountId)
                || !running.Process.IsAcceptingOperations || running.Process.HasExited) return null;
            // Native readiness and server registration have one admission point;
            // no stale pre-auth session snapshot can create a post-cutover writer.
            return spools.Reserve(accountId, audioPath, ".audio", "N");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops the bot's audio in its voice channel (the voice stop word); nothing to stop when the account is not connected.</summary>
    internal async Task StopVoicePlaybackAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is not null) await process.StopVoicePlaybackAsync(cancellationToken);
    }

    /// <param name="awaitQuiet">Hold the audio until nobody in the room is speaking (the first chunk of
    /// a reply: docs/channels.md, "Speaking into dead air").</param>
    public async Task<ChannelVoicePlayback> PlayOwnedAudioAsync(
        Guid accountId,
        ChannelVoiceTarget target,
        CloakSpoolOwnership.Lease spool,
        CancellationToken cancellationToken,
        bool awaitQuiet = false,
        bool continues = false,
        Guid? firstDeliveryId = null)
    {
        var transferred = false;
        Exception? primary = null;
        try
        {
            if (spool.Account != accountId)
                throw new ChannelProtocolException("Cloak playback spool account identity is invalid.");
            spool.Token.ThrowIfCancellationRequested();
            var process = await ReadReadyProcessAsync(accountId, cancellationToken)
                ?? throw new ChannelAuthenticationUnavailableException("The Cloak account is not connected.");
            transferred = true;
            return await process.PlayOwnedAudioAsync(target, spool, cancellationToken, awaitQuiet, continues, firstDeliveryId);
        }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            if (!transferred)
            {
                try
                {
                    spool.Finish();
                }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Cloak playback was unavailable and owned audio cleanup failed.", primary, cleanup); }
            }
        }
    }

    private async Task<CloakBridgeProcess?> ReadReadyProcessAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _running.TryGetValue(accountId, out var running)
                   && !_authenticationSuspensions.IsHeld(accountId) && !spools.IsAccountClosed(accountId)
                   && running.Ready && !running.Stopping && running.Process.IsAcceptingOperations && !running.Process.HasExited
                ? running.Process : null;
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var failed = false;
                try { await SynchronizeAsync(stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    failed = true;
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Cloak account synchronization failed");
                }
                await WaitForWorkAsync(failed, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // HTTP authentication may still own a verification bridge. Closing
            // admission does not free its keys/process while verification runs.
            var authentication = _authenticationSuspensions.CloseAdmissionAndJoinAsync();
            var failures = new List<Exception>();
            RunningAccount[] processes;
            await _lifecycleGate.WaitAsync(CancellationToken.None);
            try
            {
                await _gate.WaitAsync(CancellationToken.None);
                try
                {
                    processes = _running.Values.ToArray();
                    foreach (var running in processes)
                    {
                        _running[running.AccountId] = running with { Ready = false, Stopping = true };
                        _voiceMetadata.Remove(running.AccountId);
                        voiceContexts.RemoveAccount(running.AccountId);
                    }
                }
                finally { _gate.Release(); }
            }
            finally { _lifecycleGate.Release(); }
            var cleanup = processes.Select(async running => await running.Process.DisposeAsync()).ToArray();
            try { await Task.WhenAll(cleanup); }
            catch
            {
                foreach (var task in cleanup)
                    if (task.Exception is { } fault) failures.AddRange(fault.InnerExceptions);
            }
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                for (var index = 0; index < cleanup.Length; index++)
                    if (cleanup[index].IsCompletedSuccessfully
                        && _running.TryGetValue(processes[index].AccountId, out var current)
                        && ReferenceEquals(current.Process, processes[index].Process))
                        _running.Remove(processes[index].AccountId);
            }
            finally { _gate.Release(); }
            try { await authentication.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count > 0)
                throw new AggregateException("Cloak shutdown completed independent cleanup attempts, but retained owners remain unconfirmed.", failures);
        }
    }

    // A changed connection, binding or account signals. Otherwise a pass is due after one that failed, and for what only this
    // process sees: a bridge that ended or is still to be cleaned up, and one that waits to be started again.
    private async Task WaitForWorkAsync(bool failed, CancellationToken cancellationToken)
    {
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!await wakeSignal.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken))
        {
            if (failed || spools.HasClosedAccounts
                || System.Diagnostics.Stopwatch.GetElapsedTime(since) >= wakeSignal.Idle(TimeSpan.Zero)) return;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_retries.Count > 0 || _running.Values.Any(running =>
                        running.Stopping || !running.Process.IsAcceptingOperations || running.Process.HasExited)) return;
            }
            finally { _gate.Release(); }
        }
    }

    internal async Task SynchronizeAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try { await SynchronizeCoreAsync(cancellationToken); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task SynchronizeCoreAsync(CancellationToken cancellationToken)
    {
        var desired = await ReadDesiredAsync(cancellationToken);
        var closed = new HashSet<Guid>();
        foreach (var accountId in desired.Keys.ToArray())
        {
            if (_authenticationSuspensions.IsHeld(accountId)) { desired.Remove(accountId); continue; }
            if (!spools.IsAccountClosed(accountId)) continue;
            closed.Add(accountId);
            var account = desired[accountId];
            desired.Remove(accountId);
            try { await StopAccountCoreAsync(accountId, cancellationToken); }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                const string warning = "Cloak server/native cleanup remains held; new runtime and speech admission are blocked until actual consumers and exact artifacts settle.";
                await _gate.WaitAsync(cancellationToken);
                try { _durableErrors[accountId] = warning; }
                finally { _gate.Release(); }
                await WriteStatusAsync(account.Context, "error", null, null, warning, cancellationToken);
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Cloak account {AccountId} retained server spool cleanup ownership", accountId);
            }
        }
        var forumTargets = await ReadForumTargetsAsync(
            _connectionString, cancellationToken);
        var voiceConfigurations = await ReadVoiceConfigurationsAsync(
            _connectionString, cancellationToken);
        var bindingTargets = await ReadBindingTargetsAsync(
            _connectionString, cancellationToken);
        List<(RunningAccount Account, bool Exited)> stopped = [];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var (id, running) in _running.ToArray())
            {
                if (closed.Contains(id)) continue; // Already attempted all native/server joins this pass.
                if (!desired.TryGetValue(id, out var account)
                    || account.Revision != running.Revision
                    || running.Stopping
                    || !running.Process.IsAcceptingOperations
                    || running.Process.HasExited)
                {
                    _running[id] = running with { Ready = false, Stopping = true };
                    _voiceMetadata.Remove(id);
                    voiceContexts.RemoveAccount(id);
                    _forumTargetKeys.Remove(id);
                    var exited = running.Process.HasExited
                                 && desired.TryGetValue(id, out account)
                                 && account.Revision == running.Revision;
                    stopped.Add((running, exited));
                    if (exited) ScheduleRetryLocked(id, running.Revision);
                    else
                    {
                        _retries.Remove(id);
                        _permissionWarnings.Remove(id);
                        _forumWarnings.Remove(id);
                        _attachmentWarnings.Remove(id);
                        _bindingWarnings.Remove(id);
                        _visibilityUnknowns.Remove(id);
                        _recoveryWarnings.Remove(id);
                        _durableErrors.Remove(id);
                        _transportErrors.Remove(id);
                        _voiceIngressWarnings.Remove(id);
                        _voiceSpeechWarnings.Remove(id);
                        _namesRequested.Remove(id);
                    }
                }
            }
        }
        finally { _gate.Release(); }
        var released = new List<(RunningAccount Account, bool Exited)>(stopped.Count);
        foreach (var item in stopped)
        {
            try { await DisposeAccountProcessAsync(item.Account); }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Its warning is stored and its process stays owned (Stopping), so the next pass retries this cleanup.
                // The other accounts still start, stop and receive their configuration.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Cloak account {AccountId} retained its adapter process; cleanup is retried",
                        item.Account.AccountId);
                continue;
            }
            released.Add(item);
            await _gate.WaitAsync(cancellationToken);
            try { _running.Remove(item.Account.AccountId); }
            finally { _gate.Release(); }
        }
        foreach (var (running, exited) in released)
            if (exited)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(
                        "Cloak account {AccountId} adapter process exited unexpectedly; " +
                        "restart is scheduled",
                        running.AccountId);
                await MarkExitedAsync(running.AccountId, cancellationToken);
            }
            else await MarkStoppedAsync(running.AccountId, cancellationToken);

        foreach (var account in desired.Values)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_running.ContainsKey(account.Context.Id)) continue;
                if (_retries.TryGetValue(account.Context.Id, out var retry))
                {
                    if (retry.Revision != account.Revision)
                        _retries.Remove(account.Context.Id);
                    else if (System.Diagnostics.Stopwatch.GetElapsedTime(retry.ScheduledAt) < retry.Delay)
                        continue;
                }
            }
            finally { _gate.Release(); }
            await StartAccountAsync(account, voiceConfigurations.GetValueOrDefault(account.Context.Id)
                ?? new(null, []), cancellationToken);
        }

        RunningAccount[] runningAccounts;
        await _gate.WaitAsync(cancellationToken);
        // A process whose cleanup is unconfirmed takes no commands.
        try { runningAccounts = _running.Values.Where(running => !running.Stopping).ToArray(); }
        finally { _gate.Release(); }
        foreach (var running in runningAccounts)
        {
            var forum = forumTargets.GetValueOrDefault(running.AccountId)
                ?? new(Array.Empty<CloakForumTarget>(), false);
            var targets = forum.Targets;
            var bindings = bindingTargets.GetValueOrDefault(running.AccountId)
                ?? new(Array.Empty<CloakBindingTarget>(), false);
            var voice = voiceConfigurations.GetValueOrDefault(running.AccountId)
                ?? new(null, []);
            var dispatchedForumTargets = forum.Overflowed
                ? Array.Empty<CloakForumTarget>()
                : targets;
            var dispatchedVoice = voice.TargetsOverflowed
                ? new CloakVoiceConfiguration(null, [])
                : voice;
            var targetKeys = dispatchedForumTargets.Select(target =>
                    $"{target.ScopeId}\n{target.ConversationId}")
                .ToHashSet(StringComparer.Ordinal);
            ChannelAccountContext? update = null;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_running.TryGetValue(running.AccountId, out var current)
                    && ReferenceEquals(current.Process, running.Process))
                {
                    InstallVoiceMetadataLocked(current.Context, current.Revision, dispatchedVoice);
                    _forumTargetKeys[running.AccountId] = targetKeys;
                    var changed = PruneForumWarningsLocked(
                        running.AccountId, targetKeys);
                    changed |= SetBindingWarningLocked(
                        running.AccountId,
                        ConfigurationOverflowWarning(
                            bindings.Overflowed, forum.Overflowed,
                            voice.TargetsOverflowed));
                    changed |= PruneVisibilityUnknownsLocked(
                        running.AccountId,
                        bindings.Overflowed
                            ? Array.Empty<CloakBindingTarget>()
                            : bindings.Targets);
                    if (changed && desired.TryGetValue(
                            running.AccountId, out var account))
                        update = account.Context;
                }
            }
            finally { _gate.Release(); }
            if (update is { } context)
                await PersistRuntimeWarningAsync(context, cancellationToken);
            await running.Process.SetForumTargetsAsync(
                dispatchedForumTargets, cancellationToken);
            await running.Process.SetVoiceConfigurationAsync(
                dispatchedVoice, cancellationToken);
            await running.Process.SetBindingTargetsAsync(
                bindings.Overflowed
                    ? Array.Empty<CloakBindingTarget>()
                    : bindings.Targets,
                cancellationToken);
        }
    }

    private async Task StartAccountAsync(
        CloakRuntimeAccount account,
        CloakVoiceConfiguration voice,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _permissionWarnings.Remove(account.Context.Id);
            _forumWarnings.Remove(account.Context.Id);
            _forumTargetKeys.Remove(account.Context.Id);
            _attachmentWarnings.Remove(account.Context.Id);
            _bindingWarnings.Remove(account.Context.Id);
            _visibilityUnknowns.Remove(account.Context.Id);
            _recoveryWarnings.Remove(account.Context.Id);
            _durableErrors.Remove(account.Context.Id);
            _transportErrors.Remove(account.Context.Id);
            _voiceIngressWarnings.Remove(account.Context.Id);
            _voiceSpeechWarnings.Remove(account.Context.Id);
            _namesRequested.Remove(account.Context.Id);
        }
        finally { _gate.Release(); }
        await WriteStatusAsync(
            account.Context, "starting", null, null, null, cancellationToken);
        try
        {
            var token = await credentials.ReadTokenAsync(account.Context, cancellationToken)
                        ?? throw new ChannelAuthenticationUnavailableException(
                            "Stored Cloak credentials are unavailable.");
            // A failed pre-registration startup may be retained by the launcher
            // rather than _running. Join that reader before freezing its final
            // persisted observation floor for the replacement generation.
            await bridge.CleanupHeldAccountAsync(account.Context.Id);
            var nativeObservedAtFloor = await ChannelNativeAvailability.ReadObservedAtFloorAsync(
                _connectionString, account.Context.Id, cancellationToken);
            var readyObserved = 0;
            await _gate.WaitAsync(cancellationToken);
            try { InstallVoiceMetadataLocked(account.Context, account.Revision, voice); }
            finally { _gate.Release(); }
            var process = await bridge.StartAsync(
                account.Context, account.Configuration, token,
                credentials.PrepareKeystorePath(account.Context), verification: false,
                value =>
                {
                    if (value.TryGetProperty("type", out var eventType))
                    {
                        if (eventType.GetString() == "ready") Interlocked.Exchange(ref readyObserved, 1);
                        else if (eventType.GetString() == "fatal") Interlocked.Exchange(ref readyObserved, 0);
                        else if (eventType.GetString() == "lifecycle" && value.TryGetProperty("status", out var status))
                        {
                            if (status.GetString() == "ready") Interlocked.Exchange(ref readyObserved, 1);
                            else if (status.GetString() is "disconnected" or "reconnecting") Interlocked.Exchange(ref readyObserved, 0);
                        }
                    }
                    return HandleEventAsync(account.Context, account.Revision, value);
                }, cancellationToken, nativeObservedAtFloor: nativeObservedAtFloor);
            var registered = false;
            try
            {
                await _gate.WaitAsync(cancellationToken);
                try
                {
                    registered = _running.TryAdd(account.Context.Id,
                        new(account.Context.Id, account.Revision, process, account.Context,
                            Ready: Volatile.Read(ref readyObserved) == 1));
                }
                finally { _gate.Release(); }
                // Retain any prior failure count until the bridge emits ready.
                // Process creation alone does not prove that login, presence
                // publication, and the rest of startup have succeeded.
                // A ready event handled before registration found no runtime to mark ready; release here instead.
                if (registered && Volatile.Read(ref readyObserved) == 1)
                    await AccountReadyAsync(account.Context.Id);
            }
            finally
            {
                // The reader callback also acquires _gate. Join it only after
                // releasing that gate, including cancellation before registration.
                if (!registered)
                {
                    try { await process.DisposeAsync(); }
                    catch (Exception cleanup)
                    {
                        const string error = "Cloak adapter cleanup before registration is unconfirmed; reconnect is blocked until cleanup succeeds.";
                        await _gate.WaitAsync();
                        try
                        {
                            _running.TryAdd(account.Context.Id, new(account.Context.Id, account.Revision,
                                process, account.Context, Ready: false, Stopping: true));
                            _durableErrors[account.Context.Id] = error;
                        }
                        finally { _gate.Release(); }
                        try { await WriteStatusAsync(account.Context, "error", null, null, error, CancellationToken.None); }
                        catch (Exception persistence) { throw new AggregateException("Cloak pre-registration cleanup and warning persistence failed.", cleanup, persistence); }
                        throw;
                    }
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Cloak account {AccountId} could not start",
                    account.Context.Id);
            var error = SafeError(exception);
            await _gate.WaitAsync(cancellationToken);
            try { _durableErrors[account.Context.Id] = error; }
            finally { _gate.Release(); }
            await WriteStatusAsync(account.Context, "error", null, null,
                error, cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            try { ScheduleRetryLocked(account.Context.Id, account.Revision); }
            finally { _gate.Release(); }
        }
        finally
        {
            await _gate.WaitAsync();
            try
            {
                if (!_running.TryGetValue(account.Context.Id, out var current) || current.Stopping
                    || current.Revision != account.Revision || !ReferenceEquals(current.Context, account.Context))
                    RemoveVoiceMetadataLocked(account.Context, account.Revision);
            }
            finally { _gate.Release(); }
        }
    }

    private async Task HandleEventAsync(
        ChannelAccountContext account,
        long revision,
        JsonElement value)
    {
        await _gate.WaitAsync();
        try
        {
            if (_running.TryGetValue(account.Id, out var observed)
                && (observed.Stopping || observed.Revision != revision || !ReferenceEquals(observed.Context, account))) return;
        }
        finally { _gate.Release(); }
        if (!value.TryGetProperty("type", out var typeValue)) return;
        var eventType = typeValue.GetString();
        if (eventType is "inbound" or "voice_utterance" or "voice_context"
            && (_authenticationSuspensions.IsHeld(account.Id) || spools.IsAccountClosed(account.Id))) return;
        switch (eventType)
        {
            case "ready":
                {
                    var identity = CloakBridgeLauncher.ReadIdentity(value);
                    var registered = false;
                    await _gate.WaitAsync();
                    try
                    {
                        if (_running.TryGetValue(account.Id, out var running))
                        {
                            _running[account.Id] = running with { Ready = true };
                            registered = true;
                        }
                        _retries.Remove(account.Id);
                        _transportErrors.Remove(account.Id);
                        await WriteStatusAsync(account, "ready", identity.BotId,
                            identity.DisplayName, RuntimeWarningLocked(account.Id),
                            CancellationToken.None);
                    }
                    finally { _gate.Release(); }
                    if (logger.IsEnabled(LogLevel.Information))
                        logger.LogInformation(
                            "Cloak account {AccountId} connected as bot {BotId}",
                            account.Id, identity.BotId);
                    // Before registration, registration releases them once it marks the runtime ready.
                    if (registered) await AccountReadyAsync(account.Id);
                    break;
                }
            case "permissions":
                {
                    if (!TryReadPermissions(value, out var serverId,
                        out var viewText, out var messageSend,
                        out var embedLink,
                        out var uploadFile,
                        out var sendInThread, out var reactionAdd,
                        out var messageReadHistory,
                        out var commands,
                        out var voiceConnect,
                        out var voiceListen,
                        out var voiceSpeak))
                        throw new ChannelProtocolException("Cloak returned invalid permissions metadata.");
                    var observedAt = ReadPermissionObservedAt(value);
                    await _gate.WaitAsync();
                    try { ObserveVoiceScopeAuthorityLocked(account, revision, serverId!, viewText && voiceListen, observedAt); }
                    finally { _gate.Release(); }
                    if (observedAt is { } at)
                        await ObserveScopePermissionAsync(account, serverId!, viewText, at);
                    bool changed;
                    await _gate.WaitAsync();
                    try
                    {
                        if (!_permissionWarnings.TryGetValue(account.Id, out var warnings))
                            _permissionWarnings[account.Id] = warnings = [];
                        if (viewText && messageSend && embedLink && uploadFile
                            && sendInThread && reactionAdd
                            && messageReadHistory && commands && voiceConnect && voiceListen && voiceSpeak)
                            changed = warnings.Remove(serverId!);
                        else
                        {
                            var missing = new List<string>(11);
                            if (!viewText) missing.Add("view_text");
                            if (!messageSend) missing.Add("message_send");
                            if (!embedLink) missing.Add("embed_link");
                            if (!uploadFile) missing.Add("upload_file");
                            if (!sendInThread) missing.Add("send_in_thread");
                            if (!reactionAdd) missing.Add("reaction_add");
                            if (!messageReadHistory) missing.Add("message_read_history");
                            if (!commands) missing.Add("commands");
                            if (!voiceConnect) missing.Add("voice_connect");
                            if (!voiceListen) missing.Add("voice_listen");
                            if (!voiceSpeak) missing.Add("voice_speak");
                            var warning = $"Cloak server {serverId} has not granted: {string.Join(", ", missing)}.";
                            changed = !warnings.TryGetValue(serverId!, out var current) || current != warning;
                            warnings[serverId!] = warning;
                        }
                    }
                    finally { _gate.Release(); }
                    if (changed)
                        await PersistRuntimeWarningAsync(
                            account, CancellationToken.None);
                    break;
                }
            case "inbound":
                await inbox.ReceiveAsync(
                    account, CloakInboundMapper.Parse(value), CancellationToken.None);
                break;
            case "message_mutation":
                await messageMutations.ReceiveAsync(
                    account, CloakMessageMutationMapper.Parse(value),
                    CancellationToken.None);
                break;
            case "binding_visibility":
                {
                    var snapshot = CloakBindingVisibilityMapper.Parse(value);
                    await SettleScopePermissionsAsync(account, snapshot);
                    await ApplyBindingVisibilityAsync(
                        _connectionString, account, snapshot,
                        CancellationToken.None);
                    var unknown = snapshot.Observations.Count(
                        observation => observation.Reason == "visibility_unknown");
                    bool changed;
                    await _gate.WaitAsync();
                    try
                    {
                        changed = UpdateVisibilityUnknownsLocked(
                            account.Id, snapshot.Observations);
                    }
                    finally { _gate.Release(); }
                    if (unknown > 0)
                    {
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(
                                "Cloak account {AccountId} reported unknown visibility " +
                                "for {BindingCount} configured bindings",
                                account.Id, unknown);
                    }
                    if (changed)
                        await PersistRuntimeWarningAsync(
                            account, CancellationToken.None);
                    break;
                }
            case "topology":
                {
                    var topologyEvent = CloakTopologyMapper.Parse(value);
                    await topology.ReceiveAsync(
                        account, topologyEvent, CancellationToken.None);
                    if (topologyEvent.Kind is not (
                            "scope_unavailable" or "conversation_unavailable"))
                        break;
                    bool changed;
                    await _gate.WaitAsync();
                    try
                    {
                        changed = false;
                        var prefix = $"{topologyEvent.NativeScopeId}\n";
                        var exact = topologyEvent.NativeConversationId is null
                            ? null
                            : $"{prefix}{topologyEvent.NativeConversationId}";
                        if (topologyEvent.Kind == "scope_unavailable"
                            && _permissionWarnings.TryGetValue(
                                account.Id, out var permissionWarnings))
                        {
                            changed = permissionWarnings.Remove(
                                topologyEvent.NativeScopeId!);
                            if (permissionWarnings.Count == 0)
                                _permissionWarnings.Remove(account.Id);
                        }
                        if (_forumWarnings.TryGetValue(account.Id, out var forumWarnings))
                        {
                            foreach (var key in forumWarnings.Keys.ToArray())
                            {
                                if (exact is null
                                        ? key.StartsWith(prefix, StringComparison.Ordinal)
                                        : key == exact)
                                    changed |= forumWarnings.Remove(key);
                            }
                            if (forumWarnings.Count == 0)
                                _forumWarnings.Remove(account.Id);
                        }
                        if (_forumTargetKeys.TryGetValue(account.Id, out var targetKeys))
                        {
                            foreach (var key in targetKeys.ToArray())
                                if (exact is null
                                        ? key.StartsWith(prefix, StringComparison.Ordinal)
                                        : key == exact)
                                    targetKeys.Remove(key);
                            if (targetKeys.Count == 0)
                                _forumTargetKeys.Remove(account.Id);
                        }
                    }
                    finally { _gate.Release(); }
                    if (changed)
                        await PersistRuntimeWarningAsync(
                            account, CancellationToken.None);
                    break;
                }
            case "attachment_capability":
                {
                    if (!value.TryGetProperty("available", out var availableValue)
                        || availableValue.ValueKind is not (
                            JsonValueKind.True or JsonValueKind.False)) break;
                    await _gate.WaitAsync();
                    try
                    {
                        if (availableValue.GetBoolean())
                            _attachmentWarnings.Remove(account.Id);
                        else
                            _attachmentWarnings[account.Id] =
                                "Cloak encrypted attachments are unavailable: " +
                                (ReadOptionalError(value)
                                 ?? "the bot REST lane could not be opened.");
                    }
                    finally { _gate.Release(); }
                    await PersistRuntimeWarningAsync(
                        account, CancellationToken.None);
                    break;
                }
            case "voice_context":
                {
                    if (!value.TryGetProperty("session", out var sessionValue)
                        || !CloakBridgeProcess.TryReadVoiceSession(sessionValue, out var parsedSession))
                        throw new ChannelProtocolException("Cloak returned invalid voice context session metadata.");
                    var session = parsedSession!;
                    session = ChannelVoiceContract.Validate(session);
                    Guid? sessionId = null;
                    if (!value.TryGetProperty("sessionId", out var idValue))
                        throw new ChannelProtocolException("Cloak returned missing voice context session identity.");
                    if (session.Status == "connected")
                    {
                        if (idValue.ValueKind != JsonValueKind.String || !Guid.TryParse(idValue.GetString(), out var parsedId)
                            || parsedId == Guid.Empty)
                            throw new ChannelProtocolException("Cloak returned invalid voice context session identity.");
                        sessionId = parsedId;
                    }
                    else if (idValue.ValueKind != JsonValueKind.Null)
                        throw new ChannelProtocolException("Cloak returned inconsistent disconnected voice context identity.");
                    await _gate.WaitAsync();
                    try
                    {
                        if (_running.TryGetValue(account.Id, out var running) && !running.Stopping
                            && running.Revision == revision && ReferenceEquals(running.Context, account))
                        {
                            var allowed = session.Status == "connected" && session.CanListen && sessionId is not null
                                && _voiceMetadata.TryGetValue(account.Id, out var catalog) && catalog.Matches(account, revision)
                                && catalog.Targets.Contains((session.ScopeId!, session.ConversationId!))
                                && (!catalog.Authority.TryGetValue(session.ScopeId!, out var authority) || authority.Allowed);
                            voiceContexts.Observe(account, revision, allowed ? sessionId : null, session);
                        }
                    }
                    finally { _gate.Release(); }
                    break;
                }
            case "voice_utterance":
                try
                {
                    var utterance = CloakVoiceUtterance.Parse(value);
                    voiceContexts.TryCapture(account, utterance, out var context);
                    if (context is null)
                    {
                        if (voiceActivity is not null)
                            await voiceActivity.RecordAsync(UtteranceDrop(account, utterance, "dropped_no_voice_context"),
                                CancellationToken.None);
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "Dropped voice utterance from {NativeUserId} on account {AccountId}: no current voice context owns its session",
                                utterance.NativeUserId, account.Id);
                        // No active matching session owns this completed WAV.
                        // Existing exact-path ownership rules guard its retirement.
                        voiceIngress.DeleteIfOwned(account.Id, utterance.AudioPath);
                        break;
                    }
                    if (!voiceIngress.TryEnqueue(account, utterance, context))
                    {
                        if (voiceActivity is not null)
                            await voiceActivity.RecordAsync(UtteranceDrop(account, utterance, "dropped_admission_full"),
                                CancellationToken.None);
                        await ReportVoiceIngressAsync(account, succeeded: false);
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(
                                "Cloak voice admission is full or closed; rejected completed utterance for account {AccountId}",
                                account.Id);
                    }
                }
                catch (ChannelProtocolException exception) when (!spools.IsAccountClosed(account.Id))
                {
                    // A malformed/replayed frame grants no authority to unlink
                    // another queued consumer's path. Native settlement and the
                    // serialized orphan sweep own rejected unregistered files.
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception,
                            "Cloak returned an invalid voice utterance for account {AccountId}",
                            account.Id);
                }
                break;
            case "dropped":
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    var reason = value.TryGetProperty("reason", out var reasonValue)
                                 && reasonValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(reasonValue.GetString()!, 100)
                        : "invalid_inbound";
                    var eventKey = value.TryGetProperty("eventKey", out var keyValue)
                                   && keyValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(keyValue.GetString()!, 500)
                        : "(unknown)";
                    logger.LogWarning(
                            "Cloak dropped inbound event {EventKey} for account {AccountId}: {Reason}",
                            eventKey, account.Id, reason);
                }
                break;
            case "forum_poll":
                {
                    var scopeId = value.TryGetProperty("scopeId", out var scopeValue)
                                  && scopeValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(scopeValue.GetString()!, 500)
                        : "(unknown)";
                    var conversationId = value.TryGetProperty(
                                             "conversationId", out var conversationValue)
                                         && conversationValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(conversationValue.GetString()!, 500)
                        : "(unknown)";
                    var targetKey = $"{scopeId}\n{conversationId}";
                    var pollError = ReadOptionalError(value);
                    await _gate.WaitAsync();
                    try
                    {
                        if (!_forumTargetKeys.TryGetValue(account.Id, out var targetKeys)
                            || !targetKeys.Contains(targetKey)) return;
                        if (!_forumWarnings.TryGetValue(account.Id, out var warnings))
                            _forumWarnings[account.Id] = warnings = [];
                        if (pollError is null) warnings.Remove(targetKey);
                        else warnings[targetKey] = $"Cloak forum recovery failed: {pollError}";
                    }
                    finally { _gate.Release(); }
                    await PersistRuntimeWarningAsync(
                        account, CancellationToken.None);
                    if (pollError is not null)
                    {
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(
                                "Cloak forum polling failed for {ScopeId}/{ConversationId} " +
                                "on account {AccountId}: {Error}",
                                scopeId, conversationId, account.Id, pollError);
                    }
                    else if (logger.IsEnabled(LogLevel.Information))
                    {
                        var postCount = value.TryGetProperty(
                                            "postCount", out var postCountValue)
                                        && postCountValue.ValueKind == JsonValueKind.Number
                                        && postCountValue.TryGetInt32(out var posts)
                            ? posts : 0;
                        var recoveredCount = value.TryGetProperty(
                                                 "recoveredCount", out var recoveredValue)
                                             && recoveredValue.ValueKind == JsonValueKind.Number
                                             && recoveredValue.TryGetInt32(out var recovered)
                            ? recovered : 0;
                        logger.LogInformation(
                                "Cloak forum polling inspected {PostCount} posts and " +
                                "recovered {RecoveredCount} messages for " +
                                "{ScopeId}/{ConversationId} on account {AccountId}",
                                postCount, recoveredCount, scopeId, conversationId, account.Id);
                    }
                    break;
                }
            case "send_rejected":
                if (ReadRejection(value) is { } rejection)
                    await outbox.ApplyRejectionAsync(
                        account, rejection.DeliveryId, rejection.Code, rejection.Error,
                        "exact", CancellationToken.None);
                break;
            case "disconnect_recovery":
                {
                    var recovery = CloakDisconnectRecoveryMapper.Parse(value);
                    bool changed;
                    await _gate.WaitAsync();
                    try
                    {
                        changed = recovery.Complete
                            ? _recoveryWarnings.Remove(account.Id)
                            : SetRecoveryWarningLocked(account.Id, recovery.Warning!);
                    }
                    finally { _gate.Release(); }
                    if (recovery.Complete)
                    {
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "Cloak account {AccountId} completed disconnect recovery " +
                                "with {RecoveredCount} recovered messages",
                                account.Id, recovery.RecoveredCount);
                    }
                    else
                    {
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(
                                "Cloak account {AccountId} completed partial disconnect " +
                                "recovery with {RecoveredCount} recovered messages: {Warning}",
                                account.Id, recovery.RecoveredCount, recovery.Warning);
                    }
                    if (changed)
                        await PersistRuntimeWarningAsync(
                            account, CancellationToken.None);
                    break;
                }
            case "lifecycle":
                {
                    var status = value.TryGetProperty("status", out var statusValue)
                        ? statusValue.GetString() : null;
                    if (status is "reconnecting" or "disconnected")
                    {
                        voiceContexts.RemoveAccount(account.Id, revision);
                        var error = status == "disconnected"
                            ? ReadOptionalError(value)
                              ?? "Cloak transport disconnected unexpectedly."
                            : null;
                        string? warning;
                        await _gate.WaitAsync();
                        try
                        {
                            if (_running.TryGetValue(account.Id, out var running))
                                _running[account.Id] = running with { Ready = false };
                            _transportErrors[account.Id] = error
                                ?? "Cloak transport is reconnecting.";
                            warning = RuntimeWarningLocked(account.Id);
                            await WriteStatusAsync(account,
                                status == "reconnecting" ? "reconnecting" : "error",
                                null, null, warning, CancellationToken.None);
                        }
                        finally { _gate.Release(); }
                        if (status == "reconnecting")
                        {
                            if (logger.IsEnabled(LogLevel.Information))
                                logger.LogInformation(
                                    "Cloak account {AccountId} is reconnecting", account.Id);
                        }
                        else
                        {
                            if (logger.IsEnabled(LogLevel.Warning))
                                logger.LogWarning(
                                    "Cloak account {AccountId} disconnected: {Error}",
                                    account.Id, error);
                        }
                    }
                    else if (status == "ready")
                    {
                        string? warning;
                        var registered = false;
                        await _gate.WaitAsync();
                        try
                        {
                            if (_running.TryGetValue(account.Id, out var running))
                            {
                                _running[account.Id] = running with { Ready = true };
                                registered = true;
                            }
                            _transportErrors.Remove(account.Id);
                            warning = RuntimeWarningLocked(account.Id);
                            await WriteStatusAsync(account, "ready", null, null, warning,
                                CancellationToken.None);
                        }
                        finally { _gate.Release(); }
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "Cloak account {AccountId} reconnected", account.Id);
                        if (registered) await AccountReadyAsync(account.Id);
                    }
                    break;
                }
            case "fatal":
                {
                    voiceContexts.RemoveAccount(account.Id, revision);
                    var error = ReadOptionalError(value) ?? "Cloak adapter failed.";
                    await _gate.WaitAsync();
                    try
                    {
                        RemoveVoiceMetadataLocked(account, revision);
                        if (_running.TryGetValue(account.Id, out var running))
                            _running[account.Id] = running with { Ready = false };
                        _durableErrors[account.Id] = error;
                        await WriteStatusAsync(account, "error", null, null,
                            error, CancellationToken.None);
                    }
                    finally { _gate.Release(); }
                    var category = CloakBridgeLauncher.ReadFatalCategory(value);
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(
                            "Cloak account {AccountId} reported fatal adapter failure " +
                            "({Category}): {Error}",
                            account.Id, category ?? "unclassified", error);
                    if (category == "credentials_rejected")
                    {
                        if (await MarkAuthenticationInvalidAsync(
                                account, revision, CancellationToken.None))
                        {
                            // The revoked token can never recover, but the identity
                            // and conversation keystore must survive reauthentication.
                            credentials.ClearToken(account);
                        }
                    }
                    break;
                }
            case "voice_event":
                {
                    if (voiceActivity is not null && ReadVoiceEvent(account, value) is { } entry)
                        await voiceActivity.RecordAsync(entry, CancellationToken.None);
                    break;
                }
            case "diagnostic":
                {
                    var message = value.TryGetProperty("message", out var messageValue)
                                  && messageValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(messageValue.GetString()!, 4_000)
                        : "(none)";
                    if (logger.IsEnabled(LogLevel.Information))
                        logger.LogInformation("Cloak account {AccountId} diagnostic: {Message}", account.Id, message);
                    break;
                }
            case "error":
                {
                    var error = ReadOptionalError(value)
                                ?? "Cloak adapter reported an error.";
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(
                            "Cloak account {AccountId} adapter error: {Error}",
                            account.Id, error);
                    break;
                }
        }
    }

    private async Task<Dictionary<Guid, CloakRuntimeAccount>> ReadDesiredAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, state_namespace, type, configuration::text, revision, connection_generation
            FROM channel_accounts
            WHERE type = 'cloak' AND enabled AND retired_at IS NULL
              AND authentication_state = 'authenticated';
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<Guid, CloakRuntimeAccount>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var context = new ChannelAccountContext(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                ChannelConfiguration.Parse(reader.GetString(3)), reader.GetInt64(5));
            result.Add(context.Id, new(context, reader.GetInt64(4),
                CloakAccountConfiguration.Parse(context.Configuration)));
        }
        return result;
    }

    internal static async Task<Dictionary<Guid, CloakForumTargetSet>>
        ReadForumTargetsAsync(
            string connectionString,
            CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT account.id, target.native_scope_id,
                   target.native_conversation_id
            FROM channel_accounts account
            CROSS JOIN LATERAL (
                SELECT binding.native_scope_id,
                       binding.native_conversation_id, binding.id
                FROM channel_bindings binding
                WHERE binding.account_id=account.id
                  AND binding.owner_user_id=@owner
                  AND binding.enabled AND binding.native_available
                  AND binding.channel_mode='text'
                  AND binding.conversation_kind='group'
                  AND binding.routing_mode='subconversation'
                  AND binding.native_scope_id IS NOT NULL
                  AND binding.native_thread_id IS NULL
                LIMIT @overflow_ordinal
            ) target
            WHERE account.type='cloak' AND account.enabled AND account.retired_at IS NULL
              AND account.authentication_state='authenticated'
            ORDER BY account.id, target.native_scope_id,
                     target.native_conversation_id, target.id;
            """;
        var mutable = new Dictionary<Guid, (List<CloakForumTarget> Targets, bool Overflowed)>();
        foreach (var owner in await ChannelOwners.ActiveAsync(connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue(
                "overflow_ordinal", CloakBridgeConfigurationLimits.MaxTargets + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var accountId = reader.GetGuid(0);
                if (!mutable.TryGetValue(accountId, out var item))
                {
                    item = ([], false);
                    mutable.Add(accountId, item);
                }
                if (item.Targets.Count >= CloakBridgeConfigurationLimits.MaxTargets)
                {
                    mutable[accountId] = (item.Targets, true);
                    continue;
                }
                item.Targets.Add(new(reader.GetString(1), reader.GetString(2)));
            }
        }
        return mutable.ToDictionary(
            item => item.Key,
            item => new CloakForumTargetSet(
                item.Value.Targets.OrderBy(target => target.ScopeId, StringComparer.Ordinal)
                    .ThenBy(target => target.ConversationId, StringComparer.Ordinal).ToList().AsReadOnly(),
                item.Value.Overflowed));
    }

    internal static async Task<Dictionary<Guid, CloakVoiceConfiguration>>
        ReadVoiceConfigurationsAsync(
            string connectionString,
            CancellationToken cancellationToken)
    {
        const string sql = """
            WITH accounts AS (
                SELECT id
                FROM channel_accounts
                WHERE type='cloak' AND enabled AND retired_at IS NULL
                  AND authentication_state='authenticated'
            )
            SELECT a.id, target.native_scope_id, target.native_conversation_id
            FROM accounts a
            CROSS JOIN LATERAL (
                SELECT binding.id AS binding_id, binding.native_scope_id,
                       binding.native_conversation_id
                FROM channel_bindings binding
                WHERE binding.account_id=a.id
                  AND binding.owner_user_id=@owner
                  AND binding.enabled AND binding.native_available
                  AND binding.channel_mode='voice'
                  AND binding.conversation_kind='group'
                  AND binding.routing_mode='single'
                  AND binding.native_scope_id IS NOT NULL
                  AND binding.native_thread_id IS NULL
                LIMIT @target_overflow_ordinal
            ) target
            ORDER BY a.id, target.native_scope_id,
                     target.native_conversation_id, target.binding_id;
            """;
        // Following is the connection's, known with or without a binding; targets are each owner's bindings.
        var mutable = new Dictionary<Guid, MutableVoiceConfiguration>();
        await using (var connection = await SystemDb.OpenAsync(connectionString, cancellationToken))
        await using (var follow = new NpgsqlCommand("""
            SELECT id, voice_follow_target_user_id FROM channel_accounts
            WHERE type='cloak' AND enabled AND retired_at IS NULL AND authentication_state='authenticated';
            """, connection))
        await using (var reader = await follow.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                mutable.Add(reader.GetGuid(0), new(reader.IsDBNull(1) ? null : reader.GetString(1)));
        foreach (var owner in await ChannelOwners.ActiveAsync(connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue(
                "target_overflow_ordinal", CloakBridgeConfigurationLimits.MaxTargets + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!mutable.TryGetValue(reader.GetGuid(0), out var item)) continue;
                if (item.Targets.Count >= CloakBridgeConfigurationLimits.MaxTargets)
                {
                    item.TargetsOverflowed = true;
                    continue;
                }
                item.Targets.Add(new(reader.GetString(1), reader.GetString(2)));
            }
        }
        return mutable.ToDictionary(
            item => item.Key,
            item => new CloakVoiceConfiguration(
                item.Value.FollowUserId,
                item.Value.Targets.OrderBy(target => target.ScopeId, StringComparer.Ordinal)
                    .ThenBy(target => target.ConversationId, StringComparer.Ordinal).ToList().AsReadOnly(),
                item.Value.TargetsOverflowed));
    }

    internal static async Task<Dictionary<Guid, CloakBindingTargetSet>>
        ReadBindingTargetsAsync(
            string connectionString,
            CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT account.id, target.native_scope_id,
                   target.native_conversation_id, target.native_thread_id,
                   target.conversation_kind, target.routing_mode,
                   target.channel_mode
            FROM channel_accounts account
            CROSS JOIN LATERAL (
                SELECT binding.native_scope_id,
                       binding.native_conversation_id, binding.native_thread_id,
                       binding.conversation_kind, binding.routing_mode,
                       binding.channel_mode, binding.id
                FROM channel_bindings binding
                WHERE binding.account_id=account.id
                  AND binding.owner_user_id=@owner
                  AND binding.enabled
                LIMIT @overflow_ordinal
            ) target
            WHERE account.type='cloak' AND account.enabled AND account.retired_at IS NULL
              AND account.authentication_state='authenticated'
            ORDER BY account.id, target.native_scope_id NULLS FIRST,
                     target.native_conversation_id,
                     target.native_thread_id NULLS FIRST, target.id;
            """;
        var mutable = new Dictionary<Guid, (List<CloakBindingTarget> Targets, bool Overflowed)>();
        foreach (var owner in await ChannelOwners.ActiveAsync(connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue(
                "overflow_ordinal", CloakBridgeConfigurationLimits.MaxTargets + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var accountId = reader.GetGuid(0);
                if (!mutable.TryGetValue(accountId, out var item))
                {
                    item = ([], false);
                    mutable.Add(accountId, item);
                }
                if (item.Targets.Count >= CloakBridgeConfigurationLimits.MaxTargets)
                {
                    mutable[accountId] = (item.Targets, true);
                    continue;
                }
                item.Targets.Add(new(
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6)));
            }
        }
        return mutable.ToDictionary(
            item => item.Key,
            item => new CloakBindingTargetSet(
                item.Value.Targets.OrderBy(target => target.ScopeId ?? "", StringComparer.Ordinal)
                    .ThenBy(target => target.ConversationId, StringComparer.Ordinal)
                    .ThenBy(target => target.ThreadId ?? "", StringComparer.Ordinal).ToList().AsReadOnly(),
                item.Value.Overflowed));
    }

    // The bridge repeats every server's permissions about once a second. A repeat changes no fact, and writing it would
    // rewrite the permission and every text binding of that server, so only a change is written.
    private async Task ObserveScopePermissionAsync(ChannelAccountContext account, string scope, bool viewText, DateTime observedAt)
    {
        var scopes = ScopePermissions(account);
        if (scopes.TryGetValue(scope, out var last))
        {
            if (observedAt <= last.ObservedAt) return; // As the stored fact: only a newer observation counts.
            if (viewText == last.ViewText)
            {
                scopes[scope] = last with { ObservedAt = observedAt, Stored = false };
                return;
            }
            scopes.Remove(scope); // Unknown until the write has succeeded.
        }
        await StoreScopePermissionAsync(account, scopes, scope, viewText, observedAt);
    }

    // A visibility snapshot can also deny a server's view permission, and it can be older than a repeat that was not
    // written. That repeat is written first, so the stored fact refuses the older denial; a newer denial makes the next
    // permissions line a change again.
    private async Task SettleScopePermissionsAsync(ChannelAccountContext account, CloakBindingVisibilitySnapshot snapshot)
    {
        var scopes = ScopePermissions(account);
        foreach (var scope in snapshot.Observations.Where(observation => observation.Reason == "view_permission_missing")
                     .Select(observation => observation.ScopeId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray())
        {
            if (!scopes.TryGetValue(scope, out var last)) continue;
            if (last.ObservedAt < snapshot.ObservedAt) scopes.Remove(scope);
            else if (!last.Stored) await StoreScopePermissionAsync(account, scopes, scope, last.ViewText, last.ObservedAt);
        }
    }

    private async Task StoreScopePermissionAsync(ChannelAccountContext account, Dictionary<string, ScopePermission> scopes,
        string scope, bool viewText, DateTime observedAt)
    {
        await ChannelNativeAvailability.ApplyScopePermissionObservationAsync(
            _connectionString, account.Id, scope, viewText, observedAt, CancellationToken.None);
        scopes[scope] = new(viewText, observedAt, Stored: true);
    }

    // Read and changed only by the account's own bridge reader, one line at a time. A bridge started later has a context of
    // its own and starts with nothing known.
    private Dictionary<string, ScopePermission> ScopePermissions(ChannelAccountContext account)
    {
        if (_scopePermissions.TryGetValue(account.Id, out var known) && ReferenceEquals(known.Connection, account)) return known.Scopes;
        var scopes = new Dictionary<string, ScopePermission>(StringComparer.Ordinal);
        _scopePermissions[account.Id] = (account, scopes);
        return scopes;
    }

    internal static async Task ApplyBindingVisibilityAsync(
        string connectionString,
        ChannelAccountContext account,
        CloakBindingVisibilitySnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var definitive = snapshot.Observations
            .Where(observation => observation.Reason != "visibility_unknown")
            .ToArray();
        if (definitive.Length == 0) return;
        // One connection, any number of binding owners: each observation applies to whichever owner's binding
        // holds that address, in that owner's transaction, and is a no-op for the others.
        foreach (var owner in await ChannelOwners.OfConnectionAsync(connectionString, account.Id, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
            foreach (var observation in definitive)
                await ChannelNativeAvailability.ApplyCompleteBindingObservationAsync(ownerDb.Connection, ownerDb.Transaction,
                    owner, account.Id, observation.ScopeId, observation.ConversationId,
                    observation.ThreadId, observation.Available, observation.Reason, snapshot.ObservedAt, cancellationToken);
            await ownerDb.CommitAsync(cancellationToken);
        }
    }

    // A fenced identity queued every owner's binding suspension; the lifecycle worker applies it now rather
    // than at its next sweep. Admission and delivery are refused meanwhile (harness_channel_lineage_current).
    private async Task WriteStatusAsync(
        ChannelAccountContext account,
        string status,
        string? botId,
        string? displayName,
        string? error,
        CancellationToken cancellationToken)
    {
        if (await WriteStatusAsync(_connectionString, account, status, botId, displayName, error, cancellationToken))
            lifecycleWake?.Signal();
    }

    private async Task PersistRuntimeWarningAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await WriteRuntimeWarningAsync(
                _connectionString, account, RuntimeWarningLocked(account.Id),
                cancellationToken);
        }
        finally { _gate.Release(); }
    }

    internal static async Task WriteRuntimeWarningAsync(
        string connectionString,
        ChannelAccountContext account,
        string? warning,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_account_runtime
            SET last_error=@warning, updated_at=clock_timestamp()
            WHERE account_id=@account_id;
            """;
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", account.Id);
        command.Parameters.Add("warning", NpgsqlDbType.Text).Value =
            (object?)(warning is null
                ? null
                : CloakBridgeLauncher.Bound(warning, 1_000)) ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records the runtime status; true when a different reported identity fenced the connection.</summary>
    internal static async Task<bool> WriteStatusAsync(
        string connectionString,
        ChannelAccountContext account,
        string status,
        string? botId,
        string? displayName,
        string? error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO channel_account_runtime (
                account_id, status, bot_id, bot_display_name,
                last_error, connected_at)
            VALUES (
                @account_id, @status, @bot_id, @display_name,
                @error, CASE WHEN @status = 'ready' THEN clock_timestamp() ELSE NULL END)
            ON CONFLICT (account_id) DO UPDATE
            SET status = EXCLUDED.status,
                bot_id = COALESCE(EXCLUDED.bot_id, channel_account_runtime.bot_id),
                bot_display_name = COALESCE(
                    EXCLUDED.bot_display_name, channel_account_runtime.bot_display_name),
                last_error = EXCLUDED.last_error,
                connected_at = CASE
                    WHEN EXCLUDED.status = 'ready'
                         AND channel_account_runtime.status <> 'ready'
                      THEN clock_timestamp()
                    WHEN EXCLUDED.status <> 'ready' THEN NULL
                    ELSE channel_account_runtime.connected_at
                END,
                updated_at = clock_timestamp();
            """;
        try
        {
            await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("account_id", account.Id);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.Add("bot_id", NpgsqlDbType.Text).Value =
                (object?)botId ?? DBNull.Value;
            command.Parameters.Add("display_name", NpgsqlDbType.Text).Value =
                (object?)displayName ?? DBNull.Value;
            command.Parameters.Add("error", NpgsqlDbType.Text).Value =
                (object?)(error is null
                    ? null
                    : CloakBridgeLauncher.Bound(error, 1_000)) ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return await ReconcileNativeIdentityAsync(connection, account.Id, botId, cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "23503")
        {
            // Account deletion racing a late bridge event is expected.
            return false;
        }
    }

    private static string SafeError(Exception exception) =>
        CloakBridgeLauncher.Bound(exception.Message, 1_000);

    private static string? ReadOptionalError(JsonElement value) =>
        value.TryGetProperty("error", out var error)
        && error.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(error.GetString()!, 1_000) : null;

    private static CloakRejection? ReadRejection(JsonElement value)
    {
        if (!value.TryGetProperty("attribution", out var attribution)
            || attribution.ValueKind != JsonValueKind.String || attribution.GetString() != "exact"
            || !value.TryGetProperty("deliveryId", out var idValue)
            || idValue.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idValue.GetString(), out var deliveryId) || deliveryId == Guid.Empty) return null;
        int? code = value.TryGetProperty("code", out var codeValue)
                    && codeValue.ValueKind == JsonValueKind.Number
                    && codeValue.TryGetInt32(out var parsed) ? parsed : null;
        var error = ReadOptionalError(value) ?? "Cloak rejected the send.";
        return new(deliveryId, code, error);
    }

    internal static DateTime? ReadPermissionObservedAt(JsonElement value)
    {
        // Untimestamped older bridge frames remain warning-only. Invalid present
        // metadata cannot manufacture a permission recovery certificate.
        if (!value.TryGetProperty("observedAt", out var observed)) return null;
        if (!ChannelTimestamps.TryGetUtc(observed, out var at))
            throw new ChannelProtocolException("Cloak permissions observation time is invalid.");
        return at;
    }

    internal static bool TryReadPermissions(
        JsonElement value,
        out string? serverId,
        out bool viewText,
        out bool messageSend,
        out bool embedLink,
        out bool uploadFile,
        out bool sendInThread,
        out bool reactionAdd,
        out bool messageReadHistory,
        out bool commands,
        out bool voiceConnect,
        out bool voiceListen,
        out bool voiceSpeak)
    {
        serverId = null;
        viewText = false;
        messageSend = false;
        embedLink = false;
        uploadFile = false;
        sendInThread = false;
        reactionAdd = false;
        messageReadHistory = false;
        commands = false;
        voiceConnect = false;
        voiceListen = false;
        voiceSpeak = false;
        if (!value.TryGetProperty("serverId", out var server)
            || server.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(server.GetString())
            || server.GetString()!.Length > 500
            || server.GetString() != server.GetString()!.Trim()
            || !TextBounds.IsPersistable(server.GetString()!)
            || !value.TryGetProperty("viewText", out var view)
            || view.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("messageSend", out var send)
            || send.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("embedLink", out var embed)
            || embed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("uploadFile", out var upload)
            || upload.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("sendInThread", out var threadSend)
            || threadSend.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("reactionAdd", out var react)
            || react.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("messageReadHistory", out var history)
            || history.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("commands", out var commandUse)
            || commandUse.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("voiceConnect", out var voice)
            || voice.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("voiceListen", out var listen)
            || listen.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("voiceSpeak", out var speak)
            || speak.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        serverId = server.GetString();
        viewText = view.GetBoolean();
        messageSend = send.GetBoolean();
        embedLink = embed.GetBoolean();
        uploadFile = upload.GetBoolean();
        sendInThread = threadSend.GetBoolean();
        reactionAdd = react.GetBoolean();
        messageReadHistory = history.GetBoolean();
        commands = commandUse.GetBoolean();
        voiceConnect = voice.GetBoolean();
        voiceListen = listen.GetBoolean();
        voiceSpeak = speak.GetBoolean();
        return true;
    }

    private string? RuntimeWarningLocked(Guid accountId)
    {
        if (spools.IsAccountClosed(accountId) && !_authenticationSuspensions.IsActive(accountId))
            return "Cloak server spool cleanup remains held; new speech/runtime admission is blocked until its consumers and artifacts settle.";
        if (_durableErrors.TryGetValue(accountId, out var durableError))
            return durableError;
        if (_transportErrors.TryGetValue(accountId, out var transportError))
            return transportError;
        if (_voiceIngressWarnings.TryGetValue(accountId, out var voiceWarning))
            return voiceWarning;
        if (_voiceSpeechWarnings.TryGetValue(accountId, out var speechWarning))
            return speechWarning;
        if (_recoveryWarnings.TryGetValue(accountId, out var recoveryWarning))
            return recoveryWarning;
        if (_permissionWarnings.TryGetValue(accountId, out var permissionWarnings)
            && permissionWarnings.Count > 0)
            return permissionWarnings.OrderBy(
                item => item.Key, StringComparer.Ordinal).First().Value;
        if (_attachmentWarnings.TryGetValue(accountId, out var attachmentWarning))
            return attachmentWarning;
        if (_bindingWarnings.TryGetValue(accountId, out var bindingWarning))
            return bindingWarning;
        if (_visibilityUnknowns.TryGetValue(accountId, out var visibilityUnknowns)
            && visibilityUnknowns.Count > 0)
            return $"Cloak could not determine visibility for " +
                   $"{visibilityUnknowns.Count} configured binding" +
                   (visibilityUnknowns.Count == 1 ? "." : "s.");
        return _forumWarnings.TryGetValue(accountId, out var forumWarnings)
               && forumWarnings.Count > 0
            ? forumWarnings.OrderBy(
                item => item.Key, StringComparer.Ordinal).First().Value
            : null;
    }

    internal static string? ConfigurationOverflowWarning(
        bool bindingTargets,
        bool forumTargets,
        bool voiceTargets)
    {
        var paused = new List<string>(3);
        if (bindingTargets)
            paused.Add(
                "binding visibility reconciliation and single-route disconnect recovery");
        if (forumTargets)
            paused.Add("forum monitoring");
        if (voiceTargets)
            paused.Add("voice configuration");
        return paused.Count == 0
            ? null
            : $"Cloak configuration exceeds the bounded limits; " +
              $"{string.Join(", ", paused)} " +
              (paused.Count == 1 ? "is" : "are") + " paused.";
    }

    private bool SetBindingWarningLocked(Guid accountId, string? warning)
    {
        if (warning is null) return _bindingWarnings.Remove(accountId);
        if (_bindingWarnings.TryGetValue(accountId, out var existing)
            && existing == warning) return false;
        _bindingWarnings[accountId] = warning;
        return true;
    }

    private bool SetRecoveryWarningLocked(Guid accountId, string warning)
    {
        if (_recoveryWarnings.TryGetValue(accountId, out var existing)
            && existing == warning) return false;
        _recoveryWarnings[accountId] = warning;
        return true;
    }

    private bool UpdateVisibilityUnknownsLocked(
        Guid accountId,
        IReadOnlyList<CloakBindingVisibilityObservation> observations)
    {
        if (!_visibilityUnknowns.TryGetValue(accountId, out var unknowns))
            _visibilityUnknowns[accountId] = unknowns = [];
        var changed = false;
        foreach (var observation in observations)
        {
            var key = (observation.ScopeId, observation.ConversationId,
                observation.ThreadId);
            changed |= observation.Reason == "visibility_unknown"
                ? unknowns.Add(key)
                : unknowns.Remove(key);
        }
        if (unknowns.Count == 0) _visibilityUnknowns.Remove(accountId);
        return changed;
    }

    private bool PruneVisibilityUnknownsLocked(
        Guid accountId,
        IReadOnlyList<CloakBindingTarget> targets)
    {
        if (!_visibilityUnknowns.TryGetValue(accountId, out var unknowns))
            return false;
        var configured = targets.Select(target => (
            target.ScopeId, target.ConversationId, target.ThreadId)).ToHashSet();
        var changed = unknowns.RemoveWhere(key => !configured.Contains(key)) > 0;
        if (unknowns.Count == 0) _visibilityUnknowns.Remove(accountId);
        return changed;
    }

    private bool PruneForumWarningsLocked(
        Guid accountId,
        IReadOnlySet<string> targetKeys)
    {
        if (!_forumWarnings.TryGetValue(accountId, out var warnings)) return false;
        var changed = false;
        foreach (var key in warnings.Keys.ToArray())
            if (!targetKeys.Contains(key)) changed |= warnings.Remove(key);
        if (warnings.Count == 0) _forumWarnings.Remove(accountId);
        return changed;
    }

    // The identity the connection actually authenticated. Its first report is recorded. A different one means the
    // native addresses of its bindings no longer prove the same destinations (spec 10.3): the row's trigger ends
    // the connection generation and queues every owner's reconciliation, and the revision restarts the bridge.
    // True for that fence.
    private static async Task<bool> ReconcileNativeIdentityAsync(
        NpgsqlConnection connection, Guid account, string? botId, CancellationToken cancellationToken)
    {
        if (botId is null) return false;
        await using var command = new NpgsqlCommand("""
            WITH prior AS (SELECT native_identity FROM channel_accounts WHERE id=@account FOR UPDATE)
            UPDATE channel_accounts account
            SET native_identity=@bot,
                revision=CASE WHEN prior.native_identity IS NULL THEN account.revision ELSE account.revision+1 END,
                updated_at=CASE WHEN prior.native_identity IS NULL THEN account.updated_at ELSE clock_timestamp() END
            FROM prior
            WHERE account.id=@account AND prior.native_identity IS DISTINCT FROM @bot
            RETURNING prior.native_identity IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("bot", botId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private async Task MarkStoppedAsync(Guid accountId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_account_runtime
            SET status='stopped', last_error=NULL, connected_at=NULL,
                updated_at=clock_timestamp()
            WHERE account_id=@account_id;
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MarkExitedAsync(Guid accountId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_account_runtime
            SET status='error',
                last_error=CASE
                    WHEN status='error' AND last_error IS NOT NULL THEN last_error
                    ELSE 'Cloak adapter process exited; restart is scheduled.'
                END,
                connected_at=NULL,
                updated_at=clock_timestamp()
            WHERE account_id=@account_id;
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<bool> MarkAuthenticationInvalidAsync(
        ChannelAccountContext account,
        long revision,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_accounts
            SET authentication_state='invalid', enabled=FALSE,
                revision=revision+1, updated_at=clock_timestamp()
            WHERE id=@account_id
              AND revision=@revision
              AND authentication_state='authenticated';
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", account.Id);
        command.Parameters.AddWithValue("revision", revision);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (changed) wakeSignal.Signal();
        return changed;
    }

    private void ScheduleRetryLocked(Guid accountId, long revision)
    {
        _retries.TryGetValue(accountId, out var current);
        var next = CalculateRetry(
            accountId, revision, current?.Revision, current?.AttemptCount ?? 0);
        _retries[accountId] = new(revision, next.AttemptCount,
            System.Diagnostics.Stopwatch.GetTimestamp(), next.Delay);
    }

    internal static (int AttemptCount, TimeSpan Delay) CalculateRetry(
        Guid accountId,
        long revision,
        long? currentRevision,
        int currentAttemptCount)
    {
        var count = 1;
        if (currentRevision == revision && currentAttemptCount > 0)
            count = currentAttemptCount >= 8 ? 8 : currentAttemptCount + 1;
        var baselineSeconds = Math.Min(300, 1 << Math.Min(count, 8));
        var jitter = 0.8 + (uint)accountId.GetHashCode() % 401 / 1_000d;
        return (count, TimeSpan.FromSeconds(baselineSeconds * jitter));
    }

    // What a bridge last said about one server's view permission, and whether that very observation is stored.
    private sealed record ScopePermission(bool ViewText, DateTime ObservedAt, bool Stored);

    private sealed record RunningAccount(
        Guid AccountId,
        long Revision,
        CloakBridgeProcess Process,
        ChannelAccountContext Context,
        bool Ready,
        bool Stopping = false);

    // SDK-owned roster metadata uses the same bounded targets dispatched to
    // this exact runtime. Speech, turn admission, tools and context reads retain
    // their independent current database authorization checks.
    private void InstallVoiceMetadataLocked(ChannelAccountContext account, long revision, CloakVoiceConfiguration voice)
    {
        if (voice.TargetsOverflowed || voice.Targets.Count > CloakBridgeConfigurationLimits.MaxTargets
            || voice.Targets.Count == 0)
        {
            _voiceMetadata.Remove(account.Id);
            voiceContexts.RetainTargets(account.Id, []);
            return;
        }
        if (!_voiceMetadata.TryGetValue(account.Id, out var catalog) || !catalog.Matches(account, revision))
        {
            if (!_voiceMetadata.ContainsKey(account.Id) && _voiceMetadata.Count >= 16)
                throw new ChannelProtocolException("Cloak voice metadata account capacity exceeded.");
            voiceContexts.RemoveAccount(account.Id);
            _voiceMetadata[account.Id] = catalog = new(account, revision);
        }
        catalog.Targets = voice.Targets.Select(t => (t.ScopeId, t.ConversationId)).ToHashSet();
        var scopes = voice.Targets.Select(t => t.ScopeId).ToHashSet(StringComparer.Ordinal);
        foreach (var scope in catalog.Authority.Keys.Where(scope => !scopes.Contains(scope)).ToArray())
            catalog.Authority.Remove(scope);
        voiceContexts.RetainTargets(account.Id, voice.Targets);
    }

    private void RemoveVoiceMetadataLocked(ChannelAccountContext account, long revision)
    {
        if (_voiceMetadata.TryGetValue(account.Id, out var catalog) && catalog.Matches(account, revision))
        {
            _voiceMetadata.Remove(account.Id);
            voiceContexts.RemoveAccount(account.Id, revision);
        }
    }

    private void ObserveVoiceScopeAuthorityLocked(ChannelAccountContext account, long revision, string scope,
        bool allowed, DateTime? observedAt)
    {
        if (!_voiceMetadata.TryGetValue(account.Id, out var catalog) || !catalog.Matches(account, revision)
            || !catalog.Targets.Any(target => target.ScopeId == scope)) return;
        catalog.Authority.TryGetValue(scope, out var prior);
        if (prior?.ObservedAt is { } previous)
        {
            if (observedAt is { } incoming && incoming < previous) return;
            if (allowed && (observedAt is null || observedAt == previous && !prior.Allowed)) return;
            observedAt ??= previous;
        }
        catalog.Authority[scope] = new(allowed, observedAt);
        if (!allowed) voiceContexts.RemoveScope(account.Id, scope, revision);
    }

    private sealed class VoiceMetadataCatalog(ChannelAccountContext account, long revision)
    {
        internal HashSet<(string ScopeId, string ConversationId)> Targets = [];
        internal readonly Dictionary<string, VoiceScopeAuthority> Authority = new(StringComparer.Ordinal);
        internal bool Matches(ChannelAccountContext candidate, long candidateRevision) =>
            revision == candidateRevision && ReferenceEquals(account, candidate);
    }

    private sealed record VoiceScopeAuthority(bool Allowed, DateTime? ObservedAt);

    private sealed class MutableVoiceConfiguration(string? followUserId)
    {
        internal string? FollowUserId { get; } = followUserId;
        internal List<CloakVoiceTargetConfiguration> Targets { get; } = [];
        internal bool TargetsOverflowed { get; set; }
    }

    // The backoff is an elapsed interval on the monotonic clock: a wall-clock step neither
    // stalls nor hastens the next start.
    private sealed record RetryState(
        long Revision,
        int AttemptCount,
        long ScheduledAt,
        TimeSpan Delay);

    private sealed record CloakRejection(Guid DeliveryId, int? Code, string Error);
}
