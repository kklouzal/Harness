internal enum ChannelConfigurationFieldType
{
    String,
    HttpUrl,
    Integer,
    Boolean,
    Secret
}

internal sealed record ChannelConfigurationFieldDescriptor(
    string Key,
    string Label,
    ChannelConfigurationFieldType Type,
    bool Required = false,
    string? HelpText = null,
    int? Minimum = null,
    int? Maximum = null,
    int? MaximumLength = null)
{
    public string Kind => char.ToLowerInvariant(Type.ToString()[0]) + Type.ToString()[1..];
}

internal sealed record ChannelBindingFieldPresentationDescriptor(
    string Label,
    string HelpText,
    string? Placeholder = null,
    bool Required = true);

internal sealed record ChannelBindingKindPresentationDescriptor(
    string Label,
    string HelpText,
    ChannelBindingFieldPresentationDescriptor ConversationId,
    ChannelBindingFieldPresentationDescriptor? ScopeId = null,
    ChannelBindingFieldPresentationDescriptor? ThreadId = null,
    ChannelSubconversationPresentationDescriptor? Subconversations = null);

// A sub-conversation is a provider-native child of a configured container:
// forum post, topic, or equivalent. Core intentionally does not name a
// provider's concrete topology here.
internal sealed record ChannelSubconversationPresentationDescriptor(
    string Label,
    string HelpText);

internal sealed record ChannelBindingPresentationDescriptor(
    string HelpText,
    ChannelBindingFieldPresentationDescriptor DisplayName,
    ChannelBindingFieldPresentationDescriptor AllowedUsers,
    ChannelBindingKindPresentationDescriptor? Direct = null,
    ChannelBindingKindPresentationDescriptor? Group = null,
    bool DiscoverTopology = false)
{
    internal static ChannelBindingPresentationDescriptor Generic { get; } = new(
        "Use the exact identifiers reported by the channel provider; names and labels do not affect routing.",
        new("Harness display name",
            "A Harness-only label for this route. It is not sent to the channel provider."),
        new("Allowed native user IDs",
            "Enter one exact provider user ID per line. An empty list admits nobody.",
            "native-user-id | Optional display label", Required: false),
        new("Direct message", "Route one provider direct-message conversation.",
            new("Native conversation ID",
                "The provider's exact direct-message conversation ID.")),
        new("Group or channel", "Route one provider group or channel conversation.",
            new("Native conversation ID", "The provider's exact conversation or channel ID."),
            new("Native scope ID",
                "The provider's enclosing server, workspace, or equivalent scope ID.")));
}

[Flags]
internal enum ChannelCapabilities : long
{
    None = 0,
    InboundText = 1L << 0,
    OutboundText = 1L << 1,
    InboundDirectMessages = 1L << 2,
    OutboundDirectMessages = 1L << 3,
    InboundGroupMessages = 1L << 4,
    OutboundGroupMessages = 1L << 5,
    InboundThreads = 1L << 6,
    OutboundThreads = 1L << 7,
    InboundReplies = 1L << 8,
    OutboundReplies = 1L << 9,
    InboundAttachments = 1L << 10,
    OutboundAttachments = 1L << 11,
    InboundReactions = 1L << 12,
    OutboundReactions = 1L << 13,
    InboundMessageEdits = 1L << 14,
    OutboundMessageEdits = 1L << 15,
    InboundMessageDeletes = 1L << 16,
    OutboundMessageDeletes = 1L << 17,
    InboundReadReceipts = 1L << 18,
    OutboundReadReceipts = 1L << 19,
    OutboundTypingIndicators = 1L << 20,
    OutboundStreaming = 1L << 21,
    Health = 1L << 22,
    Authentication = 1L << 23,
    InteractiveAuthentication = 1L << 24,
    VoiceControl = 1L << 25,
    OutboundPresence = 1L << 26,
    InboundMentions = 1L << 27,
    OutboundMentions = 1L << 28,
    OutboundRichMessages = 1L << 29
}

internal sealed record ChannelPluginDescriptor(
    string Type,
    string DisplayName,
    ChannelCapabilities Capabilities,
    IReadOnlyList<ChannelConfigurationFieldDescriptor> ConfigurationFields,
    ChannelBindingPresentationDescriptor? BindingPresentation = null)
{
    internal const ChannelCapabilities KnownCapabilities =
        ChannelCapabilities.InboundText |
        ChannelCapabilities.OutboundText |
        ChannelCapabilities.InboundDirectMessages |
        ChannelCapabilities.OutboundDirectMessages |
        ChannelCapabilities.InboundGroupMessages |
        ChannelCapabilities.OutboundGroupMessages |
        ChannelCapabilities.InboundThreads |
        ChannelCapabilities.OutboundThreads |
        ChannelCapabilities.InboundReplies |
        ChannelCapabilities.OutboundReplies |
        ChannelCapabilities.InboundAttachments |
        ChannelCapabilities.OutboundAttachments |
        ChannelCapabilities.InboundReactions |
        ChannelCapabilities.OutboundReactions |
        ChannelCapabilities.InboundMessageEdits |
        ChannelCapabilities.OutboundMessageEdits |
        ChannelCapabilities.InboundMessageDeletes |
        ChannelCapabilities.OutboundMessageDeletes |
        ChannelCapabilities.InboundReadReceipts |
        ChannelCapabilities.OutboundReadReceipts |
        ChannelCapabilities.OutboundTypingIndicators |
        ChannelCapabilities.OutboundStreaming |
        ChannelCapabilities.Health |
        ChannelCapabilities.Authentication |
        ChannelCapabilities.InteractiveAuthentication |
        ChannelCapabilities.VoiceControl |
        ChannelCapabilities.OutboundPresence |
        ChannelCapabilities.InboundMentions |
        ChannelCapabilities.OutboundMentions |
        ChannelCapabilities.OutboundRichMessages;

    public IReadOnlyList<string> CapabilityNames => Enum.GetValues<ChannelCapabilities>()
        .Where(capability => capability != ChannelCapabilities.None
                             && Supports(capability))
        .Select(capability =>
            char.ToLowerInvariant(capability.ToString()[0]) + capability.ToString()[1..])
        .ToArray();

    internal bool Supports(ChannelCapabilities capability) =>
        (Capabilities & capability) == capability;
}

