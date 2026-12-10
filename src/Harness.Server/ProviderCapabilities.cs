using System.Text.Json;

internal enum ProviderPurpose
{
    Chat,
    GoalLedger,
    SkillLearning,
    Compaction,
    MemoryCurator,
    Embedding,
    SpeechToText,
    TextToSpeech,
    ImageGeneration,
    MusicGeneration,
    SoundEffectGeneration,
    Reranking,
    FeedbackCuration
}

[Flags]
internal enum ProviderCapabilities
{
    None = 0,
    Chat = 1 << 0,
    Streaming = 1 << 1,
    Tools = 1 << 2,
    RequiredToolChoice = 1 << 3,
    ReasoningEffortSelection = 1 << 4,
    NativeContinuation = 1 << 5,
    PromptMetrics = 1 << 6,
    TextCompletion = 1 << 7,
    Embeddings = 1 << 8,
    ModelCatalog = 1 << 9,
    Health = 1 << 10,
    Authentication = 1 << 11,
    DeferredToolExecution = 1 << 12,
    InlineToolExecution = 1 << 13,
    InteractiveAuthentication = 1 << 14,
    PromptCaching = 1 << 15,
    SpeechToText = 1 << 16,
    TextToSpeech = 1 << 17,
    RunSteering = 1 << 18,
    StructuredOutput = 1 << 19,
    ImageGeneration = 1 << 20,
    FunctionSubmission = 1 << 21,
    MusicGeneration = 1 << 22,
    SoundEffectGeneration = 1 << 23,
    Reranking = 1 << 24
}

internal sealed record ProviderPluginDescriptor(
    string Type,
    string DisplayName,
    ProviderCapabilities Capabilities,
    IReadOnlyList<ProviderConfigurationFieldDescriptor> ConfigurationFields)
{
    internal const ProviderCapabilities KnownCapabilities =
        ProviderCapabilities.Chat |
        ProviderCapabilities.Streaming |
        ProviderCapabilities.Tools |
        ProviderCapabilities.RequiredToolChoice |
        ProviderCapabilities.ReasoningEffortSelection |
        ProviderCapabilities.NativeContinuation |
        ProviderCapabilities.PromptMetrics |
        ProviderCapabilities.TextCompletion |
        ProviderCapabilities.Embeddings |
        ProviderCapabilities.ModelCatalog |
        ProviderCapabilities.Health |
        ProviderCapabilities.Authentication |
        ProviderCapabilities.DeferredToolExecution |
        ProviderCapabilities.InlineToolExecution |
        ProviderCapabilities.InteractiveAuthentication |
        ProviderCapabilities.PromptCaching |
        ProviderCapabilities.SpeechToText |
        ProviderCapabilities.TextToSpeech |
        ProviderCapabilities.RunSteering |
        ProviderCapabilities.StructuredOutput |
        ProviderCapabilities.ImageGeneration |
        ProviderCapabilities.FunctionSubmission |
        ProviderCapabilities.MusicGeneration |
        ProviderCapabilities.SoundEffectGeneration |
        ProviderCapabilities.Reranking;

    public IReadOnlyList<string> CapabilityNames => CapabilityNamesFor(Capabilities);

    internal static IReadOnlyList<string> CapabilityNamesFor(ProviderCapabilities capabilities) =>
        Enum.GetValues<ProviderCapabilities>()
        .Where(capability => capability != ProviderCapabilities.None
                             && (capabilities & capability) == capability)
        .Select(capability => LowerCamel(capability.ToString()))
        .ToArray();

    /// <summary>What the provider type can do. A configured provider can be narrower (<see cref="Supports(ProviderPurpose, ProviderUseFor)"/>).</summary>
    public IReadOnlyList<string> SupportedPurposes => Enum.GetValues<ProviderPurpose>()
        .Where(TypeSupports)
        .Select(purpose => LowerCamel(purpose.ToString()))
        .ToArray();

    internal bool Supports(ProviderCapabilities capability) =>
        (Capabilities & capability) == capability;

    /// <summary>
    /// The one test of whether a configured provider serves a purpose: its type must support the purpose and, where the
    /// type offers the Use for setting, the setting must include the purpose (<see cref="ProviderUsage.Allows"/>). A type
    /// without the setting reports <see cref="ProviderUseFor.Both"/> and is not narrowed.
    /// </summary>
    internal bool Supports(ProviderPurpose purpose, ProviderUseFor useFor) =>
        TypeSupports(purpose) && (!OffersUseFor || ProviderUsage.Allows(useFor, purpose));

    /// <summary>
    /// Whether this type offers the Use for setting: it supports the conversation family and embeddings. Its choices
    /// include Reranking exactly when the type also reranks (<see cref="ProviderUsage.FieldFor"/>).
    /// </summary>
    internal bool OffersUseFor => TypeSupports(ProviderPurpose.Embedding)
        && ProviderUsage.ConversationPurposes.Any(TypeSupports);

    /// <summary>The provider type's own purposes, before any provider's Use for setting narrows them.</summary>
    internal bool TypeSupports(ProviderPurpose purpose) => purpose switch
    {
        ProviderPurpose.Chat =>
            Supports(ProviderCapabilities.Chat | ProviderCapabilities.Tools |
                     ProviderCapabilities.ModelCatalog)
            && (Supports(ProviderCapabilities.NativeContinuation)
                || Supports(ProviderCapabilities.PromptMetrics)),
        ProviderPurpose.GoalLedger or ProviderPurpose.SkillLearning =>
            Supports(ProviderCapabilities.PromptMetrics |
                     ProviderCapabilities.TextCompletion |
                     ProviderCapabilities.FunctionSubmission),
        ProviderPurpose.Compaction =>
            Supports(ProviderCapabilities.PromptMetrics |
                     ProviderCapabilities.TextCompletion),
        ProviderPurpose.MemoryCurator =>
            Supports(ProviderCapabilities.PromptMetrics |
                     ProviderCapabilities.TextCompletion),
        ProviderPurpose.Embedding => Supports(ProviderCapabilities.Embeddings),
        ProviderPurpose.SpeechToText => Supports(ProviderCapabilities.SpeechToText),
        ProviderPurpose.TextToSpeech => Supports(ProviderCapabilities.TextToSpeech),
        ProviderPurpose.ImageGeneration => Supports(ProviderCapabilities.ImageGeneration),
        ProviderPurpose.MusicGeneration => Supports(ProviderCapabilities.MusicGeneration),
        ProviderPurpose.SoundEffectGeneration => Supports(ProviderCapabilities.SoundEffectGeneration),
        ProviderPurpose.Reranking => Supports(ProviderCapabilities.Reranking),
        // A bounded tool loop the server runs itself: chat with tools whose calls come back to Harness.
        ProviderPurpose.FeedbackCuration =>
            Supports(ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.DeferredToolExecution),
        _ => false
    };

    private static string LowerCamel(string value) =>
        char.ToLowerInvariant(value[0]) + value[1..];
}

