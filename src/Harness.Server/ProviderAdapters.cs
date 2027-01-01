using System.Text.Json;

internal interface IOpenAiCompatibleToolChat
{
    Task<HarnessTurnResult> CompleteChatAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken);
}

internal static class OpenAiCompatibleFailureBoundary
{
    internal static async Task<T> InvokeAsync<T>(
        Func<Task<T>> operation,
        string unavailableMessage,
        CancellationToken callerToken)
    {
        try
        {
            return await operation();
        }
        catch (Exception exception) when (
            exception is not IHarnessProviderStreamFailure
            && (exception is HttpRequestException or IOException or TimeoutException
                || exception is OperationCanceledException
                    && !callerToken.IsCancellationRequested))
        {
            throw new ProviderUnavailableException(ProviderHttp.ConfigurationFault(exception) is { } fault
                ? $"{unavailableMessage} {fault}" : unavailableMessage, exception);
        }
    }
}

internal sealed class OpenAiHttpProviderTurnExecutor(
    string providerType,
    IOpenAiCompatibleToolChat toolAware,
    bool supportsReasoningEffort = false,
    bool supportsImageToolResults = false,
    bool supportsVideoToolResults = false,
    bool supportsAudioToolResults = false,
    Func<ProviderConfig, CancellationToken, Task<ProviderThinkingProfile>>? resolveProfile = null,
    bool supportsAssistantContinuation = false,
    bool mediaMustBeAdvertised = false) : IProviderTurnExecutor
{
    public string ProviderType { get; } = providerType;
    public bool SupportsImageToolResults => supportsImageToolResults;
    public bool SupportsVideoToolResults => supportsVideoToolResults;
    public bool SupportsAudioToolResults => supportsAudioToolResults;
    public bool SupportsSamplingSeed => true;
    public bool SupportsAssistantContinuation => supportsAssistantContinuation;

    public async Task<HarnessProviderModelSupport> GetModelSupportAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (provider.Type != ProviderType) throw new ArgumentException("Provider type does not match this executor.", nameof(provider));
        if (resolveProfile is null) return new(supportsImageToolResults, supportsVideoToolResults, Audio: supportsAudioToolResults);
        var profile = await resolveProfile(provider, cancellationToken);
        // Backend transport admission is distinct from loaded-model capability.
        // Explicit native prohibitions preclude that live input; omitted audio facts
        // still require validation of the actual waveform before generation.
        return new(supportsImageToolResults && ProviderThinkingProfile.Admits(profile.SupportsImages, mediaMustBeAdvertised),
            supportsVideoToolResults && ProviderThinkingProfile.Admits(profile.SupportsVideos, mediaMustBeAdvertised),
            profile.ReasoningReplayField is null ? ProviderReasoningReplayPolicy.Unknown : profile.ReplayPolicy,
            Audio: supportsAudioToolResults && profile.SupportsAudio != false, ReasoningEfforts: profile.ToolChatSelections, DatesPrompt: profile.Date is not null);
    }

    public async Task<HarnessTurnResult> ExecuteTurnAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken)
    {
        ProviderTurnRequestContract.ValidateCore(provider, request, ProviderType, SupportsSamplingSeed);
        if (request.ContinuationId is not null)
            throw new InvalidOperationException(
                $"{ProviderType} does not support durable continuation IDs.");
        if (request.ReasoningEffort is not null && !supportsReasoningEffort)
            throw new InvalidOperationException(
                $"{ProviderType} does not advertise reasoning-effort selection.");
        if (request.ThinkingTokenBudget is < -1)
            throw new InvalidOperationException(
                $"{ProviderType} requires a thinking token budget of -1 or greater.");
        if (request.MaxCompletionTokens is not > 0)
            throw new InvalidOperationException(
                $"{ProviderType} requires caller-supplied positive completion-token admission.");
        if (request.ContinueFinalMessage && (!supportsAssistantContinuation
                || request.Messages.Count == 0 || request.Messages[^1] is not { Kind: HarnessMessageKind.Assistant, ToolCalls.Count: 0 } last
                || string.IsNullOrWhiteSpace(last.Content)))
            throw new InvalidOperationException(
                $"{ProviderType} continues only a final assistant reply, and only where it declares continuation.");

        return await toolAware.CompleteChatAsync(provider, request, cancellationToken);
    }
}