internal interface IChannelPlugin
{
    ChannelPluginDescriptor Descriptor { get; }
}

// These narrow interfaces describe stable Core-visible semantics only. Runtime
// ingress and delivery use the normalized contracts below; webhook, polling, and
// gateway supervision remain adapter-specific rather than polluting IChannelPlugin.
internal interface IChannelInboundTextCapability;
internal interface IChannelOutboundTextCapability;
internal interface IChannelInboundDirectMessagesCapability;
internal interface IChannelOutboundDirectMessagesCapability;
internal interface IChannelInboundGroupMessagesCapability;
internal interface IChannelOutboundGroupMessagesCapability;
internal interface IChannelInboundThreadsCapability;
internal interface IChannelOutboundThreadsCapability;
internal interface IChannelInboundRepliesCapability;
internal interface IChannelOutboundRepliesCapability;
internal interface IChannelInboundMentionsCapability;
internal interface IChannelOutboundMentionsCapability;
// A rich-message adapter consumes semantic ChannelMessagePresentation values.
// This marker promises only presentation, not buttons, forms, or interactions.
internal interface IChannelOutboundRichMessagesCapability;

// NativeUserDisplayName is the replied-to author's visible name, when the adapter knows it.
internal sealed record ChannelNativeReply(
    string NativeMessageId,
    string NativeUserId,
    DateTime? OccurredAt,
    string? Content = null,
    string? NativeUserDisplayName = null,
    string? NativeUserName = null);

internal sealed record ChannelMentionTarget(
    string Kind,
    string? NativeId = null);
// Adapters that advertise the attachment flags translate only transport details.
// Core remains responsible for durable bytes, ownership, limits, and workspace
// materialization. Streams avoid imposing a provider-specific URL or payload shape.
internal sealed record ChannelAttachmentReference(
    string NativeId,
    string FileName,
    string Kind,
    string? MediaType,
    long? ByteLength,
    ChannelNativeAddress Address);

// OpenReadAsync reads the file from Core's storage when it is called, not before: a transport opens only the files it
// sends, once it has reserved the memory to send them, and disposes each stream when done. A file Core can no longer
// read (a storage failure, or the message was deleted since the claim) throws a retryable
// ChannelAttachmentUnavailableException: nothing has been sent, and the next claim reads the delivery again.
// Leading: the file belongs before the message's text, as its own message (a clip generate_audio made sits at its call,
// which precedes the text it is published with: docs/channels.md#generated-audio).
internal sealed record ChannelAttachmentUpload(
    string FileName,
    string Kind,
    string? MediaType,
    long ByteLength,
    Func<CancellationToken, Task<Stream>> OpenReadAsync,
    bool Leading = false);

internal interface IChannelInboundAttachmentsCapability
{
    // The adapter calls openDestination once, with the file's exact byte length, before writing exactly that many
    // bytes to the stream it returns, so the caller can hold the file in one buffer of its size. The caller owns
    // the stream; the adapter does not use it after the returned task completes.
    Task DownloadAsync(
        ChannelAccountContext account,
        ChannelAttachmentReference attachment,
        Func<long, Stream> openDestination,
        CancellationToken cancellationToken);

    // What one download holds in the server's media budget (MediaMemoryGate) from before it starts until its file is
    // staged: the file's size, or the ceiling when unstated, or more where the adapter's own transfer costs more.
    long DownloadMemoryWeight(ChannelAttachmentReference attachment);
}

// Outbound attachments are part of one durable ChannelDelivery. Providers such
// as Cloak atomically upload/grant/send and cannot truthfully expose a separate
// upload receipt, so the capability is intentionally a marker on that path.
internal interface IChannelOutboundAttachmentsCapability;
internal interface IChannelInboundReactionsCapability;
internal enum ChannelTurnPhase
{
    Seen,
    Thinking,
    UsingTools,
    Compacting,
    Responding
}

internal sealed record ChannelTurnActivity(
    ChannelTurnPhase? Phase,
    bool IsProviderDelayed = false,
    int ActiveSubagentCount = 0)
{
    internal static ChannelTurnActivity None { get; } = new((ChannelTurnPhase?)null);
}

internal sealed record ChannelActivityTarget(
    string ConversationKind,
    ChannelNativeAddress Address,
    string NativeUserId,
    string NativeMessageId,
    string? NativeGroupId,
    DateTime? OccurredAt);