internal enum ProviderConfigurationFieldType
{
    String,
    HttpUrl,
    Integer,
    Boolean,
    Choice
}

internal enum ProviderConfigurationProjection
{
    None,
    BaseUrl,
    EmbeddingDimensions,
    UseFor
}

/// <summary>One allowed value of a <see cref="ProviderConfigurationFieldType.Choice"/> field and its plain label.</summary>
internal sealed record ProviderConfigurationOption(string Value, string Label);

internal sealed record ProviderConfigurationFieldDescriptor(
    string Key,
    string Label,
    ProviderConfigurationFieldType Type,
    bool Required = false,
    string? HelpText = null,
    int? Minimum = null,
    int? Maximum = null,
    int? MaximumLength = null,
    ProviderConfigurationProjection Projection = ProviderConfigurationProjection.None,
    IReadOnlyList<ProviderConfigurationOption>? Options = null)
{
    public string Kind => char.ToLowerInvariant(Type.ToString()[0]) + Type.ToString()[1..];
    public string? ProjectionName => Projection == ProviderConfigurationProjection.None
        ? null
        : char.ToLowerInvariant(Projection.ToString()[0]) + Projection.ToString()[1..];
}

internal interface IProviderPlugin
{
    ProviderPluginDescriptor Descriptor { get; }
}

// Speech transports deliberately use streams and media types rather than a
// provider SDK's file, tensor, or PCM classes. Channel media can therefore be
// connected later without making Core or channel adapters provider-specific.
internal sealed record ProviderSpeechToTextRequest(
    Stream Audio,
    string MediaType,
    string? Language = null,
    string FileName = "audio.wav");

/// <param name="EmphasizedText">
/// <paramref name="Text"/> with emphasis markup (<see cref="SpeechEmphasisMarkup"/>), when the provider scored word emphasis
/// and at least one word reached a level; null otherwise.
/// </param>
internal sealed record ProviderSpeechToTextResult(
    string Text,
    string? Language = null,
    string? EmphasizedText = null);

internal interface IProviderSpeechToTextCapability
{
    Task<ProviderSpeechToTextResult> TranscribeAsync(
        ProviderConfig provider,
        ProviderSpeechToTextRequest request,
        CancellationToken cancellationToken);
}

