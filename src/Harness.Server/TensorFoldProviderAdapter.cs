internal sealed class TensorFoldProviderAdapter(
    TensorFoldContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    ProviderCallRecorder? callRecorder = null) : OpenAiCompatibleProviderAdapter(
        contextService.Shared, statusProbe, chatTransport, callRecorder: callRecorder)
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.TensorFold, "TensorFold",
        Capabilities & ~ProviderCapabilities.Embeddings,
        ConfigurationFields.Where(field => field.Projection is not (ProviderConfigurationProjection.EmbeddingDimensions
            or ProviderConfigurationProjection.UseFor))
            .Select(field => field.Projection == ProviderConfigurationProjection.BaseUrl ? field with { HelpText = TensorFoldBaseUrlHelp } : field)
            .Append(ProviderRequestsAtOnce.TensorFoldField)
            .ToArray());

    public override ProviderPluginDescriptor Descriptor => PluginDescriptor;
    // TensorFold has its own native metadata/counting/budget/telemetry contracts.
    protected override bool IsVllm => false;
    protected override bool SupportsImages => true;
    protected override bool SupportsVideos => true;
    // Potential wire support is distinct from acceptance by the actual loaded
    // model. Every raw-audio item is admitted by the real multimodal counter
    // before generation; an explicit native capability false precludes it.
    protected override bool SupportsAudio => true;
    protected override string ThinkingTokenBudgetFieldName => "thinking_budget";
    protected override OpenAiChatTelemetryDialect TelemetryDialect => OpenAiChatTelemetryDialect.TensorFold;
    protected override OpenAiCompatibleRequestOptions CacheOptionsFor(HarnessPromptCaching promptCaching) =>
        Enum.IsDefined(promptCaching) ? new() : throw new ArgumentOutOfRangeException(nameof(promptCaching));
    // Every non-foreground lane (maintenance, private submissions, subagent turns)
    // yields to foreground requests on the server; replies stay exact on replay.
    protected override ValueTask<OpenAiCompatibleRequestOptions> RequestOptionsForAsync(
        ProviderConfig provider, HarnessPromptCaching promptCaching,
        HarnessProviderRequestLane requestLane, CancellationToken cancellationToken) =>
        ValueTask.FromResult(CacheOptionsFor(promptCaching) with
        {
            BackgroundPriority = requestLane switch
            {
                HarnessProviderRequestLane.ForegroundConversation => false,
                HarnessProviderRequestLane.BackgroundMaintenance => true,
                _ => throw new ArgumentOutOfRangeException(nameof(requestLane))
            }
        });

    public override Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.ListModelsAsync(provider, cancellationToken);
    public override Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.GetMetadataAsync(provider, cancellationToken);
    protected override Task<ProviderMetadata> ReadOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.GetOrchestrationMetadataAsync(provider, cancellationToken);
    public override Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
        ForgetMetadataOnFailureAsync(provider, contextService.CountPromptTokensAsync(provider, messages, toolChoice, tools, cancellationToken,
            servedContext: maximum => ObservedContextMaximum(provider, maximum)));
    public override Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools,
        HarnessPromptMeasurementOptions options, CancellationToken cancellationToken) =>
        ForgetMetadataOnFailureAsync(provider, contextService.CountPromptTokensAsync(provider, messages, toolChoice, tools, cancellationToken,
            options.ReasoningEffort, options.ThinkingTokenBudget, maximum => ObservedContextMaximum(provider, maximum)));
    public override Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) => contextService.CountPlainPromptTokensAsync(provider, messages, null, cancellationToken);
    public override Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessTextCompletionOptions options, CancellationToken cancellationToken) =>
        contextService.CountPlainPromptTokensAsync(provider, messages, options, cancellationToken);
    public override Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.ProbeRuntimeSystemMessageAsync(provider, cancellationToken);

    public override Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider,
        IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
        contextService.ProbeRuntimeSystemMessageAsync(provider, cancellationToken, tools);
}