internal interface IChannelOutboundReactionsCapability
{
    Task SetTurnActivityAsync(
        ChannelAccountContext account,
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken);
}
// A question card Harness posted whose question is no longer open: the adapter removes its
// controls and shows the outcome, as it does on its own when one of the controls is used. Not a
// general outbound edit (OutboundMessageEdits); a channel without it leaves the card as posted.
internal sealed record ChannelQuestionRetirement(
    string ConversationKind,
    ChannelNativeAddress Address,
    string? NativeTargetUserId,
    string? NativeGroupId,
    string NativeMessageId,
    DateTime? SentAt,
    string QuestionId,
    string Outcome);

internal interface IChannelQuestionRetirementCapability
{
    /// <summary>
    /// Idempotent. Throws <see cref="ChannelQuestionRetirementNotRecoverableException"/> when the
    /// card can never be retired (gone, or not a card), any other exception when a retry may succeed.
    /// </summary>
    Task RetireQuestionAsync(
        ChannelAccountContext account,
        ChannelQuestionRetirement retirement,
        CancellationToken cancellationToken);
}
internal interface IChannelInboundMessageEditsCapability;
internal interface IChannelOutboundMessageEditsCapability;
internal interface IChannelInboundMessageDeletesCapability;
internal interface IChannelOutboundMessageDeletesCapability;

internal sealed record ChannelMessageMutationEnvelope(
    string EventKey,
    string Kind,
    string NativeMessageId,
    string? NativeScopeId,
    string NativeConversationId,
    string? Content = null,
    IReadOnlyList<ChannelMessageMutationAttachment>? Attachments = null);

internal sealed record ChannelMessageMutationAttachment(
    string NativeId,
    string FileName,
    string Kind,
    string? MediaType = null);

internal static class ChannelMessageMutationContract
{
    internal static ChannelMessageMutationEnvelope Validate(
        ChannelMessageMutationEnvelope value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var attachments = value.Attachments ?? Array.Empty<ChannelMessageMutationAttachment>();
        if (!Valid(value.EventKey, 500)
            || value.Kind is not ("edit" or "delete")
            || !Valid(value.NativeMessageId, 500)
            || value.NativeScopeId is not null && !Valid(value.NativeScopeId, 500)
            || !Valid(value.NativeConversationId, 500)
            || value.Kind == "edit" && !Valid(value.Content, 20_000)
            || value.Kind == "delete" && (value.Content is not null || attachments.Count > 0)
            || attachments.Count > AttachmentLimits.MaxChannelAttachmentReferences)
            throw new ChannelProtocolException(
                "Channel adapter returned an invalid message mutation.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<ChannelMessageMutationAttachment>(attachments.Count);
        foreach (var attachment in attachments)
        {
            if (attachment is null || !Valid(attachment.NativeId, 500) || !ids.Add(attachment.NativeId)
                || !AttachmentEndpoints.TryFileName(attachment.FileName, out var fileName)
                || attachment.Kind is not ("file" or "image" or "video" or "audio")
                || attachment.MediaType is { Length: > 200 }
                || attachment.MediaType is not null && !TextBounds.IsPersistable(attachment.MediaType)
                || attachment.MediaType?.Any(char.IsControl) == true)
                throw new ChannelProtocolException(
                    "Channel adapter returned invalid edited-message attachments.");
            normalized.Add(attachment with { FileName = fileName });
        }
        return value with { Attachments = normalized.AsReadOnly() };
    }

    private static bool Valid(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && TextBounds.IsPersistable(value);
}
internal interface IChannelInboundReadReceiptsCapability;
internal interface IChannelOutboundReadReceiptsCapability;
internal sealed record ChannelTypingIndicator(
    Guid Id,
    string ConversationKind,
    ChannelNativeAddress Address,
    string? NativeGroupId,
    string? TargetUserId = null);

internal interface IChannelOutboundTypingIndicatorsCapability
{
    Task SetTypingAsync(
        ChannelAccountContext account,
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken);
}
// Presence is account-wide connection availability, not per-conversation turn
// activity. An adapter that advertises this capability publishes its connected
// runtime as available using the provider's supported lifecycle semantics.
internal interface IChannelOutboundPresenceCapability;
internal interface IChannelOutboundStreamingCapability;
internal interface IChannelHealthCapability;
internal sealed record ChannelVoiceTarget(
    string ScopeId,
    string ConversationId);

internal sealed record ChannelVoiceParticipant(
    string NativeUserId,
    bool Muted,
    bool Deafened,
    bool ServerMuted,
    bool ServerDeafened,
    bool Reconnecting);

internal sealed record ChannelVoiceSession(
    string Status,
    string? ScopeId = null,
    string? ConversationId = null,
    DateTime? JoinedAt = null,
    IReadOnlyList<ChannelVoiceParticipant>? Participants = null,
    bool MediaReady = false,
    string MediaState = "disconnected",
    bool CanListen = false,
    bool CanSpeak = false);

internal static class ChannelVoiceContract
{
    internal const int MaxParticipants = 10_000;

    internal static ChannelVoiceSession Validate(ChannelVoiceSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Status == "disconnected")
        {
            if (session.ScopeId is not null || session.ConversationId is not null
                || session.JoinedAt is not null || session.Participants?.Count > 0
                || session.MediaReady || session.CanListen || session.CanSpeak
                || session.MediaState != "disconnected")
                throw new ChannelProtocolException(
                    "Channel adapter returned inconsistent disconnected voice state.");
            return session with { Participants = Array.Empty<ChannelVoiceParticipant>() };
        }
        if (session.Status != "connected" || session.JoinedAt is null
            || session.JoinedAt.Value.Kind == DateTimeKind.Unspecified
            || session.Participants is null
            || session.Participants.Count > MaxParticipants)
            throw new ChannelProtocolException(
                "Channel adapter returned invalid voice-session state.");
        if (session.MediaReady != (session.CanListen || session.CanSpeak)
            || session.MediaState switch
            {
                "unavailable" => session.CanListen || session.CanSpeak,
                "publishReady" => !session.CanSpeak || session.CanListen,
                "duplexReady" => !session.CanListen || !session.CanSpeak,
                _ => true
            })
            throw new ChannelProtocolException(
                "Channel adapter returned inconsistent voice-media state.");
        var scopeId = ValidateIdentifier(session.ScopeId, "Voice scope ID");
        var conversationId = ValidateIdentifier(
            session.ConversationId, "Voice conversation ID");
        var participants = new List<ChannelVoiceParticipant>(session.Participants.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var participant in session.Participants)
        {
            if (participant is null)
                throw new ChannelProtocolException(
                    "Channel adapter returned a null voice participant.");
            var userId = ValidateIdentifier(
                participant.NativeUserId, "Voice participant ID");
            if (!ids.Add(userId))
                throw new ChannelProtocolException(
                    "Channel adapter returned a duplicate voice participant.");
            participants.Add(participant with { NativeUserId = userId });
        }
        return session with
        {
            ScopeId = scopeId,
            ConversationId = conversationId,
            JoinedAt = session.JoinedAt.Value.ToUniversalTime(),
            Participants = participants.AsReadOnly()
        };
    }

    private static string ValidateIdentifier(string? value, string label)
    {
        try
        {
            return ChannelManagementValidation.ValidateNativeIdentifier(value, label);
        }
        catch (ChannelManagementValidationException exception)
        {
            throw new ChannelProtocolException(
                "Channel adapter returned invalid voice-session metadata.", exception);
        }
    }
}

internal interface IChannelVoiceControlCapability
{
    Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken);
    Task<ChannelVoiceSession> JoinVoiceAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken);
    // Leaves only while the session is in exactly this room (a binding's), checked and left as one step in the adapter, since
    // the connection's one session may meanwhile be in a room another Administrator bound. Left is false when it was not.
    Task<ChannelVoiceLeave> LeaveVoiceAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget room,
        CancellationToken cancellationToken);
}