/// <param name="ContextId">
/// Sent as <c>context_id</c>: every chunk of one spoken reply carries the same id, so the speech server can keep
/// voice and prosody continuous across the chunks. Null for a standalone request.
/// </param>
internal sealed record ProviderTextToSpeechRequest(
    string Text,
    string? Voice = null,
    string? ContextId = null,
    ProviderZonosExpression? Expression = null,
    double? OutputGain = null);

internal readonly record struct VoiceSynthesisDecision(ProviderZonosExpression? Expression, double? OutputGain);

[Flags]
internal enum VoiceSynthesisControls
{
    None = 0,
    Expression = 1,
    OutputGain = 2,
}

/// <summary>Optional native Zonos strengths. An omitted value lets the provider use its default.</summary>
internal sealed record ProviderZonosExpression(
    double? Valence = null,
    double? Arousal = null,
    double? Projection = null,
    double? Pace = null,
    double? Chatty = null,
    double? Lively = null,
    double? Hesitant = null,
    double? Happy = null,
    double? Sad = null,
    double? Calm = null,
    double? Angry = null,
    double? Scared = null,
    double? Confused = null)
{
    internal bool HasValues => Valence.HasValue || Arousal.HasValue || Projection.HasValue || Pace.HasValue
        || Chatty.HasValue || Lively.HasValue || Hesitant.HasValue || Happy.HasValue || Sad.HasValue
        || Calm.HasValue || Angry.HasValue || Scared.HasValue || Confused.HasValue;

    internal bool IsValid => InRange(Valence, -1) && InRange(Arousal, -1) && InRange(Projection, -1) && InRange(Pace, -1)
        && InRange(Chatty, -1) && InRange(Lively, -1) && InRange(Hesitant, -1)
        && InRange(Happy, 0) && InRange(Sad, 0) && InRange(Calm, 0) && InRange(Angry, 0)
        && InRange(Scared, 0) && InRange(Confused, 0);

    // Ordered comparisons reject NaN and both infinities as well as values outside the axis range.
    private static bool InRange(double? value, double minimum) =>
        value is not { } strength || strength >= minimum && strength <= 1;
}

internal sealed record ProviderSpeechAudio(
    string MediaType,
    int? SampleRate = null,
    int? ChannelCount = null,
    bool? OutputGainAcknowledged = null);

internal static class ProviderSpeechContract
{
    internal const int MaxAudioBytes = 25 * 1024 * 1024;
    internal const int MaxTranscriptionBytes = 64 * 1024;
    /// <summary>A transcription with per-word timings and emphasis: about 80 bytes per word, 600 s of speech.</summary>
    internal const int MaxWordTranscriptionBytes = 512 * 1024;
    internal const int MaxTranscriptionWords = 10_000;
    internal const int MaxTextCharacters = 4_096;
    internal const int MaxLanguageLength = 100;
    internal const int MaxVoiceLength = 500;
    /// <summary>The speech server's <c>context_id</c> limit.</summary>
    internal const int MaxContextIdLength = 200;
    internal const int MaxFileNameLength = 255;

    internal static ProviderSpeechToTextRequest Validate(ProviderSpeechToTextRequest? request)
    {
        if (request?.Audio is null || !request.Audio.CanRead
            || !ValidMediaType(request.MediaType)
            || !ProviderResultContract.ValidOptionalText(request.Language, MaxLanguageLength)
            || !ValidFileName(request.FileName))
            throw new ArgumentException("Speech-to-text input is invalid.", nameof(request));
        return request;
    }