internal abstract class OpenAiCompatibleProviderAdapter(
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    OpenAiEmbeddingTransport? embeddingTransport = null,
    ProviderCallRecorder? callRecorder = null) : IProviderPlugin,
    IProviderChatCapability,
    IProviderHealthCapability, IProviderPromptMetricsCapability,
    IProviderTextCompletionCapability,
    IProviderStructuredOutputCapability,
    IProviderFunctionSubmissionCapability,
    IOpenAiCompatibleToolChat,
    IProviderModelCatalogCapability,
    IProviderStreamingChatCapability, IProviderRequiredToolChoiceCapability,
    IProviderDeferredToolExecutionCapability,
    IProviderPromptCachingCapability,
    IProviderReasoningEffortSelectionCapability,
    IProviderRuntimeSystemMessageCapability
{
    internal const ProviderCapabilities Capabilities =
        ProviderCapabilities.Chat | ProviderCapabilities.Streaming |
        ProviderCapabilities.Tools | ProviderCapabilities.DeferredToolExecution |
        ProviderCapabilities.RequiredToolChoice |
        ProviderCapabilities.ReasoningEffortSelection |
        ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion |
        ProviderCapabilities.Embeddings | ProviderCapabilities.ModelCatalog |
        ProviderCapabilities.Health | ProviderCapabilities.PromptCaching |
        ProviderCapabilities.StructuredOutput | ProviderCapabilities.FunctionSubmission;

    // llama.cpp and vLLM: Harness appends /v1/... itself, and ProviderConfiguration refuses a base that ends in /v1.
    internal const string BaseUrlHelp =
        "The server's address without /v1, for example http://192.168.1.50:8080. Harness adds /v1 and the route itself. Use http or https; put a user name, password or token under Authentication, never in the address, and leave out any query or fragment.";
    // TensorFold's routes split at /v1 (TensorFoldEndpoint), so it takes the address with or without it.
    internal const string TensorFoldBaseUrlHelp =
        "The server's address, with or without /v1: http://192.168.1.50:8888 and http://192.168.1.50:8888/v1 are the same server. Use http or https; put a user name, password or token under Authentication, never in the address, and leave out any query or fragment.";

    internal static readonly IReadOnlyList<ProviderConfigurationFieldDescriptor> ConfigurationFields =
    [
        new(
            "baseUrl", "Base URL", ProviderConfigurationFieldType.HttpUrl,
            Required: true,
            HelpText: BaseUrlHelp,
            MaximumLength: ProviderConfig.MaxBaseUrlLength,
            Projection: ProviderConfigurationProjection.BaseUrl),
        new(
            "embeddingDimensions", "Embedding dimensions",
            ProviderConfigurationFieldType.Integer,
            HelpText: "Optional exact vector dimensions when this provider is used for embeddings.",
            Minimum: 1,
            Maximum: HarnessProviderLimits.MaxEmbeddingDimensions,
            Projection: ProviderConfigurationProjection.EmbeddingDimensions),
        ProviderUsage.Field,
        new("thinkingKeyword", "Thinking control override", ProviderConfigurationFieldType.String,
            HelpText: "Optional provider-wide override, e.g. enable_thinking or thinking. Leave blank to use the capabilities the provider advertises (vLLM advertises no thinking control; llama.cpp advertises effort levels when its chat template has them). Applies to every model selected through this provider.", MaximumLength: 64),
        new("thinkingOnValue", "Thinking on value (JSON)", ProviderConfigurationFieldType.String,
            HelpText: "Required with an override. JSON scalar, e.g. true or \"high\". Used when thinking is explicitly enabled. Provider default omits explicit controls.", MaximumLength: 128),
        new("thinkingOffValue", "Thinking off value (JSON)", ProviderConfigurationFieldType.String,
            HelpText: "Required with an override. JSON scalar, e.g. false or \"none\". Used when hidden work requests thinking off.", MaximumLength: 128),
        new("thinkingTopLevel", "Send thinking override at request top level", ProviderConfigurationFieldType.Boolean,
            HelpText: "Otherwise sent in chat_template_kwargs. Top-level overrides are limited to recognized reasoning fields."),
        new(MediaLimits.OverrideField, "Media size limit (bytes)", ProviderConfigurationFieldType.Integer,
            HelpText: "Optional: the most this server accepts per image, video or audio file. Leave blank for the default of 25 MiB. At most 119 MiB, the most one request can carry. Changing it starts a new continuation.",
            Minimum: 1, Maximum: (int)MediaLimits.ModelCeilingBytes)
    ];

    private readonly ProviderMetadataCache _metadata = new();

    public abstract ProviderPluginDescriptor Descriptor { get; }
    public string ProviderType => Descriptor.Type;
    protected abstract bool IsVllm { get; }
    protected virtual string ThinkingTokenBudgetFieldName => IsVllm
        ? "thinking_token_budget"
        : "thinking_budget_tokens";
    protected virtual bool SupportsImages => IsVllm;
    protected virtual bool SupportsVideos => IsVllm;
    protected virtual bool SupportsAudio => IsVllm;
    // Whether images and video need the server's explicit statement rather than only the absence of a refusal.
    protected virtual bool MediaMustBeAdvertised => false;
    protected virtual OpenAiChatTelemetryDialect TelemetryDialect => IsVllm
        ? OpenAiChatTelemetryDialect.Vllm : OpenAiChatTelemetryDialect.LlamaCpp;
    protected abstract OpenAiCompatibleRequestOptions CacheOptionsFor(
        HarnessPromptCaching promptCaching);
    protected virtual ValueTask<OpenAiCompatibleRequestOptions> RequestOptionsForAsync(
        ProviderConfig provider,
        HarnessPromptCaching promptCaching,
        HarnessProviderRequestLane requestLane,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(requestLane))
            throw new ArgumentOutOfRangeException(nameof(requestLane));
        return ValueTask.FromResult(CacheOptionsFor(promptCaching));
    }
    public IProviderTurnExecutor TurnExecutor =>
        new OpenAiHttpProviderTurnExecutor(ProviderType, this, supportsReasoningEffort: true,
            supportsImageToolResults: SupportsImages, supportsVideoToolResults: SupportsVideos, supportsAudioToolResults: SupportsAudio,
            resolveProfile: contextService.ResolveRunThinkingProfileAsync,
            // vLLM documents continue_final_message. llama.cpp refuses an assistant prefill while thinking is enabled,
            // and TensorFold declares no continuation, so their interrupted turns are regenerated (docs/providers.md).
            supportsAssistantContinuation: IsVllm, mediaMustBeAdvertised: MediaMustBeAdvertised);

    public async Task<HarnessProviderModelSupport> GetModelSupportAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (provider.Type != ProviderType) throw new ArgumentException("Provider type does not match this adapter.", nameof(provider));
        var profile = await contextService.ResolveThinkingProfileAsync(provider, cancellationToken);
        return new(SupportsImages && ProviderThinkingProfile.Admits(profile.SupportsImages, MediaMustBeAdvertised),
            SupportsVideos && ProviderThinkingProfile.Admits(profile.SupportsVideos, MediaMustBeAdvertised),
            profile.ReasoningReplayField is null ? ProviderReasoningReplayPolicy.Unknown : profile.ReplayPolicy,
            Audio: SupportsAudio && profile.SupportsAudio != false, ReasoningEfforts: profile.ToolChatSelections, DatesPrompt: profile.Date is not null);
    }

    public async Task<ProviderHealthStatus> GetHealthAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        return await statusProbe.GetStatusAsync(provider, cancellationToken);
    }

    public virtual async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        async () =>
        {
            var models = await contextService.ListModelsAsync(
                provider, cancellationToken, Descriptor.DisplayName);
            // A provider for embeddings or reranking only runs no chat template: its thinking controls are not probed,
            // and its models name no reasoning efforts.
            if (!ProviderUsage.ServesConversations(provider.UseFor))
                return (IReadOnlyList<ProviderModel>)models.Select(model => new ProviderModel(model.Id, model.ContextMaximum)).ToArray();
            // Resolve only the selected model (or a sole initial model). Routers
            // keep their complete catalog without probing every served template.
            var selected = models.FirstOrDefault(model => model.Id == provider.Model)
                ?? (models.Count == 1 ? models[0] : null);
            var profile = selected is null ? ProviderThinkingProfile.Unknown
                : await contextService.ResolveThinkingProfileAsync(provider with { Model = selected.Id }, cancellationToken);
            return (IReadOnlyList<ProviderModel>)models.Select(model => new ProviderModel(
                model.Id, model.ContextMaximum,
                SupportedReasoningEfforts: model.Id == selected?.Id ? profile.ToolChatSelections : null,
                ReasoningEffortAliases: model.Id == selected?.Id ? profile.ToolChatReasoningEffortAliases : null)).ToArray();
        },
        $"{Descriptor.DisplayName} model catalog is unavailable.", cancellationToken);

    public async Task<float[]> EmbedAsync(
        ProviderConfig provider,
        string input,
        int expectedDimensions,
        CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => (embeddingTransport ?? throw new UnsupportedProviderCapabilityException(ProviderType, "Embeddings")).EmbedAsync(
            provider, input, expectedDimensions, cancellationToken),
        $"{Descriptor.DisplayName} embeddings are unavailable.", cancellationToken);

    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        ProviderConfig provider,
        IReadOnlyList<string> inputs,
        int expectedDimensions,
        CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => (embeddingTransport ?? throw new UnsupportedProviderCapabilityException(ProviderType, "Embeddings")).EmbedBatchAsync(
            provider, inputs, expectedDimensions, cancellationToken),
        $"{Descriptor.DisplayName} embeddings are unavailable.", cancellationToken);

    public int GetDimensions(ProviderConfig provider) =>
        provider.EmbeddingDimensions
        ?? throw new InvalidOperationException(
            $"Provider '{provider.Name}' does not configure embedding dimensions.");

    public async Task<IReadOnlyList<float[]>> EmbedChunksAsync(ProviderConfig provider, string input,
        int expectedDimensions, CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => (embeddingTransport ?? throw new UnsupportedProviderCapabilityException(ProviderType, "Embeddings"))
            .EmbedChunksAsync(provider, input, expectedDimensions, cancellationToken),
        $"{Descriptor.DisplayName} embeddings are unavailable.", cancellationToken);

    public async Task<IReadOnlyList<IReadOnlyList<float[]>>> EmbedBatchChunksAsync(ProviderConfig provider,
        IReadOnlyList<string> inputs, int expectedDimensions, CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => (embeddingTransport ?? throw new UnsupportedProviderCapabilityException(ProviderType, "Embeddings"))
            .EmbedBatchChunksAsync(provider, inputs, expectedDimensions, cancellationToken),
        $"{Descriptor.DisplayName} embeddings are unavailable.", cancellationToken);

    public virtual async Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => IsVllm
            ? contextService.GetVllmMetadataAsync(provider, cancellationToken)
            : contextService.GetMetadataAsync(provider, cancellationToken),
        $"{Descriptor.DisplayName} context metadata is unavailable.", cancellationToken);

    // Read before every count of a run, so it is kept for a short time (ProviderMetadataCache).
    public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        _metadata.GetAsync(provider, ReadOrchestrationMetadataAsync, cancellationToken);

    // A provider that failed a call may come back with another model or window: its next admission reads the metadata again.
    private protected async Task<T> ForgetMetadataOnFailureAsync<T>(ProviderConfig provider, Task<T> call)
    {
        try { return await call; }
        catch
        {
            _metadata.Forget(provider);
            throw;
        }
    }

    private protected void ObservedContextMaximum(ProviderConfig provider, int contextMaximum) => _metadata.Observed(provider, contextMaximum);

    protected virtual async Task<ProviderMetadata> ReadOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => IsVllm
            ? contextService.GetVllmOrchestrationMetadataAsync(provider, cancellationToken)
            : contextService.GetLlamaOrchestrationMetadataAsync(provider, cancellationToken),
        $"{Descriptor.DisplayName} context metadata is unavailable.", cancellationToken);

    public Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        CancellationToken cancellationToken) =>
        CountPromptTokensAsync(provider, messages, toolChoice, HarnessToolCatalog.All, cancellationToken);

    public virtual async Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        IReadOnlyList<HarnessToolDefinition> tools,
        CancellationToken cancellationToken) => await ForgetMetadataOnFailureAsync(provider, OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => IsVllm
            ? contextService.CountVllmPromptTokensAsync(
                provider, messages, ToolChoiceWireValue(toolChoice), cancellationToken, tools)
            : contextService.CountPromptTokensAsync(
                provider, messages, ToolChoiceWireValue(toolChoice), cancellationToken, tools),
        $"{Descriptor.DisplayName} prompt counting is unavailable.", cancellationToken));

    public virtual async Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        IReadOnlyList<HarnessToolDefinition> tools,
        HarnessPromptMeasurementOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ThinkingTokenBudget is < -1) throw new ArgumentOutOfRangeException(nameof(options));
        // llama/vLLM budgets constrain decoding, not template rendering.
        return await ForgetMetadataOnFailureAsync(provider, OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => IsVllm
                ? contextService.CountVllmPromptTokensAsync(
                    provider, messages, ToolChoiceWireValue(toolChoice), cancellationToken,
                    tools, options.ReasoningEffort)
                : contextService.CountPromptTokensAsync(
                    provider, messages, ToolChoiceWireValue(toolChoice), cancellationToken,
                    tools, options.ReasoningEffort),
            $"{Descriptor.DisplayName} prompt counting is unavailable.", cancellationToken));
    }

    public virtual async Task<bool> ProbeRuntimeSystemMessageAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) =>
        await contextService.ProbeRuntimeSystemMessageAsync(
            provider, IsVllm, Descriptor.DisplayName, cancellationToken);

    public virtual Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider,
        IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
        contextService.ProbeRuntimeSystemMessageAsync(
            provider, IsVllm, Descriptor.DisplayName, cancellationToken, tools);

    public Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) =>
        CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, cancellationToken);

    public virtual async Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) => await OpenAiCompatibleFailureBoundary.InvokeAsync(
        () => IsVllm
            ? contextService.CountPlainVllmPromptTokensAsync(
                provider, messages, cancellationToken)
            : contextService.CountPlainPromptTokensAsync(
                provider, messages, cancellationToken),
        $"{Descriptor.DisplayName} prompt counting is unavailable.", cancellationToken);

    public virtual async Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessTextCompletionOptions options,
        CancellationToken cancellationToken)
    {
        ProviderCompletionOptionsContract.ValidateMeasurement(options);
        // Decoder/scheduling controls do not affect ordinary HF preparation.
        // vLLM schema/function counts additionally require a verified renderer.
        return await OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => IsVllm
                ? contextService.CountPlainVllmPromptTokensAsync(
                    provider, messages, cancellationToken, options.EnableThinking, options.Function, options.JsonSchema)
                : contextService.CountPlainPromptTokensAsync(
                    provider, messages, cancellationToken, options.EnableThinking, options.Function, options.JsonSchema),
            $"{Descriptor.DisplayName} prompt counting is unavailable.", cancellationToken);
    }

    // No attribution: usage statistics report this call as uncounted (every production caller uses the options overload).
    public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        HarnessPromptCaching promptCaching,
        CancellationToken cancellationToken) =>
        CompleteNonStreamingAsync(provider, messages, maxCompletionTokens, temperature, maxResponseBytes, promptCaching,
            new HarnessTextCompletionOptions(EnableThinking: null), cancellationToken);

    public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        HarnessPromptCaching promptCaching,
        HarnessTextCompletionOptions options,
        CancellationToken cancellationToken)
    {
        ProviderCompletionOptionsContract.ValidateMeasurement(options);
        var requestOptions = await RequestOptionsForAsync(
            provider, promptCaching, options.RequestLane, cancellationToken);
        return await RecordedAsync(provider, options.Attribution, "completion",
            () => OpenAiCompatibleFailureBoundary.InvokeAsync(
                () => chatTransport.CompleteNonStreamingAsync(
                provider, Descriptor.DisplayName, messages, maxCompletionTokens, temperature,
                maxResponseBytes, cancellationToken, requestOptions,
                enableThinking: options.EnableThinking,
                jsonSchema: options.JsonSchema, function: options.Function,
                thinkingTokenBudget: options.ThinkingTokenBudget,
                thinkingTokenBudgetFieldName: ThinkingTokenBudgetFieldName,
                telemetryDialect: TelemetryDialect),
                $"{Descriptor.DisplayName} completion is unavailable.", cancellationToken),
            completion => (ProviderCallTokens.From(completion.Usage), completion.ProviderMetrics), cancellationToken);
    }

    private Task<T> RecordedAsync<T>(ProviderConfig provider, ProviderCallAttribution? attribution, string operation,
        Func<Task<T>> call, Func<T, (ProviderCallTokens?, HarnessProviderMetrics?)> read, CancellationToken cancellationToken,
        Action<Task>? beside = null) =>
        ForgetMetadataOnFailureAsync(provider,
            callRecorder is null ? call() : callRecorder.ObserveAsync(provider, attribution, operation, call, read, cancellationToken, beside: beside));

    public async Task<HarnessTurnResult> CompleteChatAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken)
    {
        var requestOptions = await RequestOptionsForAsync(
            provider, request.PromptCaching, request.RequestLane, cancellationToken);
        requestOptions = requestOptions with { Seed = request.SamplingSeed };
        return await RecordedAsync(provider, request.Attribution, "chat", () => OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => chatTransport.CompleteStreamingWithToolsAsync(
                provider,
                Descriptor.DisplayName,
                request.Messages,
                request.MaxCompletionTokens!.Value,
                ToolChoiceWireValue(request.ToolChoice),
                request.Tools ?? [],
                request.ContentDeltaCallback ?? (_ => ValueTask.CompletedTask),
                request.ReasoningDeltaCallback ?? (_ => ValueTask.CompletedTask),
                request.ToolCallStartedCallback ?? (_ => ValueTask.CompletedTask),
                request.ResponseProgress ?? (_ => { }),
                cancellationToken,
                TelemetryDialect,
                request.ProviderProgressCallback,
                requestOptions,
                request.ThinkingTokenBudget,
                ThinkingTokenBudgetFieldName,
                request.ReasoningEffort,
                request.ContinueFinalMessage,
                request.ToolCallDeltaCallback),
            $"{Descriptor.DisplayName} chat is unavailable.", cancellationToken),
            turn => (ProviderCallTokens.From(turn.Usage), turn.ProviderMetrics), cancellationToken, request.StatisticsWrite);
    }

    private static string ToolChoiceWireValue(HarnessToolChoice choice) => choice switch
    {
        HarnessToolChoice.Auto => "auto",
        HarnessToolChoice.Required => "required",
        _ => throw new ArgumentOutOfRangeException(nameof(choice))
    };
}