/// <summary>A room-guarded leave: whether it left, and the session afterwards (unchanged when it did not).</summary>
internal sealed record ChannelVoiceLeave(bool Left, ChannelVoiceSession Session);
// The endpoint keeps this optional ownership lease through the canonical
// authentication status write; adapter completion alone is not the commit.
internal interface IChannelAuthenticationSuspensionCapability
{
    Task<IAsyncDisposable> BeginAuthenticationSuspensionAsync(
        ChannelAccountContext account, CancellationToken cancellationToken);
}

internal interface IChannelAuthenticationCapability
{
    Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken);
    Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(
        ChannelAccountContext account,
        IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken);
    Task ClearAuthenticationAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken);
}
internal interface IChannelInteractiveAuthenticationCapability;
internal interface IChannelBindingValidationCapability
{
    ChannelNativeAddress ValidateBindingAddress(
        string conversationKind,
        ChannelNativeAddress address);
}
internal sealed record ChannelBindingTopology(
    string RoutingMode,
    string ChannelMode,
    // The channel's visible name, when the lookup gave one (never an ID).
    string? ConversationName = null);
internal interface IChannelBindingDiscoveryCapability
{
    Task<ChannelBindingTopology> ResolveBindingTopologyAsync(
        ChannelAccountContext account,
        string conversationKind,
        ChannelNativeAddress address,
        CancellationToken cancellationToken);
}

internal sealed record ChannelInboundEnvelope(
    string EventKey,
    string Kind,
    string ConversationKind,
    ChannelNativeAddress Address,
    string NativeUserId,
    string? NativeUserDisplayName,
    string NativeMessageId,
    string? NativeGroupId,
    string? Content,
    DateTime? OccurredAt,
    string ChannelMode = "text",
    ChannelNativeReply? RepliedTo = null,
    IReadOnlyList<ChannelMentionTarget>? Mentions = null,
    IReadOnlyList<ChannelAttachmentReference>? Attachments = null,
    Guid? QuestionId = null,
    string? CommandName = null,
    string? NativeUserName = null,
    bool? VoiceOthersSpeaking = null,
    int? VoiceSpeechMilliseconds = null,
    Guid? VoiceUnstartedOutboxId = null,
    // Harness's own speech-to-text markup of a voice utterance (SpeechEmphasisMarkup); adapters never send it.
    string? ContentMarkup = null);

/// <summary>
/// What an adapter refused before it could deliver it (an over-long command argument, more files than a message may
/// carry) arrives as a command event under a reserved name whose argument is only the reason, so nothing the person
/// wrote is stored. Core answers it after the route has authorized the sender, and never resolves it as a command.
/// </summary>
internal static class ChannelRejections
{
    internal const string CommandName = "harness-rejected";