    internal static ProviderTextToSpeechRequest Validate(ProviderTextToSpeechRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Text)
            || !TextBounds.IsPersistable(request.Text)
            || request.Text.Length > MaxTextCharacters
            || request.Text != request.Text.Trim()
            || !ProviderResultContract.ValidOptionalText(request.Voice, MaxVoiceLength)
            || !ProviderResultContract.ValidOptionalText(request.ContextId, MaxContextIdLength)
            || request.Expression is { IsValid: false }
            || (request.OutputGain is { } gain && !(gain >= 0 && gain <= 1)))
            throw new ArgumentException("Text-to-speech input is invalid.", nameof(request));
        return request;
    }

    internal static ProviderSpeechToTextResult Validate(ProviderSpeechToTextResult? result)
    {
        // A valid recognizer result can contain no speech. Preserve canonical
        // empty text while keeping malformed/null and non-normalized results invalid.
        if (result is null || result.Text is null
            || !TextBounds.IsPersistable(result.Text)
            || result.Text.Length > 20_000
            || result.Text != result.Text.Trim()
            || !ProviderResultContract.ValidOptionalText(result.Language, MaxLanguageLength)
            || result.EmphasizedText is { } marked && (marked.Length > SpeechEmphasisMarkup.MaximumLength
                || !SpeechEmphasisMarkup.Marks(marked, result.Text)))
            throw new ProviderProtocolException("Speech provider returned an invalid transcription.");
        return result;
    }

    internal static ProviderSpeechAudio Validate(ProviderSpeechAudio? result)
    {
        if (result is null || !ValidMediaType(result.MediaType)
            || result.SampleRate is <= 0 or > 384_000
            || result.ChannelCount is <= 0 or > 32)
            throw new ProviderProtocolException("Speech provider returned invalid audio metadata.");
        return result;
    }

    private static bool ValidMediaType(string? value) =>
        value is { Length: > 0 and <= 200 }
        && TextBounds.IsPersistable(value)
        && value == value.Trim()
        && !value.Any(char.IsControl)
        && System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(value, out var parsed)
        && parsed.MediaType is { Length: > 6 } mediaType
        && mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
        && !mediaType.Contains('*');

    private static bool ValidFileName(string? value) =>
        value is { Length: > 0 and <= MaxFileNameLength }
        && TextBounds.IsPersistable(value)
        && value == value.Trim()
        && value == Path.GetFileName(value)
        && !value.Contains('/')
        && !value.Contains('\\')
        && value is not "." and not ".."
        && !value.Any(char.IsControl);
}

internal interface IProviderTextToSpeechCapability
{
    Task<ProviderSpeechAudio> SynthesizeAsync(
        ProviderConfig provider,
        ProviderTextToSpeechRequest request,
        Stream destination,
        CancellationToken cancellationToken);
}

internal interface IProviderChatCapability
{
    IProviderTurnExecutor TurnExecutor { get; }
}

internal interface IProviderStreamingChatCapability;
internal interface IProviderRequiredToolChoiceCapability;
internal interface IProviderReasoningEffortSelectionCapability;
internal interface IProviderNativeContinuationCapability
{
    Task<string> GetContinuationScopeAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}
internal interface IProviderDeferredToolExecutionCapability;
internal interface IProviderInlineToolExecutionCapability;
internal interface IProviderPromptCachingCapability;
// Same-turn steering is optional provider functionality. Core supplies a
// ordered stream of replacement instructions; capable providers translate it
// to their native in-flight turn operation.
internal interface IProviderRunSteeringCapability;
internal interface IProviderRuntimeSystemMessageCapability
{
    IReadOnlyList<HarnessToolDefinition> RuntimeSystemMessageTools => HarnessToolCatalog.All;

    Task<bool> ProbeRuntimeSystemMessageAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);

    Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider,
        IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
        ReferenceEquals(tools, HarnessToolCatalog.All)
            ? ProbeRuntimeSystemMessageAsync(provider, cancellationToken)
            : throw new UnsupportedProviderCapabilityException(provider.Type, "Runtime-system probe with selected tools");
}

// Known is false when nothing has been verified yet: not signed in or out, just unverified. VerifiedAt says how
// old a last-known answer is; a stopped runtime never turns one into a claim about the present (spec 9.2.4).
internal sealed record ProviderAuthenticationStatus(
    bool Authenticated,
    string? AccountType,
    string? DisplayIdentifier = null,
    string? PlanType = null,
    bool Known = true,
    DateTimeOffset? VerifiedAt = null,
    string? RuntimeState = null,
    bool Unresolved = false);

internal interface IProviderAuthenticationCapability
{
    Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}

internal enum ProviderAuthenticationFlowKind
{
    DeviceCode,
    BrowserAuthorizationCode
}

internal sealed record ProviderAuthenticationChallenge(
    string LoginId,
    string VerificationUrl,
    string? UserCode,
    DateTimeOffset ExpiresAt,
    ProviderAuthenticationFlowKind FlowKind = ProviderAuthenticationFlowKind.DeviceCode);

internal enum ProviderAuthenticationCompletionState
{
    Pending,
    Succeeded,
    Failed,
    Unavailable,
    Expired,
    Cancelled
}

internal sealed record ProviderAuthenticationCompletion(
    ProviderAuthenticationCompletionState State,
    DateTimeOffset ExpiresAt);

/// <summary>Who is acting on an account: the server's own view of the request, never anything a client named.</summary>
internal sealed record ProviderAuthenticationActor(Guid OwnerUserId, Guid? SessionId);