/// <summary>
/// llama.cpp's server: chat and embeddings, and reranking for a server started with <c>--reranking</c>
/// (docs/providers.md#reranking), which a provider selects with Use for Reranking and which then serves nothing else.
/// </summary>
internal sealed class LlamaCppProviderAdapter(
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    OpenAiEmbeddingTransport embeddingTransport,
    LlamaCppRerankTransport rerankTransport,
    LlamaCppRequestSlotResolver? requestSlotResolver = null,
    ProviderCallRecorder? callRecorder = null) : OpenAiCompatibleProviderAdapter(
        contextService, statusProbe, chatTransport, embeddingTransport, callRecorder), IProviderEmbeddingCapability,
    IProviderRerankingCapability
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.LlamaCpp,
        "llama.cpp",
        OpenAiCompatibleProviderAdapter.Capabilities | ProviderCapabilities.Reranking,
        [.. OpenAiCompatibleProviderAdapter.ConfigurationFields.Select(field =>
                field.Projection == ProviderConfigurationProjection.UseFor ? ProviderUsage.RerankingField : field),
            .. EmbeddingTaskFormats.Fields, ProviderRequestsAtOnce.LlamaCppField]);

    public override ProviderPluginDescriptor Descriptor => PluginDescriptor;

    public Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query, IReadOnlyList<string> documents,
        CancellationToken cancellationToken) =>
        OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => rerankTransport.RerankAsync(provider, query, documents, cancellationToken),
            "Reranking provider is unavailable.", cancellationToken);
    protected override bool IsVllm => false;
    protected override bool SupportsImages => true;
    protected override bool SupportsVideos => true;
    protected override bool MediaMustBeAdvertised => true;
    protected override OpenAiCompatibleRequestOptions CacheOptionsFor(
        HarnessPromptCaching promptCaching) => promptCaching switch
        {
            HarnessPromptCaching.PreferReuse => new(CachePrompt: true),
            HarnessPromptCaching.NoReuse => new(CachePrompt: false),
            _ => throw new ArgumentOutOfRangeException(nameof(promptCaching))
        };

    protected override async ValueTask<OpenAiCompatibleRequestOptions> RequestOptionsForAsync(
        ProviderConfig provider,
        HarnessPromptCaching promptCaching,
        HarnessProviderRequestLane requestLane,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(requestLane))
            throw new ArgumentOutOfRangeException(nameof(requestLane));
        var cache = CacheOptionsFor(promptCaching);
        var slot = requestSlotResolver is null
            ? null
            : await requestSlotResolver.ResolveSlotAsync(provider, requestLane, cancellationToken);
        return cache with { SlotId = slot };
    }
}