    internal static (string Disposition, string Reply) Describe(string? reason)
    {
        if (reason == "too_many_files")
            return ("attachment_limit", $"Harness accepts at most {AttachmentLimits.TurnLimitDescription}.");
        const string argument = "argument_too_long:";
        if (reason is not null && reason.StartsWith(argument, StringComparison.Ordinal) && CommandNames.IsValid(reason[argument.Length..]))
            return ("command_argument_too_long",
                $"The text after /{reason[argument.Length..]} is too long for a channel command (at most {ChannelCommandArgument.MaximumLength} characters). Shorten it, or send it as an ordinary message.");
        return ("message_rejected", "Harness could not accept that message.");
    }
}

internal static class ChannelCommandArgument
{
    // Native command options are short; turn commands with long text arrive as messages.
    internal const int MaximumLength = 500;
}

internal static class ChannelInboundContract
{
    // The Cloak receiver caps each PCM segment at VOICE_MAX_UTTERANCE_MS in bridge.mjs.
    internal const int MaximumVoiceSpeechMilliseconds = 60_000;

    internal static ChannelInboundEnvelope Validate(ChannelInboundEnvelope input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.QuestionId is { } questionId &&
            (questionId == Guid.Empty || input.Kind != "message" || input.ChannelMode != "text"))
            throw new ChannelProtocolException("Channel adapter returned an invalid question correlation.");
        var eventKey = ChannelManagementValidation.ValidateRequiredText(
            input.EventKey, "Channel event key", 500);
        // Commands are one generic kind: the adapter names the command and passes its
        // optional single argument; the registry decides what the name means.
        if (input.Kind is not ("message" or "command"))
            throw new ChannelProtocolException("Channel adapter returned an unknown event kind.");
        if (input.Kind == "command" != (input.CommandName is not null)
            || input.CommandName is not null && !CommandNames.IsValid(input.CommandName))
            throw new ChannelProtocolException("Channel adapter returned an invalid command name.");
        if (input.ConversationKind is not ("direct" or "group"))
            throw new ChannelProtocolException(
                "Channel adapter returned an unknown conversation kind.");
        if (input.Address is null)
            throw new ChannelProtocolException("Channel adapter returned an invalid native address.");
        if (input.ChannelMode is not ("text" or "voice")
            || input.ChannelMode == "voice" && (input.Kind != "message"
                || input.ConversationKind != "group" || input.Address.ScopeId is null
                || input.Address.ThreadId is not null))
            throw new ChannelProtocolException(
                "Channel adapter returned an invalid channel mode.");
        if (input.VoiceOthersSpeaking is not null && input.ChannelMode != "voice")
            throw new ChannelProtocolException("Channel adapter returned voice overlap for a non-voice message.");
        if (input.VoiceSpeechMilliseconds is { } milliseconds
            && (input.ChannelMode != "voice" || milliseconds is < 0 or > MaximumVoiceSpeechMilliseconds))
            throw new ChannelProtocolException("Channel adapter returned invalid detected voice speech length.");
        if (input.VoiceUnstartedOutboxId is { } unstarted && (input.ChannelMode != "voice" || unstarted == Guid.Empty))
            throw new ChannelProtocolException("Channel adapter returned invalid first playback evidence.");
        if (input.ContentMarkup is { } markup && (input.ChannelMode != "voice" || input.Kind != "message"
                || input.Content is null || markup.Length > SpeechEmphasisMarkup.MaximumLength
                || !SpeechEmphasisMarkup.Marks(markup, input.Content)))
            throw new ChannelProtocolException("Voice transcript markup does not match its transcript.");
        var address = ChannelManagementValidation.ValidateNativeAddress(input.Address);
        var nativeUserId = ChannelManagementValidation.ValidateNativeIdentifier(
            input.NativeUserId, "Native user ID");
        var nativeMessageId = ChannelManagementValidation.ValidateNativeIdentifier(
            input.NativeMessageId, "Native message ID");
        var displayName = ChannelManagementValidation.ValidateOptionalText(
            input.NativeUserDisplayName, "Native user display name", 500);
        // The sender's stable handle (for Cloak the username), when the adapter knows it.
        var userName = ChannelManagementValidation.ValidateOptionalText(
            input.NativeUserName, "Native user name", 500);
        var groupId = ChannelManagementValidation.ValidateOptionalText(
            input.NativeGroupId, "Native group ID", 500);
        if (input.Content is not null && !TextBounds.IsPersistable(input.Content)
            || input.Kind == "message"
            && (string.IsNullOrWhiteSpace(input.Content) || input.Content.Length > 20_000)
            || input.Kind == "command" && input.Content is not null
                && (input.Content.Length > ChannelCommandArgument.MaximumLength
                    || string.IsNullOrWhiteSpace(input.Content)
                    || input.Content != input.Content.Trim()))
            throw new ChannelProtocolException("Channel adapter returned invalid event content.");
        if (input.OccurredAt?.Kind == DateTimeKind.Unspecified)
            throw new ChannelProtocolException(
                "Channel adapter returned an ambiguous event timestamp.");
        ChannelNativeReply? repliedTo = null;
        if (input.RepliedTo is { } reply)
        {
            if (input.Kind != "message")
                throw new ChannelProtocolException(
                    "Channel adapter attached reply metadata to a non-message event.");
            repliedTo = new(
                ChannelManagementValidation.ValidateNativeIdentifier(
                    reply.NativeMessageId, "Native reply message ID"),
                ChannelManagementValidation.ValidateNativeIdentifier(
                    reply.NativeUserId, "Native reply user ID"),
                reply.OccurredAt?.Kind == DateTimeKind.Unspecified
                    ? throw new ChannelProtocolException(
                        "Channel adapter returned an ambiguous reply timestamp.")
                    : reply.OccurredAt?.ToUniversalTime(),
                ChannelManagementValidation.ValidateOptionalText(
                    reply.Content, "Native reply content", 4_000),
                ChannelManagementValidation.ValidateOptionalText(
                    reply.NativeUserDisplayName, "Native reply user display name", 500),
                ChannelManagementValidation.ValidateOptionalText(
                    reply.NativeUserName, "Native reply user name", 500));
        }
        var mentions = ValidateMentions(input.Mentions, input.Kind);
        var attachments = ValidateAttachments(input.Attachments, input.Kind, address);
        return input with
        {
            EventKey = eventKey,
            Address = address,
            NativeUserId = nativeUserId,
            NativeUserDisplayName = displayName,
            NativeUserName = userName,
            NativeMessageId = nativeMessageId,
            NativeGroupId = groupId,
            OccurredAt = input.OccurredAt?.ToUniversalTime(),
            RepliedTo = repliedTo,
            Mentions = mentions,
            Attachments = attachments
        };
    }

    private static IReadOnlyList<ChannelMentionTarget> ValidateMentions(
        IReadOnlyList<ChannelMentionTarget>? values,
        string kind)
    {
        if (values is null or { Count: 0 }) return Array.Empty<ChannelMentionTarget>();
        if (kind != "message" || values.Count > 100)
            throw new ChannelProtocolException("Channel adapter returned invalid mentions.");
        var result = new List<ChannelMentionTarget>(values.Count);
        foreach (var value in values)
        {
            if (value is null || value.Kind is not ("user" or "role" or "everyone" or "here"))
                throw new ChannelProtocolException(
                    "Channel adapter returned an unknown mention kind.");
            var needsId = value.Kind is "user" or "role";
            var nativeId = needsId
                ? ChannelManagementValidation.ValidateNativeIdentifier(
                    value.NativeId, "Native mention ID")
                : value.NativeId is null ? null
                : throw new ChannelProtocolException(
                    "Channel adapter returned an ID for a broadcast mention.");
            result.Add(new(value.Kind, nativeId));
        }
        return result.AsReadOnly();
    }

    private static IReadOnlyList<ChannelAttachmentReference> ValidateAttachments(
        IReadOnlyList<ChannelAttachmentReference>? values,
        string kind,
        ChannelNativeAddress address)
    {
        if (values is null or { Count: 0 }) return Array.Empty<ChannelAttachmentReference>();
        if (kind != "message" || values.Count > AttachmentLimits.MaxChannelAttachmentReferences)
            throw new ChannelProtocolException("Channel adapter returned invalid attachments.");
        var result = new List<ChannelAttachmentReference>(values.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (value is null || value.Address is null)
                throw new ChannelProtocolException("Channel adapter returned invalid attachment metadata.");
            var nativeId = ChannelManagementValidation.ValidateNativeIdentifier(
                value.NativeId, "Native attachment ID");
            if (!ids.Add(nativeId))
                throw new ChannelProtocolException(
                    "Channel adapter returned a duplicate attachment ID.");
            if (!AttachmentEndpoints.TryFileName(value.FileName, out var fileName)
                || value.Kind is not ("file" or "image" or "video" or "audio")
                || value.MediaType is { Length: > 200 }
                || value.MediaType is not null && !TextBounds.IsPersistable(value.MediaType)
                || value.MediaType?.Any(char.IsControl) == true
                || value.ByteLength is < 0 or > AttachmentLimits.MediaCeilingBytes
                || ChannelManagementValidation.ValidateNativeAddress(value.Address) != address)
                throw new ChannelProtocolException(
                    "Channel adapter returned invalid attachment metadata.");
            result.Add(value with { NativeId = nativeId, FileName = fileName, Address = address });
        }
        return result.AsReadOnly();
    }
}