internal interface IProviderInteractiveAuthenticationCapability
{
    // A passive read: it never starts anything, and answers from what is already known.
    Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
        ProviderAuthenticationActor actor,
        CancellationToken cancellationToken);
    // An explicit owner request, which may start a runtime and always verifies.
    Task<ProviderAuthenticationStatus> RefreshAuthenticationStatusAsync(
        ProviderAuthenticationActor actor,
        CancellationToken cancellationToken) =>
        GetAuthenticationStatusAsync(actor, cancellationToken);
    Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(
        ProviderAuthenticationActor actor,
        CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(
        ProviderAuthenticationActor actor,
        string loginId,
        TimeSpan wait,
        CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(
        ProviderAuthenticationActor actor,
        string loginId,
        CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(
        ProviderAuthenticationActor actor,
        string loginId,
        string authorizationCode,
        CancellationToken cancellationToken) =>
        throw new UnsupportedProviderCapabilityException("authentication", "Browser authorization code submission");
}

/// <summary>An owner explicitly asked for current facts. This may start a runtime; every passive read must not.</summary>
internal interface IProviderLiveRefreshCapability
{
    Task<ProviderLiveRefresh> RefreshAsync(ProviderConfig provider, CancellationToken cancellationToken);
}

internal sealed record ProviderLiveRefresh(ProviderAuthenticationStatus Authentication, IReadOnlyList<ProviderModel>? Models);

internal interface IProviderAuthenticationReconciler
{
    string ProviderType { get; }
    Task ReconcileAsync(Guid ownerUserId, CancellationToken cancellationToken);
}

internal sealed class ProviderAuthenticationReconcilerCatalog
{
    private readonly IReadOnlyDictionary<string, IProviderAuthenticationReconciler> _reconcilers;

    public ProviderAuthenticationReconcilerCatalog(
        IEnumerable<IProviderAuthenticationReconciler> reconcilers,
        ProviderPluginDescriptorCatalog plugins)
    {
        var byType = new Dictionary<string, IProviderAuthenticationReconciler>(StringComparer.Ordinal);
        foreach (var reconciler in reconcilers)
        {
            ArgumentNullException.ThrowIfNull(reconciler);
            if (string.IsNullOrWhiteSpace(reconciler.ProviderType)
                || reconciler.ProviderType != reconciler.ProviderType.Trim())
                throw new InvalidOperationException(
                    "Provider authentication reconciler types must be non-empty and trim-stable.");
            if (!byType.TryAdd(reconciler.ProviderType, reconciler))
                throw new InvalidOperationException(
                    $"Provider authentication reconciler '{reconciler.ProviderType}' was registered more than once.");
            var descriptor = plugins.Get(reconciler.ProviderType);
            if (!descriptor.Supports(ProviderCapabilities.InteractiveAuthentication))
                throw new InvalidOperationException(
                    $"Provider authentication reconciler '{reconciler.ProviderType}' requires an installed plugin with interactive authentication.");
        }
        _reconcilers = byType;
    }

    internal Task ReconcileAsync(
        string providerType,
        Guid ownerUserId,
        CancellationToken cancellationToken) =>
        _reconcilers.TryGetValue(providerType, out var reconciler)
            ? reconciler.ReconcileAsync(ownerUserId, cancellationToken)
            : Task.CompletedTask;
}

internal sealed class ProviderAuthenticationCapacityException(Exception innerException)
    : Exception("Too many provider authentication sessions are active.", innerException);
internal sealed class ProviderAuthenticationSessionNotFoundException(Exception innerException)
    : Exception("Provider authentication session was not found.", innerException);
internal sealed class ProviderAuthenticationCodeRejectedException
    : Exception
{
    internal ProviderAuthenticationCodeRejectedException()
        : base("The provider authorization code was invalid.") { }
}

internal interface IProviderHealthCapability
{
    Task<ProviderHealthStatus> GetHealthAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}

internal interface IProviderPromptMetricsCapability
{
    Task<HarnessProviderModelSupport> GetModelSupportAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HarnessProviderModelSupport(false, false));
    }

    Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);

    Task<ProviderMetadata> GetOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);

    Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        CancellationToken cancellationToken);

    Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) =>
        CountPromptTokensAsync(
            provider, messages, HarnessToolChoice.Auto, cancellationToken);

    Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        IReadOnlyList<HarnessToolDefinition> tools,
        CancellationToken cancellationToken) =>
        ReferenceEquals(tools, HarnessToolCatalog.All)
            ? CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken)
            : throw new UnsupportedProviderCapabilityException(provider.Type, "Exact counting for selected tools");

    // Interactive controls that change template rendering must be included in
    // exact measurement. Hidden completion policy uses HarnessTextCompletionOptions.
    Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        IReadOnlyList<HarnessToolDefinition> tools,
        HarnessPromptMeasurementOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ReasoningEffort is not null || options.ThinkingTokenBudget is not null)
            throw new UnsupportedProviderCapabilityException(
                provider.Type, "Exact counting with reasoning-effort selection");
        return ReferenceEquals(tools, HarnessToolCatalog.All)
            ? CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken)
            : CountPromptTokensAsync(provider, messages, toolChoice, tools, cancellationToken);
    }

    Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken);

    Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessTextCompletionOptions options,
        CancellationToken cancellationToken)
    {
        ProviderCompletionOptionsContract.RequireDefault(
            provider.Type, options, "Exact counting with explicit completion options");
        return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
    }
}

