internal sealed class TensorFoldProviderAdapter(
    TensorFoldContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport) : OpenAiCompatibleProviderAdapter(
        contextService.Shared, statusProbe, chatTransport)
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.TensorFold, "TensorFold",
        Capabilities & ~ProviderCapabilities.Embeddings,
        ConfigurationFields.Where(field => field.Projection != ProviderConfigurationProjection.EmbeddingDimensions).ToArray());

    public override ProviderPluginDescriptor Descriptor => PluginDescriptor;
    // TensorFold has its own native metadata/counting/budget/telemetry contracts.
    protected override bool IsVllm => false;
    protected override bool SupportsImages => true;
    protected override bool SupportsVideos => true;
    protected override string ThinkingTokenBudgetFieldName => "thinking_budget";
    protected override OpenAiChatTelemetryDialect TelemetryDialect => OpenAiChatTelemetryDialect.TensorFold;
    protected override OpenAiCompatibleRequestOptions CacheOptionsFor(HarnessPromptCaching promptCaching) =>
        Enum.IsDefined(promptCaching) ? new() : throw new ArgumentOutOfRangeException(nameof(promptCaching));

    public override Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.ListModelsAsync(provider, cancellationToken);
    public override Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.GetMetadataAsync(provider, cancellationToken);
    public override Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.GetOrchestrationMetadataAsync(provider, cancellationToken);
    public override Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
        contextService.CountPromptTokensAsync(provider, messages, toolChoice, tools, cancellationToken);
    public override Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools,
        HarnessPromptMeasurementOptions options, CancellationToken cancellationToken) =>
        contextService.CountPromptTokensAsync(provider, messages, toolChoice, tools, cancellationToken, options.ReasoningEffort, options.ThinkingTokenBudget);
    public override Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) => contextService.CountPlainPromptTokensAsync(provider, messages, null, cancellationToken);
    public override Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessTextCompletionOptions options, CancellationToken cancellationToken) =>
        contextService.CountPlainPromptTokensAsync(provider, messages, options, cancellationToken);
    public override Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.ProbeRuntimeSystemMessageAsync(provider, cancellationToken);
}