internal sealed record ChannelDelivery(
    Guid Id,
    string ConversationKind,
    ChannelNativeAddress Address,
    string? TargetUserId,
    string? GroupId,
    string Content,
    ChannelNativeReply? ReplyTo = null,
    IReadOnlyList<ChannelMentionTarget>? Mentions = null,
    IReadOnlyList<ChannelAttachmentUpload>? Attachments = null,
    ChannelMessagePresentation? Presentation = null);

internal enum ChannelSendOutcome
{
    Retryable,
    // Not dispatched because a shared server resource (the media budget) is busy: back-pressure, not a failed attempt.
    // The outbox queues the delivery again without counting an attempt.
    Deferred,
    // Not dispatched because the account is not connected (its bridge is reconnecting, restarting or stopped): an outage,
    // not a failed attempt. The outbox keeps the delivery queued, in order, without counting an attempt, until the account
    // reconnects or the delivery's route is closed.
    AccountUnavailable,
    Indeterminate,
    Rejected,
    Failed,
    // The provider confirmed persistence, not that a human read the message.
    Sent
}

internal sealed record ChannelSendResult(
    ChannelSendOutcome Outcome,
    string? Error = null,
    int? RejectionCode = null,
    string? ExternalMessageId = null)
{
    internal void Validate()
    {
        if (!Enum.IsDefined(Outcome)
            || Error is not null && !TextBounds.IsPersistable(Error)
            || Outcome == ChannelSendOutcome.Sent &&
                (string.IsNullOrWhiteSpace(ExternalMessageId) || ExternalMessageId.Length > 500
                 || ExternalMessageId != ExternalMessageId.Trim() || ExternalMessageId.Any(char.IsControl)
                 || !TextBounds.IsPersistable(ExternalMessageId)
                 || Error is not null || RejectionCode is not null)
            || Outcome != ChannelSendOutcome.Sent && ExternalMessageId is not null)
            throw new ChannelProtocolException("Channel adapter returned an invalid delivery receipt.");
    }
}