internal sealed record HarnessPromptMeasurementOptions(string? ReasoningEffort = null, int? ThinkingTokenBudget = null);

internal interface IProviderTextCompletionCapability
{
    Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        HarnessPromptCaching promptCaching,
        CancellationToken cancellationToken);

    Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        HarnessPromptCaching promptCaching,
        HarnessTextCompletionOptions options,
        CancellationToken cancellationToken)
    {
        ProviderCompletionOptionsContract.RequireDefault(
            provider.Type, options, "Text completion with explicit completion options");
        return CompleteNonStreamingAsync(
            provider, messages, maxCompletionTokens, temperature, maxResponseBytes,
            promptCaching, cancellationToken);
    }
}

internal static class ProviderCompletionOptionsContract
{
    internal static void ValidateMeasurement(HarnessTextCompletionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ThinkingTokenBudget is < -1)
            throw new ArgumentOutOfRangeException(nameof(options), "Thinking token budget must be -1 or non-negative.");
        if (!Enum.IsDefined(options.RequestLane)) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.JsonSchema is { } schema && (string.IsNullOrWhiteSpace(schema.Name)
            || schema.Name.Length > 100 || schema.Schema.ValueKind != JsonValueKind.Object))
            throw new ArgumentException("A structured completion requires a valid JSON schema.", nameof(options));
        if (options.JsonSchema is not null && (options.Function is not null || options.AdditionalFunction is not null))
            throw new ArgumentException("A completion cannot combine JSON output and function submission.", nameof(options));
    }

    // The basic overload has no channel for explicit request policy. A provider
    // supporting these controls must implement the options overload itself.
    internal static void RequireDefault(
        string providerType, HarnessTextCompletionOptions options, string capability)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options is not
            {
                EnableThinking: null,
                JsonSchema: null,
                Function: null,
                AdditionalFunction: null,
                ThinkingTokenBudget: null,
                RequestLane: HarnessProviderRequestLane.BackgroundMaintenance
            })
            throw new UnsupportedProviderCapabilityException(providerType, capability);
    }
}

// Marker capability: the provider enforces caller-supplied JSON schemas for
// non-streaming text completion rather than merely accepting advisory text.
internal interface IProviderStructuredOutputCapability;

// Marker capability: supports private non-streaming function submissions, including
// the bounded optional helper choice in HarnessTextCompletionOptions. Counting and
// generation must honor the same options. Harness still validates every submission;
// provider-side constraint enforcement or semantic quality is not implied.
internal interface IProviderFunctionSubmissionCapability;

internal sealed record HarnessTextCompletionOptions(
    // Null retains provider policy; true/false explicitly select the same template
    // mode for exact prompt counting and generation.
    bool? EnableThinking,
    HarnessJsonSchema? JsonSchema = null,
    HarnessFunctionDefinition? Function = null,
    // Private goal observation can select one nonterminal helper or its terminal
    // submission. Other hidden workflows retain their single forced function.
    HarnessFunctionDefinition? AdditionalFunction = null,
    // -1 retains the provider-defined default/unrestricted reasoning policy;
    // it does not override independently configured server limits.
    // non-negative values are hard reasoning-token budgets for bounded work.
    int? ThinkingTokenBudget = null,
    HarnessProviderRequestLane RequestLane = HarnessProviderRequestLane.BackgroundMaintenance,
    // Whose usage statistics this call counts toward and why (docs/usage.md); it changes nothing sent.
    ProviderCallAttribution? Attribution = null);

internal sealed record HarnessFunctionDefinition(string Name, string Description, JsonElement Parameters);

internal sealed class ProviderFunctionSubmissionException(
    string providerLabel, string failureCategory, HarnessTextUsage? usage, HarnessFinishReason? finishReason = null,
    IReadOnlyList<HarnessToolCall>? receivedCalls = null)
    : ProviderProtocolException($"{providerLabel} returned an invalid function submission ({failureCategory}).")
{
    // Observation-local provenance, never executed or included in diagnostics. Empty
    // means no complete unambiguous call group could safely be retained.
    internal IReadOnlyList<HarnessToolCall> ReceivedCalls { get; } = receivedCalls?.ToArray() ?? [];
    internal string FailureCategory { get; } = failureCategory;
    internal HarnessTextUsage? Usage { get; } = usage;
    internal HarnessFinishReason? FinishReason { get; } = finishReason;
}