internal sealed class VllmProviderAdapter(
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    OpenAiEmbeddingTransport embeddingTransport,
    ProviderCallRecorder? callRecorder = null) : OpenAiCompatibleProviderAdapter(
        contextService, statusProbe, chatTransport, embeddingTransport, callRecorder), IProviderEmbeddingCapability
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.Vllm,
        "vLLM",
        OpenAiCompatibleProviderAdapter.Capabilities,
        [.. OpenAiCompatibleProviderAdapter.ConfigurationFields, .. EmbeddingTaskFormats.Fields,
            new("vllmRenderer", "vLLM prompt preparation", ProviderConfigurationFieldType.String,
                HelpText: "Optional verified serving contract for every selected model: hf requires an HF renderer/parser that adds no output-format or forced-choice prompt inputs. kimi_k3 records native preparation; forced/schema exact counts remain unavailable. Leave blank when unverified.", MaximumLength: 32),
            ProviderRequestsAtOnce.VllmField]);

    public override ProviderPluginDescriptor Descriptor => PluginDescriptor;
    protected override bool IsVllm => true;
    protected override OpenAiCompatibleRequestOptions CacheOptionsFor(
        HarnessPromptCaching promptCaching) => promptCaching switch
        {
            // vLLM's automatic prefix cache is an engine setting and has no enable/disable
            // field in its OpenAI-compatible request. Do not send llama.cpp extensions.
            HarnessPromptCaching.PreferReuse => new(),
            HarnessPromptCaching.NoReuse => new(),
            _ => throw new ArgumentOutOfRangeException(nameof(promptCaching))
        };
}