internal interface IChannelRuntimeTransport
{
    string ChannelType { get; }
    Task<ChannelSendResult> SendAsync(
        Guid accountId,
        ChannelDelivery delivery,
        CancellationToken cancellationToken);
}

internal sealed class ChannelRuntimeTransportCatalog
{
    private readonly IReadOnlyDictionary<string, IChannelRuntimeTransport> _transports;

    public ChannelRuntimeTransportCatalog(
        IEnumerable<IChannelRuntimeTransport> transports,
        ChannelAdapterCatalog adapters)
    {
        var values = new Dictionary<string, IChannelRuntimeTransport>(StringComparer.Ordinal);
        foreach (var transport in transports)
        {
            if (string.IsNullOrWhiteSpace(transport.ChannelType)
                || !values.TryAdd(transport.ChannelType, transport))
                throw new InvalidOperationException(
                    "Channel runtime transport types must be nonblank and unique.");
        }
        foreach (var descriptor in adapters.Descriptors)
        {
            var hasOutbound = descriptor.Supports(ChannelCapabilities.OutboundText);
            var hasTransport = values.ContainsKey(descriptor.Type);
            if (hasOutbound != hasTransport)
                throw new InvalidOperationException(
                    $"Channel plugin '{descriptor.Type}' outbound runtime registration is inconsistent with its descriptor.");
        }
        foreach (var channelType in values.Keys)
        {
            if (!adapters.TryGetDescriptor(channelType, out _))
                throw new InvalidOperationException(
                    $"Channel runtime transport '{channelType}' has no installed plugin.");
        }
        _transports = values;
    }

    internal IChannelRuntimeTransport Resolve(string channelType) =>
        _transports.TryGetValue(channelType, out var transport)
            ? transport
            : throw new UnsupportedChannelCapabilityException(
                channelType, nameof(IChannelRuntimeTransport));
}

internal sealed class ChannelPluginDescriptorCatalog
{
    private readonly ChannelAdapterCatalog _plugins;

    public ChannelPluginDescriptorCatalog(ChannelAdapterCatalog plugins) =>
        _plugins = plugins;

    internal ChannelPluginDescriptorCatalog(IEnumerable<IChannelPlugin> plugins)
        : this(new ChannelAdapterCatalog(plugins)) { }

    internal IReadOnlyList<ChannelPluginDescriptor> All => _plugins.Descriptors;

    internal bool TryGet(string? type, out ChannelPluginDescriptor descriptor)
    {
        if (type is not null && _plugins.TryGetDescriptor(type, out descriptor!)) return true;
        descriptor = null!;
        return false;
    }

    internal ChannelPluginDescriptor Get(string type) =>
        TryGet(type, out var descriptor)
            ? descriptor
            : throw new UnsupportedChannelTypeException(type);

