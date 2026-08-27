using System.Text.Json;

internal abstract class OpenAiCompatibleProviderAdapter(
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    OpenAiEmbeddingTransport? embeddingTransport = null) : IProviderPlugin,
    IProviderChatCapability,
    IProviderHealthCapability, IProviderCompactionCapability,
    IProviderToolAwareChatCapability,
    IProviderModelCatalogCapability, IProviderEmbeddingCapability,
    IProviderStreamingChatCapability, IProviderRequiredToolChoiceCapability,
    IProviderDeferredToolExecutionCapability
{
    public abstract ProviderPluginDescriptor Descriptor { get; }
    public string ProviderType => Descriptor.Type;
    protected abstract bool IsVllm { get; }
    public IProviderTurnExecutor TurnExecutor => new OpenAiHttpProviderTurnExecutor(this);

    public async Task<(string Status, ProviderMetadata Metadata)> GetHealthAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var statusTask = statusProbe.GetStatusAsync(provider, cancellationToken);
        var metadataTask = GetMetadataAsync(provider, cancellationToken);
        await Task.WhenAll(statusTask, metadataTask);
        return (await statusTask, await metadataTask);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) =>
        (await contextService.ListModelsAsync(provider, cancellationToken))
            .Select(model => new ProviderModel(model.Id, model.ContextMaximum)).ToArray();

    public Task<float[]> EmbedAsync(
        ProviderConfig provider,
        string input,
        int expectedDimensions,
        CancellationToken cancellationToken) =>
        (embeddingTransport ?? throw new UnsupportedProviderCapabilityException(
            provider.Type, nameof(IProviderEmbeddingCapability)))
        .EmbedAsync(provider, input, expectedDimensions, cancellationToken);

    public Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) =>
        IsVllm
            ? contextService.GetVllmMetadataAsync(provider, cancellationToken)
            : contextService.GetMetadataAsync(provider, cancellationToken);

    public async Task<ProviderMetadata> GetOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        if (await statusProbe.GetStatusAsync(provider, cancellationToken) != "reachable")
            return new(
                new ProviderContextCapability("unavailable", null),
                new ProviderCompatibility(
                    "unavailable", $"{Descriptor.DisplayName} was unavailable."));
        var metadata = await GetMetadataAsync(provider, cancellationToken);
        if (!IsVllm
            && !await contextService.HasLlamaCppCompletionCapabilityAsync(
                provider, cancellationToken))
            return metadata with
            {
                Compatibility = new ProviderCompatibility(
                    "incompatible", "The configured llama.cpp model does not advertise completion capability.")
            };
        return metadata;
    }

    public Task<ProviderAdmission> GetAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        string toolChoice,
        CancellationToken cancellationToken) =>
        IsVllm
            ? contextService.GetVllmAdmissionAsync(
                provider, messages, toolChoice, cancellationToken)
            : contextService.GetAdmissionAsync(
                provider, messages, toolChoice, cancellationToken);

    public Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice,
        CancellationToken cancellationToken) =>
        IsVllm
            ? contextService.CountVllmPromptTokensAsync(
                provider, messages, toolChoice.ToWireValue(), cancellationToken)
            : contextService.CountPromptTokensAsync(
                provider, messages, toolChoice.ToWireValue(), cancellationToken);

    public Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) =>
        CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, cancellationToken);

    public Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) =>
        IsVllm
            ? contextService.CountPlainVllmPromptTokensAsync(
                provider, messages, cancellationToken)
            : contextService.CountPlainPromptTokensAsync(
                provider, messages, cancellationToken);

    public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken) =>
        chatTransport.CompleteNonStreamingAsync(
            provider, messages, maxCompletionTokens, temperature, maxResponseBytes, cancellationToken);

    public Task<HarnessTurnResult> CompleteChatAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        string toolChoice,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        Action<int> onResponseBytes,
        CancellationToken cancellationToken) =>
        chatTransport.CompleteStreamingAsync(
            provider,
            messages,
            maxCompletionTokens,
            toolChoice,
            onContentDelta,
            onReasoningDelta,
            onResponseBytes,
            cancellationToken);

    public Task<HarnessTurnResult> CompleteChatAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken) =>
        chatTransport.CompleteStreamingWithToolsAsync(
            provider,
            request.Messages,
            request.MaxCompletionTokens!.Value,
            request.ToolChoice.ToWireValue(),
            request.Tools ?? [],
            request.ContentDeltaCallback ?? (_ => ValueTask.CompletedTask),
            request.ReasoningDeltaCallback ?? (_ => ValueTask.CompletedTask),
            request.ResponseProgress ?? (_ => { }),
            cancellationToken);
}