internal sealed class ProviderAdapterCatalog
{
    private readonly Dictionary<string, IProviderPlugin> _plugins;
    private readonly Dictionary<string, ProviderPluginDescriptor> _descriptors;

    internal ProviderAdapterCatalog(IEnumerable<IProviderPlugin> plugins)
    {
        _plugins = new Dictionary<string, IProviderPlugin>(StringComparer.Ordinal);
        _descriptors = new Dictionary<string, ProviderPluginDescriptor>(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            var descriptor = plugin.Descriptor
                ?? throw new InvalidOperationException("Provider plugin returned no descriptor.");
            var configurationFields = descriptor.ConfigurationFields
                ?? throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' returned no configuration schema.");
            descriptor = descriptor with
            {
                ConfigurationFields = Array.AsReadOnly(configurationFields.ToArray())
            };
            ValidatePlugin(plugin, descriptor);
            if (!_plugins.TryAdd(descriptor.Type, plugin))
                throw new InvalidOperationException(
                    $"Provider plugin type '{descriptor.Type}' was registered more than once.");
            _descriptors.Add(descriptor.Type, descriptor);
        }
        if (_plugins.Count == 0)
            throw new InvalidOperationException("At least one provider plugin must be registered.");
    }

    internal IReadOnlyList<IProviderPlugin> All =>
        _plugins.OrderBy(item => item.Key).Select(item => item.Value).ToArray();