internal sealed record HarnessJsonSchema(string Name, JsonElement Schema);

internal sealed record ProviderModel(
    string Id,
    int? ContextMaximum = null,
    string? Name = null,
    string? DisplayName = null,
    string? Description = null,
    IReadOnlyList<string>? InputModalities = null,
    IReadOnlyList<string>? SupportedReasoningEfforts = null,
    string? DefaultReasoningEffort = null,
    bool? IsDefault = null,
    IReadOnlyDictionary<string, string>? ReasoningEffortAliases = null,
    ProviderMediaLimits? MediaLimits = null)
{
    internal string? CanonicalReasoningEffort(string? effort) =>
        effort is not null && ReasoningEffortAliases?.TryGetValue(effort, out var canonical) == true
            ? canonical : effort;
}

internal interface IProviderModelCatalogCapability
{
    Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}

internal static class ProviderModelCatalogContract
{
    internal static IReadOnlyList<ProviderModel> Normalize(
        IReadOnlyList<ProviderModel>? models)
    {
        if (models is null || models.Count > 1_000)
            throw new ProviderModelCatalogException();
        var result = new List<ProviderModel>(models.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var defaultSeen = false;
        foreach (var model in models)
        {
            if (model is null
                || !ProviderResultContract.ValidText(model.Id, ProviderConfig.MaxModelLength)
                || !ids.Add(model.Id)
                || !ProviderResultContract.ValidOptionalText(model.Name, 500)
                || !ProviderResultContract.ValidOptionalText(model.DisplayName, 500)
                || !ProviderResultContract.ValidOptionalText(model.Description, 10_000)
                || model.ContextMaximum is <= 0
                || !TryNormalizeStrings(model.InputModalities, out var modalities)
                || !TryNormalizeStrings(
                    model.SupportedReasoningEfforts, out var reasoningEfforts)
                || model.DefaultReasoningEffort is not null
                && (reasoningEfforts is null
                    || !reasoningEfforts.Contains(
                        model.DefaultReasoningEffort, StringComparer.Ordinal))
                || !TryNormalizeAliases(model.ReasoningEffortAliases, reasoningEfforts, out var aliases)
                || model.IsDefault == true && defaultSeen)
                throw new ProviderModelCatalogException();
            defaultSeen |= model.IsDefault == true;
            result.Add(model with
            {
                InputModalities = modalities,
                SupportedReasoningEfforts = reasoningEfforts,
                ReasoningEffortAliases = aliases
            });
        }
        return result.AsReadOnly();
    }

    private static bool TryNormalizeAliases(IReadOnlyDictionary<string, string>? values,
        IReadOnlyList<string>? efforts, out IReadOnlyDictionary<string, string>? normalized)
    {
        normalized = null;
        if (values is null) return true;
        if (values.Count > 100 || efforts is null) return false;
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (alias, canonical) in values)
        {
            if (!ProviderResultContract.ValidText(alias, 100)
                || !ProviderResultContract.ValidText(canonical, 100)
                || efforts.Contains(alias, StringComparer.Ordinal)
                || !efforts.Contains(canonical, StringComparer.Ordinal)
                || !copy.TryAdd(alias, canonical)) return false;
        }
        normalized = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(copy);
        return true;
    }

    private static bool TryNormalizeStrings(
        IReadOnlyList<string>? values,
        out IReadOnlyList<string>? normalized)
    {
        normalized = null;
        if (values is null) return true;
        if (values.Count > 100) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var copy = new string[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            if (!ProviderResultContract.ValidText(value, 100) || !seen.Add(value)) return false;
            copy[index] = value;
        }
        normalized = Array.AsReadOnly(copy);
        return true;
    }

}

internal sealed class ProviderModelCatalogException : ProviderProtocolException
{
    internal ProviderModelCatalogException()
        : base("Provider returned an invalid model catalog.") { }
}

internal interface IProviderEmbeddingCapability
{
    int GetDimensions(ProviderConfig provider);

    Task<float[]> EmbedAsync(
        ProviderConfig provider,
        string input,
        int expectedDimensions,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        ProviderConfig provider,
        IReadOnlyList<string> inputs,
        int expectedDimensions,
        CancellationToken cancellationToken);