internal sealed class LlamaCppProviderAdapter(
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    OpenAiEmbeddingTransport? embeddingTransport = null) : OpenAiCompatibleProviderAdapter(
        contextService, statusProbe, chatTransport, embeddingTransport)
{
    public override ProviderPluginDescriptor Descriptor => ProviderPluginDescriptors.LlamaCpp;
    protected override bool IsVllm => false;
}

internal sealed class VllmProviderAdapter(
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport,
    OpenAiEmbeddingTransport? embeddingTransport = null) : OpenAiCompatibleProviderAdapter(
        contextService, statusProbe, chatTransport, embeddingTransport)
{
    public override ProviderPluginDescriptor Descriptor => ProviderPluginDescriptors.Vllm;
    protected override bool IsVllm => true;
}

internal sealed class ProviderAdapterCatalog
{
    private readonly Dictionary<string, IProviderPlugin> _plugins;

    public ProviderAdapterCatalog(
        LlamaCppProviderAdapter llamaCpp,
        VllmProviderAdapter vllm,
        CodexProviderAdapter? codex = null)
        : this(codex is null
            ? [llamaCpp, vllm]
            : [llamaCpp, vllm, codex])
    {
    }

    internal ProviderAdapterCatalog(
        IEnumerable<IProviderPlugin> plugins,
        ProviderPluginDescriptorCatalog? descriptors = null)
    {
        _plugins = new Dictionary<string, IProviderPlugin>(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            if (!_plugins.TryAdd(plugin.Descriptor.Type, plugin))
                throw new InvalidOperationException(
                    $"Provider plugin type '{plugin.Descriptor.Type}' was registered more than once.");
            ValidatePlugin(plugin);
        }
        if (_plugins.Count == 0)
            throw new InvalidOperationException("At least one provider plugin must be registered.");
        if (descriptors is not null)
        {
            var registered = _plugins.Values.Select(plugin => plugin.Descriptor)
                .OrderBy(descriptor => descriptor.Type).ToArray();
            if (!registered.SequenceEqual(descriptors.All))
                throw new InvalidOperationException(
                    "Provider plugin runtime and descriptor registrations do not match.");
        }
    }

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

    private static void ValidatePlugin(IProviderPlugin plugin)
    {
        var descriptor = plugin.Descriptor;
        ProviderPluginDescriptorCatalog.ValidateDescriptor(descriptor);
        ValidateCapability<IProviderChatCapability>(plugin, ProviderCapabilities.Chat);
        ValidateCapability<IProviderHealthCapability>(plugin, ProviderCapabilities.Health);
        ValidateCapability<IProviderPromptMetricsCapability>(plugin, ProviderCapabilities.PromptMetrics);
        ValidateCapability<IProviderTextCompletionCapability>(plugin, ProviderCapabilities.TextCompletion);
        ValidateCapability<IProviderEmbeddingCapability>(plugin, ProviderCapabilities.Embeddings);
        ValidateCapability<IProviderModelCatalogCapability>(plugin, ProviderCapabilities.ModelCatalog);
        ValidateCapability<IProviderStreamingChatCapability>(plugin, ProviderCapabilities.Streaming);
        ValidateCapability<IProviderRequiredToolChoiceCapability>(plugin, ProviderCapabilities.RequiredToolChoice);
        ValidateCapability<IProviderReasoningCapability>(plugin, ProviderCapabilities.Reasoning);
        ValidateCapability<IProviderNativeContinuationCapability>(plugin, ProviderCapabilities.NativeContinuation);
        ValidateCapability<IProviderDeferredToolExecutionCapability>(plugin, ProviderCapabilities.DeferredToolExecution);
        ValidateCapability<IProviderInlineToolExecutionCapability>(plugin, ProviderCapabilities.InlineToolExecution);
        ValidateCapability<IProviderAuthenticationCapability>(plugin, ProviderCapabilities.Authentication);
        ValidateCapability<IProviderInteractiveAuthenticationCapability>(
            plugin, ProviderCapabilities.InteractiveAuthentication);

        if (plugin is IProviderDeferredToolExecutionCapability
            && plugin is not IProviderToolAwareChatCapability)
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' advertises deferred tools without a deferred tool contract.");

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
        ProviderCapabilities flag)
    {
        var advertised = plugin.Descriptor.Supports(flag);
        var implemented = plugin is TCapability;
        if (advertised != implemented)
            throw new InvalidOperationException(
                $"Provider plugin '{plugin.Descriptor.Type}' capability '{flag}' is " +
                $"advertised={advertised} but implemented={implemented}.");
    }

}

internal sealed class UnsupportedProviderTypeException(string providerType)
    : InvalidOperationException($"Provider type '{providerType}' is not supported.");

internal sealed class UnsupportedProviderCapabilityException(string providerType, string capability)
    : InvalidOperationException($"Provider type '{providerType}' does not support capability '{capability}'.");