    internal IReadOnlyList<ProviderPluginDescriptor> Descriptors =>
        Array.AsReadOnly(_descriptors.Values
            .OrderBy(descriptor => descriptor.Type).ToArray());

    internal bool TryGetDescriptor(string providerType, out ProviderPluginDescriptor descriptor) =>
        _descriptors.TryGetValue(providerType, out descriptor!);

    internal ProviderPluginDescriptor GetDescriptor(string providerType) =>
        _descriptors.TryGetValue(providerType, out var descriptor)
            ? descriptor
            : throw new UnsupportedProviderTypeException(providerType);

    internal IProviderPlugin ResolvePlugin(string providerType)
    {
        if (!_plugins.TryGetValue(providerType, out var plugin))
            throw new UnsupportedProviderTypeException(providerType);
        return plugin;
    }

    internal TCapability ResolveCapability<TCapability>(string providerType)
        where TCapability : class
    {
        var plugin = ResolvePlugin(providerType);
        if (plugin is TCapability capability)
            return capability;
        throw new UnsupportedProviderCapabilityException(providerType, typeof(TCapability).Name);
    }

    internal bool TryResolveCapability<TCapability>(string providerType, out TCapability? capability)
        where TCapability : class
    {
        capability = _plugins.TryGetValue(providerType, out var plugin)
            ? plugin as TCapability
            : null;
        return capability is not null;
    }