    internal static void ValidateDescriptor(ChannelPluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Type)
            || descriptor.Type != descriptor.Type.Trim()
            || descriptor.Type.Length > 100
            || !TextBounds.IsPersistable(descriptor.Type))
            throw new InvalidOperationException(
                "Channel plugin type must contain 1 to 100 trim-stable characters.");
        if (string.IsNullOrWhiteSpace(descriptor.DisplayName)
            || descriptor.DisplayName != descriptor.DisplayName.Trim()
            || descriptor.DisplayName.Length > 100
            || !TextBounds.IsPersistable(descriptor.DisplayName))
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' display name must contain 1 to 100 trim-stable characters.");
        if ((descriptor.Capabilities & ~ChannelPluginDescriptor.KnownCapabilities) != 0)
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' advertised unknown capability flags.");

        RequireAny(descriptor, ChannelCapabilities.InboundText,
            ChannelCapabilities.InboundDirectMessages |
            ChannelCapabilities.InboundGroupMessages,
            "inbound direct or group messages");
        RequireAny(descriptor, ChannelCapabilities.OutboundText,
            ChannelCapabilities.OutboundDirectMessages |
            ChannelCapabilities.OutboundGroupMessages,
            "outbound direct or group messages");
        RequireAll(descriptor, ChannelCapabilities.InboundDirectMessages,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundDirectMessages,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAll(descriptor, ChannelCapabilities.InboundGroupMessages,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundGroupMessages,
            ChannelCapabilities.OutboundText, "outbound text");

        RequireAll(descriptor, ChannelCapabilities.InboundThreads,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundThreads,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAll(descriptor, ChannelCapabilities.InboundReplies,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundReplies,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundRichMessages,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAny(descriptor, ChannelCapabilities.InboundAttachments,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAny(descriptor, ChannelCapabilities.OutboundAttachments,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAny(descriptor, ChannelCapabilities.InboundReactions,
            ChannelCapabilities.InboundText | ChannelCapabilities.OutboundText,
            "inbound or outbound text");
        RequireAny(descriptor, ChannelCapabilities.OutboundReactions,
            ChannelCapabilities.InboundText | ChannelCapabilities.OutboundText,
            "inbound or outbound text");
        RequireAny(descriptor, ChannelCapabilities.InboundMessageEdits,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAny(descriptor, ChannelCapabilities.OutboundMessageEdits,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAny(descriptor, ChannelCapabilities.InboundMessageDeletes,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAny(descriptor, ChannelCapabilities.OutboundMessageDeletes,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAll(descriptor, ChannelCapabilities.InboundReadReceipts,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundReadReceipts,
            ChannelCapabilities.InboundText, "inbound text");
        RequireAny(descriptor, ChannelCapabilities.OutboundTypingIndicators,
            ChannelCapabilities.OutboundText, "outbound text");
        RequireAll(descriptor, ChannelCapabilities.OutboundStreaming,
            ChannelCapabilities.OutboundText | ChannelCapabilities.OutboundMessageEdits,
            "outbound text and outbound message edits");
        RequireAll(descriptor, ChannelCapabilities.InteractiveAuthentication,
            ChannelCapabilities.Authentication, "authentication");

        ChannelConfiguration.ValidateDescriptor(descriptor);
        ValidateBindingPresentation(descriptor);
    }

    private static void ValidateBindingPresentation(ChannelPluginDescriptor descriptor)
    {
        var supportsDirect = descriptor.Supports(ChannelCapabilities.InboundDirectMessages);
        var supportsGroup = descriptor.Supports(ChannelCapabilities.InboundGroupMessages);
        if (!supportsDirect && !supportsGroup) return;
        var presentation = descriptor.BindingPresentation
            ?? throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' must describe its binding fields.");
        ValidateText(descriptor, presentation.HelpText, "binding help", 1_000);
        ValidateField(descriptor, presentation.DisplayName, "display-name");
        ValidateField(descriptor, presentation.AllowedUsers, "allowed-users");
        if ((supportsDirect && presentation.Direct is null)
            || (supportsGroup && presentation.Group is null))
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' must describe every supported inbound binding kind.");
        if (presentation.Direct is not null)
            ValidateKind(descriptor, presentation.Direct, "direct");
        if (presentation.Group is not null)
            ValidateKind(descriptor, presentation.Group, "group");
        var describesThread = presentation.Direct?.ThreadId is not null
                              || presentation.Group?.ThreadId is not null
                              || presentation.Direct?.Subconversations is not null
                              || presentation.Group?.Subconversations is not null;
        if (!descriptor.Supports(ChannelCapabilities.InboundThreads) && describesThread)
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' describes inbound threads without advertising that capability.");
        if (descriptor.Supports(ChannelCapabilities.InboundThreads) && !describesThread)
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' must describe its inbound thread ID field.");
    }

    private static void ValidateKind(
        ChannelPluginDescriptor descriptor,
        ChannelBindingKindPresentationDescriptor kind,
        string name)
    {
        ValidateText(descriptor, kind.Label, $"{name} binding label", 100);
        ValidateText(descriptor, kind.HelpText, $"{name} binding help", 1_000);
        ValidateField(descriptor, kind.ConversationId, $"{name} conversation-id");
        if (kind.ScopeId is not null)
            ValidateField(descriptor, kind.ScopeId, $"{name} scope-id");
        if (kind.ThreadId is not null)
            ValidateField(descriptor, kind.ThreadId, $"{name} thread-id");
        if (kind.Subconversations is not null)
        {
            ValidateText(descriptor, kind.Subconversations.Label,
                $"{name} sub-conversation label", 100);
            ValidateText(descriptor, kind.Subconversations.HelpText,
                $"{name} sub-conversation help", 1_000);
        }
    }

    private static void ValidateField(
        ChannelPluginDescriptor descriptor,
        ChannelBindingFieldPresentationDescriptor field,
        string name)
    {
        ValidateText(descriptor, field.Label, $"{name} field label", 100);
        ValidateText(descriptor, field.HelpText, $"{name} field help", 1_000);
        if (field.Placeholder is not null)
            ValidateText(descriptor, field.Placeholder, $"{name} field placeholder", 1_000);
    }

    private static void ValidateText(
        ChannelPluginDescriptor descriptor,
        string value,
        string name,
        int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Length > maximum
            || !TextBounds.IsPersistable(value))
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' {name} must contain 1 to {maximum} trim-stable characters.");
    }

    private static void RequireAny(
        ChannelPluginDescriptor descriptor,
        ChannelCapabilities capability,
        ChannelCapabilities required,
        string requiredDescription)
    {
        if (descriptor.Supports(capability)
            && (descriptor.Capabilities & required) == 0)
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' requires {requiredDescription} when {capability} is advertised.");
    }

    private static void RequireAll(
        ChannelPluginDescriptor descriptor,
        ChannelCapabilities capability,
        ChannelCapabilities required,
        string requiredDescription)
    {
        if (descriptor.Supports(capability) && !descriptor.Supports(required))
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' requires {requiredDescription} when {capability} is advertised.");
    }
}