    // A document may exceed a backend's single-context capacity. Every vector
    // represents a complete contiguous token window; callers retain full source
    // and rank a document by its maximum chunk similarity, never an averaged or
    // truncated substitute. Existing single-vector providers retain their path.
    async Task<IReadOnlyList<float[]>> EmbedChunksAsync(ProviderConfig provider, string input,
        int expectedDimensions, CancellationToken cancellationToken) =>
        [await EmbedAsync(provider, input, expectedDimensions, cancellationToken)];

    async Task<IReadOnlyList<IReadOnlyList<float[]>>> EmbedBatchChunksAsync(ProviderConfig provider,
        IReadOnlyList<string> inputs, int expectedDimensions, CancellationToken cancellationToken) =>
        (await EmbedBatchAsync(provider, inputs, expectedDimensions, cancellationToken))
            .Select(value => (IReadOnlyList<float[]>)new[] { value }).ToArray();
}

internal sealed class ProviderPluginDescriptorCatalog
{
    private readonly ProviderAdapterCatalog _plugins;

    public ProviderPluginDescriptorCatalog(ProviderAdapterCatalog plugins) =>
        _plugins = plugins;

    internal ProviderPluginDescriptorCatalog(IEnumerable<IProviderPlugin> plugins)
        : this(new ProviderAdapterCatalog(plugins)) { }

    internal IReadOnlyList<ProviderPluginDescriptor> All =>
        _plugins.Descriptors;

    internal bool TryGet(string? type, out ProviderPluginDescriptor descriptor)
    {
        if (type is not null && _plugins.TryGetDescriptor(type, out descriptor!)) return true;
        descriptor = null!;
        return false;
    }

    internal ProviderPluginDescriptor Get(string type) =>
        TryGet(type, out var descriptor)
            ? descriptor
            : throw new UnsupportedProviderTypeException(type);

    internal static void ValidateDescriptor(ProviderPluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Type)
            || descriptor.Type != descriptor.Type.Trim()
            || descriptor.Type.Length > 100)
            throw new InvalidOperationException(
                "Provider plugin type must contain 1 to 100 trim-stable characters.");
        if (string.IsNullOrWhiteSpace(descriptor.DisplayName)
            || descriptor.DisplayName != descriptor.DisplayName.Trim()
            || descriptor.DisplayName.Length > 100)
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' display name must contain 1 to 100 trim-stable characters.");
        if ((descriptor.Capabilities & ~ProviderPluginDescriptor.KnownCapabilities) != 0)
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' advertised unknown capability flags.");
        if (descriptor.Supports(ProviderCapabilities.RequiredToolChoice)
            && !descriptor.Supports(ProviderCapabilities.Tools))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires Tools when RequiredToolChoice is advertised.");
        var toolExecutionModes = (descriptor.Supports(ProviderCapabilities.DeferredToolExecution) ? 1 : 0)
            + (descriptor.Supports(ProviderCapabilities.InlineToolExecution) ? 1 : 0);
        if (descriptor.Supports(ProviderCapabilities.Tools) != (toolExecutionModes == 1))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' must advertise exactly one tool execution mode when Tools is advertised.");
        if (descriptor.Supports(ProviderCapabilities.NativeContinuation)
            && !descriptor.Supports(ProviderCapabilities.InlineToolExecution))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires inline tool execution when NativeContinuation is advertised.");
        if (descriptor.Supports(ProviderCapabilities.ReasoningEffortSelection)
            && !descriptor.Supports(
                ProviderCapabilities.Chat | ProviderCapabilities.ModelCatalog))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires a model catalog and chat when reasoning-effort selection is advertised.");
        if (descriptor.Supports(ProviderCapabilities.InteractiveAuthentication)
            && !descriptor.Supports(ProviderCapabilities.Authentication))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires authentication status when interactive authentication is advertised.");
        if ((descriptor.Supports(ProviderCapabilities.Streaming)
             || descriptor.Supports(ProviderCapabilities.Tools)
             || descriptor.Supports(ProviderCapabilities.RunSteering))
            && !descriptor.Supports(ProviderCapabilities.Chat))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires Chat when Streaming, Tools, or RunSteering is advertised.");
        ProviderConfiguration.ValidateDescriptor(descriptor);
    }
}

// Status/selection probes in HTTP and channel commands share this policy.
// Execution/recovery boundaries have different contracts and remain separate.
internal static class ProviderCapabilityFailures
{
    internal static bool IsExpected(Exception exception, CancellationToken callerToken) =>
        exception is ProviderContextUnavailableException
            or ProviderUnavailableException
            or ProviderProtocolException
            or UnsupportedProviderCapabilityException
            or UnsupportedProviderTypeException
        || (exception is OperationCanceledException && !callerToken.IsCancellationRequested);
}