    internal async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) =>
        ProviderModelCatalogContract.Normalize(await ResolveCapability<IProviderModelCatalogCapability>(
            provider.Type).ListModelsAsync(provider, cancellationToken));

    private static void ValidatePlugin(IProviderPlugin plugin, ProviderPluginDescriptor descriptor)
    {
        ProviderPluginDescriptorCatalog.ValidateDescriptor(descriptor);
        ValidateCapability<IProviderChatCapability>(plugin, descriptor, ProviderCapabilities.Chat);
        ValidateCapability<IProviderHealthCapability>(plugin, descriptor, ProviderCapabilities.Health);
        ValidateCapability<IProviderPromptMetricsCapability>(plugin, descriptor, ProviderCapabilities.PromptMetrics);
        ValidateCapability<IProviderTextCompletionCapability>(plugin, descriptor, ProviderCapabilities.TextCompletion);
        ValidateCapability<IProviderStructuredOutputCapability>(plugin, descriptor, ProviderCapabilities.StructuredOutput);
        ValidateCapability<IProviderFunctionSubmissionCapability>(plugin, descriptor, ProviderCapabilities.FunctionSubmission);
        ValidateCapability<IProviderEmbeddingCapability>(plugin, descriptor, ProviderCapabilities.Embeddings);
        ValidateCapability<IProviderModelCatalogCapability>(plugin, descriptor, ProviderCapabilities.ModelCatalog);
        ValidateCapability<IProviderStreamingChatCapability>(plugin, descriptor, ProviderCapabilities.Streaming);
        ValidateCapability<IProviderRequiredToolChoiceCapability>(plugin, descriptor, ProviderCapabilities.RequiredToolChoice);
        ValidateCapability<IProviderReasoningEffortSelectionCapability>(
            plugin, descriptor, ProviderCapabilities.ReasoningEffortSelection);
        ValidateCapability<IProviderNativeContinuationCapability>(plugin, descriptor, ProviderCapabilities.NativeContinuation);
        ValidateCapability<IProviderDeferredToolExecutionCapability>(plugin, descriptor, ProviderCapabilities.DeferredToolExecution);
        ValidateCapability<IProviderInlineToolExecutionCapability>(plugin, descriptor, ProviderCapabilities.InlineToolExecution);
        ValidateCapability<IProviderPromptCachingCapability>(plugin, descriptor, ProviderCapabilities.PromptCaching);
        ValidateCapability<IProviderRunSteeringCapability>(
            plugin, descriptor, ProviderCapabilities.RunSteering);
        ValidateCapability<IProviderAuthenticationCapability>(plugin, descriptor, ProviderCapabilities.Authentication);
        ValidateCapability<IProviderInteractiveAuthenticationCapability>(
            plugin, descriptor, ProviderCapabilities.InteractiveAuthentication);
        ValidateCapability<IProviderSpeechToTextCapability>(
            plugin, descriptor, ProviderCapabilities.SpeechToText);
        ValidateCapability<IProviderTextToSpeechCapability>(
            plugin, descriptor, ProviderCapabilities.TextToSpeech);
        ValidateCapability<IProviderImageGenerationCapability>(
            plugin, descriptor, ProviderCapabilities.ImageGeneration);
        ValidateCapability<IProviderRerankingCapability>(plugin, descriptor, ProviderCapabilities.Reranking);
        // One capability serves both audio purposes; the flags say which kinds the type makes.
        if (plugin is IProviderAudioGenerationCapability
            != (descriptor.Supports(ProviderCapabilities.MusicGeneration) || descriptor.Supports(ProviderCapabilities.SoundEffectGeneration)))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' must implement audio generation exactly when it advertises music or sound-effect generation.");

        if (plugin is IProviderChatCapability chat)
        {
            if (!string.Equals(chat.TurnExecutor.ProviderType, descriptor.Type, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' returned a turn executor for " +
                    $"'{chat.TurnExecutor.ProviderType}'.");
        }
    }

    private static void ValidateCapability<TCapability>(
        IProviderPlugin plugin,
        ProviderPluginDescriptor descriptor,
        ProviderCapabilities flag)
    {
        var advertised = descriptor.Supports(flag);
        var implemented = plugin is TCapability;
        if (advertised != implemented)
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' capability '{flag}' is " +
                $"advertised={advertised} but implemented={implemented}.");
    }

}

internal sealed class UnsupportedProviderTypeException(string providerType)
    : InvalidOperationException($"Provider type '{providerType}' is not supported.");

internal sealed class UnsupportedProviderCapabilityException(string providerType, string capability)
    : InvalidOperationException($"Provider type '{providerType}' does not support capability '{capability}'.")
{
    internal string Capability { get; } = capability;
}
